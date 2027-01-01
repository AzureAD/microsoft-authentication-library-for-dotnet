// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Identity.Client.Extensions.Msal;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheExtension
{
    [TestClass]
    public class CrossPlatLockTests
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        private string LockPath => Path.Combine(_root, "cache.lockfile");

        [TestInitialize]
        public void Initialize()
        {
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(_root, recursive: true);
        }

        [TestMethod]
        public void DirNotExists()
        {
            // Arrange
            string path = Path.Combine(_root, "nested", "private", "cache.lockfile");

            // Act
            using (new CrossPlatLock(path, 0, 1))
            {
                // Assert
                Assert.IsTrue(File.Exists(path));
                Assert.AreEqual(0L, new FileInfo(path).Length, "Locking must not write process information.");
#if NET8_0_OR_GREATER
                if (!OperatingSystem.IsWindows())
                {
                    AssertPrivateDirectories(path);
                    Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                }
#endif
            }

            Assert.AreEqual(SharedUtilities.IsMonoPlatform(), File.Exists(path));
        }

        [TestMethod]
        public void ContentionPreservesOwnerAndStaleFileCanBeReacquired()
        {
            // Arrange
            File.WriteAllText(LockPath, "stale");

            // Act
            using (new CrossPlatLock(LockPath, 0, 1))
            {
                Assert.ThrowsExactly<InvalidOperationException>(() => new CrossPlatLock(LockPath, 0, 2));
                Assert.IsTrue(File.Exists(LockPath));
                if (!SharedUtilities.IsMonoPlatform())
                {
                    Assert.Throws<IOException>(() => File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                }
            }

            // Assert
            // Mono leaves the file in place; disposal must still release the lock.
            Assert.AreEqual(SharedUtilities.IsMonoPlatform(), File.Exists(LockPath));
            using var next = new CrossPlatLock(LockPath, 0, 1);
            Assert.IsTrue(File.Exists(LockPath));
        }

        [TestMethod]
        public void ExistingOwnerBlocksAcquisitionWithoutChangingItsFile()
        {
            // Arrange
            if (SharedUtilities.IsMonoPlatform())
            {
                Assert.Inconclusive("Mono FileShare.None does not acquire a cross-process lock.");
            }

            File.WriteAllText(LockPath, "owner");
            using (File.Open(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Act
                Assert.ThrowsExactly<InvalidOperationException>(() => new CrossPlatLock(LockPath, 0, 2));
            }

            // Assert
            Assert.AreEqual("owner", File.ReadAllText(LockPath));
        }

        [TestMethod]
        public void HardLinkIsNotWrittenOrRemoved()
        {
            // Arrange
            string target = Path.Combine(_root, "target");
            File.WriteAllText(target, "unchanged");
            if (SharedUtilities.IsWindowsPlatform())
            {
                Assert.IsTrue(CreateHardLinkW(LockPath, target, IntPtr.Zero));
            }
            else
            {
                Assert.AreEqual(0, Link(target, LockPath));
            }

            // Act
            Assert.ThrowsExactly<InvalidOperationException>(() => new CrossPlatLock(LockPath, 0, 1));

            // Assert
            Assert.AreEqual("unchanged", File.ReadAllText(target));
            Assert.AreEqual("unchanged", File.ReadAllText(LockPath));
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool CreateHardLinkW(string path, string target, IntPtr security);

        [DllImport("libc", EntryPoint = "link")]
        private static extern int Link(string target, string path);

        [RunOnLinux]
        public void MonoDefersClosingDescriptorsWhenNameChangesAfterLookup()
        {
            // Arrange
            string contender = Path.Combine(_root, "contender");
            var duplicates = new SafeHandle[2];
            using (var owner = LockFile.Open(LockPath, mono: true))
            {
                string descriptor = $"/proc/self/fdinfo/{owner.DangerousGetHandle()}";
                if (!File.Exists(descriptor))
                {
                    Assert.Inconclusive("Linux descriptor information is unavailable.");
                }

                // Act: swap the entry after lstat but before the real native open.
                for (int i = 0; i < duplicates.Length; i++)
                {
                    File.WriteAllText(contender, "other");
                    Assert.ThrowsExactly<IOException>(() => LockFile.MonoLocks.Open(contender, path =>
                    {
                        File.Delete(path);
                        File.Move(LockPath, path);
                        var duplicate = LockFile.OpenDescriptor(path);
                        duplicates[i] = duplicate;
                        return duplicate;
                    }));
                    File.Move(contender, LockPath);
                    Assert.IsFalse(duplicates[i].IsClosed);
                }

                // Assert
                Assert.Contains("POSIX", File.ReadAllText(descriptor));
            }

            foreach (var duplicate in duplicates)
            {
                Assert.IsTrue(duplicate.IsClosed);
            }

            using var next = LockFile.Open(LockPath, mono: true);
        }

#if NET8_0_OR_GREATER
        [RunOnLinux]
        public void MonoContentionPreservesLegacyRecordLockThroughAliases()
        {
            // Arrange
            string alias = Path.Combine(_root, "alias");
            using (var owner = LockFile.Open(LockPath, mono: true))
            {
                string descriptor = $"/proc/self/fdinfo/{owner.DangerousGetHandle()}";
                if (!File.Exists(descriptor))
                {
                    Assert.Inconclusive("Linux descriptor information is unavailable.");
                }

                // Act
                Assert.ThrowsExactly<IOException>(() => LockFile.Open(LockPath, mono: true));
                Assert.AreEqual(0, Link(LockPath, alias));
                Assert.ThrowsExactly<IOException>(() => LockFile.Open(alias, mono: true));
                File.Delete(alias);

                // Assert: closing a second descriptor silently releases the POSIX lock but not flock.
                string locks = File.ReadAllText(descriptor);
                Assert.Contains("POSIX", locks);
                Assert.Contains("FLOCK", locks);
            }

            using var next = LockFile.Open(LockPath, mono: true);
        }

        [RunOnWindows]
        public void LongLocalPathSupportsAcquisitionContentionAndCleanup()
        {
            // Arrange
            string path = Path.Combine(_root, new string('a', 120), new string('b', 120), "cache.lockfile");
            Assert.IsGreaterThanOrEqualTo(260, path.Length);

            // Act
            using (new CrossPlatLock(path, 0, 1))
            {
                // Assert
                Assert.IsTrue(File.Exists(path));
                Assert.ThrowsExactly<InvalidOperationException>(() => new CrossPlatLock(path, 0, 1));
            }

            Assert.IsFalse(File.Exists(path));
        }

        [TestMethod]
        public void LongWindowsPathsPreserveLocalAndNetworkRoots()
        {
            // Arrange
            string suffix = new string('a', 130) + @"\" + new string('b', 130) + @"\cache.lockfile";

            // Act
            string local = LockFile.WindowsPath(@"C:\" + suffix);
            string network = LockFile.WindowsPath(@"\\server\share\" + suffix);

            // Assert
            Assert.AreEqual(@"\\?\C:\" + suffix, local);
            Assert.AreEqual(@"\\?\UNC\server\share\" + suffix, network);
            Assert.AreEqual(network, LockFile.WindowsPath(network));
            Assert.AreEqual(local, LockFile.WindowsPath(local));
            Assert.AreEqual(@"\\.\C:\" + suffix, LockFile.WindowsPath(@"\\.\C:\" + suffix));
        }

        [DoNotRunOnWindows]
        public void UnixLockRejectsNonRegularFiles()
        {
            // Arrange
            Assert.AreEqual(0, MakeFifo(LockPath, 0x180));

            // Act
            Assert.ThrowsExactly<InvalidOperationException>(() => new CrossPlatLock(LockPath, 0, 1));

            // Assert
            Assert.IsTrue(File.Exists(LockPath));
        }

        [DllImport("libc", EntryPoint = "mkfifo")]
        private static extern int MakeFifo(string path, int mode);

        [DoNotRunOnWindows]
        public void UnixLockRejectsChangedNameAndAdditionalLinks()
        {
            // Arrange
            using var stream = File.Create(LockPath);
            string other = Path.Combine(_root, "other");
            bool OwnsName(bool acquiring) => LockFile.StillOwnsName(LockPath, stream.SafeFileHandle, acquiring);

            // Act and assert
            Assert.IsTrue(OwnsName(true));
            Assert.AreEqual(0, Link(LockPath, other));
            Assert.ThrowsExactly<InvalidOperationException>(() => OwnsName(true));
            Assert.IsFalse(OwnsName(false));
            File.Delete(other);
            File.Move(LockPath, other);
            File.CreateSymbolicLink(LockPath, other);
            Assert.IsFalse(OwnsName(false));
            File.Delete(LockPath);
            File.WriteAllText(LockPath, "replacement");
            Assert.IsFalse(OwnsName(false));
            Assert.IsFalse(OwnsName(true));
        }

        [TestMethod]
        [DataRow(Architecture.X64, 8, 24, 16, 1)]
        [DataRow(Architecture.S390x, 8, 24, 16, 1)]
        [DataRow(Architecture.Ppc64le, 8, 24, 16, 1)]
        [DataRow(Architecture.Arm64, 8, 16, 20, 0)]
        [DataRow(Architecture.LoongArch64, 8, 16, 20, 0)]
        [DataRow((Architecture)9, 8, 16, 20, 0)] // RISC-V
        [DataRow(Architecture.X86, 88, 16, 20, 3)]
        [DataRow(Architecture.Arm, 96, 16, 20, 3)]
        [DataRow(Architecture.Armv6, 96, 16, 20, 3)]
        public void LinuxStatDecodesNativeFileIdentity(Architecture arch, int inode, int mode, int links, int version)
        {
            // Arrange: offsets from glibc struct stat64 and musl struct stat (sys/stat.h).
            Span<byte> record = stackalloc byte[160];
            record.Fill(0xff);
            BitConverter.TryWriteBytes(record, 0x100000002UL);
            BitConverter.TryWriteBytes(record.Slice(inode), 0x300000004UL);
            BitConverter.TryWriteBytes(record.Slice(mode), 0x8180U);
            if (links == 16)
            {
                BitConverter.TryWriteBytes(record.Slice(links), 0x100000001UL);
            }
            else
            {
                BitConverter.TryWriteBytes(record.Slice(links), 1U);
            }

            // Act
            var status = MemoryMarshal.Read<LinuxFileStatus>(record).Decode(arch);

            // Assert
            Assert.AreEqual(0x100000002UL, status.Device);
            Assert.AreEqual(0x300000004UL, status.Inode);
            Assert.AreEqual(0x8180U, status.Mode);
            Assert.AreEqual(links == 16 ? 0x100000001UL : 1UL, status.Links);
            Assert.AreEqual(version, LinuxFileStatus.Version(arch));
            if (arch == Architecture.Ppc64le)
            {
                Assert.AreEqual(0x8000, LockFile.LinuxOpenFlags(arch) & (0x8000 | 0x20000), "PowerPC requires O_NOFOLLOW without O_DIRECT.");
            }
        }

        [RunOnLinux]
        public void LegacyGlibcExportsMatchCurrentFileIdentity()
        {
            // Arrange
            if (RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal) ||
                RuntimeInformation.ProcessArchitecture == Architecture.LoongArch64)
            {
                Assert.Inconclusive("This target does not provide the legacy glibc stat ABI.");
            }

            using var stream = File.Create(LockPath);
            var arch = RuntimeInformation.ProcessArchitecture;
            int version = LinuxFileStatus.Version(arch);

            // Act
            Assert.AreEqual(0, LinuxFileStatus.FXStat64(version, stream.SafeFileHandle, out var file));
            Assert.AreEqual(0, LinuxFileStatus.LXStat64(version, LockPath, out var entry));
            Assert.AreEqual(0, LinuxFileStatus.Read(LockPath, out var current));

            // Assert
            Assert.AreEqual(current.Decode(arch), file.Decode(arch));
            Assert.AreEqual(current.Decode(arch), entry.Decode(arch));
            Assert.AreEqual(1UL, file.Decode(arch).Links);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void SymbolicLinkIsNotFollowedOrRemoved(bool exists)
        {
            // Arrange
            string target = Path.Combine(_root, "target");
            if (exists)
            {
                File.WriteAllText(target, "unchanged");
            }

            try
            {
                File.CreateSymbolicLink(LockPath, target);
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314)
            {
                Assert.Inconclusive("Windows symbolic link privilege is unavailable.");
            }

            // Act
            Assert.ThrowsExactly<InvalidOperationException>(() => new CrossPlatLock(LockPath, 0, 1));

            // Assert
            Assert.AreEqual(target, new FileInfo(LockPath).LinkTarget);
            Assert.AreEqual(exists, File.Exists(target));
            if (exists)
            {
                Assert.AreEqual("unchanged", File.ReadAllText(target));
            }
        }

        [DoNotRunOnWindows]
        public void UnixCleanupLeavesReplacementAlone()
        {
            // Arrange
            string target = Path.Combine(_root, "target");
            File.WriteAllText(target, "unchanged");
            using (new CrossPlatLock(LockPath, 0, 1))
            {
                // Act
                File.Move(LockPath, LockPath + ".old");
                File.CreateSymbolicLink(LockPath, target);
            }

            // Assert
            Assert.AreEqual(target, new FileInfo(LockPath).LinkTarget);
            Assert.AreEqual("unchanged", File.ReadAllText(target));
        }

        [DoNotRunOnWindows]
        public void UnixCacheCreationPreservesSharedParent()
        {
            // Arrange
            var shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
            File.SetUnixFileMode(_root, shared);
            string path = Path.Combine(_root, "nested", "private", "cache");
            var logger = new TraceSourceLogger(new TraceSource("test"));

            // Act
            using (new CrossPlatLock(LockPath, 0, 1))
            {
                FileIOWithRetries.TouchFile(path, logger);
            }

            // Assert
            Assert.IsTrue(File.Exists(path));
            AssertPrivateDirectories(path);
            Assert.AreEqual(shared, File.GetUnixFileMode(_root));
        }

        private static void AssertPrivateDirectories(string path)
        {
            const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            string directory = Path.GetDirectoryName(path);
            Assert.AreEqual(Private, File.GetUnixFileMode(directory));
            Assert.AreEqual(Private, File.GetUnixFileMode(Path.GetDirectoryName(directory)));
        }
#endif
    }
}
