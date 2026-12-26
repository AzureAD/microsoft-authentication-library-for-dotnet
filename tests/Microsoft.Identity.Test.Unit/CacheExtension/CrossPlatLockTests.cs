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
#if NET8_0_OR_GREATER
                if (!OperatingSystem.IsWindows())
                {
                    AssertPrivateDirectories(path);
                    Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                }
#endif
            }

            Assert.IsFalse(File.Exists(path));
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
                Assert.Throws<IOException>(() => File.Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }

            // Assert
            Assert.IsFalse(File.Exists(LockPath));
            using var next = new CrossPlatLock(LockPath, 0, 1);
            Assert.IsTrue(File.Exists(LockPath));
        }

        [TestMethod]
        public void ExistingOwnerBlocksAcquisitionWithoutChangingItsFile()
        {
            // Arrange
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

#if NET8_0_OR_GREATER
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
