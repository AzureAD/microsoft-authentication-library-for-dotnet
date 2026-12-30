// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Extensions.Msal;
using Microsoft.Identity.Client.Extensions.Msal.Accessors;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheExtension
{
    [TestClass]
    public class FileIOWithRetriesTests
    {
        private TraceSource _logger;
        private TraceStringListener _testListener;

        [TestInitialize]
        public void TestInitialize()
        {
            _logger = new TraceSource("TestSource", SourceLevels.All);
            _testListener = new TraceStringListener();

            _logger.Listeners.Add(_testListener);
        }

        [TestMethod]
        public void CreateAndWriteToFile_OrdinaryFile_WritesAndReplacesContents()
        {
            // Arrange
            string dir = Path.Combine(Directory.GetCurrentDirectory(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "cache.bin");
            var logger = new TraceSourceLogger(_logger);
            byte[] originalData = { 1, 2, 3 };
            byte[] replacementData = { 4, 5 };

            try
            {
                // Act and assert each write, including truncation when replacing the file.
                FileIOWithRetries.CreateAndWriteToFile(path, originalData, setChmod600: false, logger);
                CollectionAssert.AreEqual(originalData, File.ReadAllBytes(path));

                FileIOWithRetries.CreateAndWriteToFile(path, replacementData, setChmod600: false, logger);
                CollectionAssert.AreEqual(replacementData, File.ReadAllBytes(path));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [TestMethod]
        [DataRow(4, 2)] // EINTR: retry once and propagate the last exception.
        [DataRow(21, 1)] // EISDIR: propagate immediately.
        public void ProcessUnixFileWithRetries_NativeFailure_ThrowsFromLastAttempt(int errno, int expectedAttempts)
        {
            // Arrange
            var firstError = new FileWithPermissions.UnixFileIOException("open", errno);
            var nextError = new FileWithPermissions.UnixFileIOException("fchmod", errno);
            int attempts = 0;

            // Act
            var error = Assert.ThrowsExactly<FileWithPermissions.UnixFileIOException>(() =>
                FileIOWithRetries.ProcessUnixFileWithRetries(
                    () =>
                    {
                        attempts++;
                        throw attempts == 1 ? firstError : nextError;
                    },
                    new TraceSourceLogger(_logger),
                    retryCount: 1));

            // Assert
            Assert.AreEqual(expectedAttempts, attempts);
            Assert.AreSame(expectedAttempts == 1 ? firstError : nextError, error);
        }

        [DoNotRunOnWindows]
        public void CreateAndWriteToFile_DirectoryAtUnixCachePath_PropagatesOpenFailureWithoutRetry()
        {
            // Arrange
            string dir = Path.Combine(Directory.GetCurrentDirectory(), Guid.NewGuid().ToString());
            string cachePath = Path.Combine(dir, "cache.bin");
            Directory.CreateDirectory(cachePath);

            try
            {
                // Act
                var error = Assert.ThrowsExactly<FileWithPermissions.UnixFileIOException>(() =>
                    FileIOWithRetries.CreateAndWriteToFile(cachePath, new byte[] { 1 },
                        setChmod600: true, new TraceSourceLogger(_logger)));

                // Assert
                Assert.Contains("Unix open failed", error.Message);
                Assert.DoesNotContain("Operation will be retried", _testListener.CurrentLog);
                Assert.IsTrue(Directory.Exists(cachePath));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [DoNotRunOnWindows]
        [DataRow(true)]
        [DataRow(false)]
        public void CreateAndWriteToFile_SymlinkAtCachePath_ThrowsInvalidOperationException(bool setChmod600)
        {
            string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string realTarget = Path.Combine(dir, "real.bin");
            string symlinkPath = Path.Combine(dir, "cache.bin");
            byte[] originalData = { 4, 5, 6, 7 };
            File.WriteAllBytes(realTarget, originalData);

#if NET6_0_OR_GREATER
            File.CreateSymbolicLink(symlinkPath, realTarget);
#else
            // net48 only runs on Windows where this test is already skipped by [DoNotRunOnWindows].
            using var proc = Process.Start(new ProcessStartInfo("ln", $"-s \"{realTarget}\" \"{symlinkPath}\""));
            proc?.WaitForExit();
#endif

            try
            {
                var ex = AssertException.Throws<InvalidOperationException>(() =>
                    FileIOWithRetries.CreateAndWriteToFile(
                        symlinkPath,
                        new byte[] { 1, 2, 3 },
                        setChmod600,
                        new TraceSourceLogger(_logger)));

                StringAssert.Contains(ex.Message, "symbolic link");
                CollectionAssert.AreEqual(originalData, File.ReadAllBytes(realTarget));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [DoNotRunOnWindows]
        public void TouchFile_SymlinkAtMarkerPath_LogsFailureWithoutUpdatingTarget()
        {
            string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string realTarget = Path.Combine(dir, "real.bin");
            string symlinkPath = Path.Combine(dir, "cache.bin");
            File.WriteAllBytes(realTarget, Array.Empty<byte>());
            File.SetLastWriteTimeUtc(realTarget, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            DateTime originalWriteTime = File.GetLastWriteTimeUtc(realTarget);

#if NET6_0_OR_GREATER
            File.CreateSymbolicLink(symlinkPath, realTarget);
#else
            using var proc = Process.Start(new ProcessStartInfo("ln", $"-s \"{realTarget}\" \"{symlinkPath}\""));
            proc?.WaitForExit();
#endif

            try
            {
                FileIOWithRetries.TouchFile(symlinkPath, new TraceSourceLogger(_logger));

                _testListener.AssertContains("Could not update the cache notification marker");
                _testListener.AssertContains("symbolic link");
                Assert.AreEqual(originalWriteTime, File.GetLastWriteTimeUtc(realTarget));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [DoNotRunOnWindows]
        public void TouchFile_DanglingSymlinkAtMarkerPath_LogsFailureWithoutCreatingTarget()
        {
            string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string nonExistentTarget = Path.Combine(dir, "ghost.bin");
            string symlinkPath = Path.Combine(dir, "cache.bin");

#if NET6_0_OR_GREATER
            File.CreateSymbolicLink(symlinkPath, nonExistentTarget);
#else
            using var proc = Process.Start(new ProcessStartInfo("ln", $"-s \"{nonExistentTarget}\" \"{symlinkPath}\""));
            proc?.WaitForExit();
#endif

            try
            {
                FileIOWithRetries.TouchFile(symlinkPath, new TraceSourceLogger(_logger));

                _testListener.AssertContains("Could not update the cache notification marker");
                _testListener.AssertContains("symbolic link");
                Assert.IsFalse(File.Exists(nonExistentTarget));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

#if NET8_0_OR_GREATER
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CreateAndWriteToFile_UnixCache_UsesOwnerOnlyMode(bool cacheAlreadyExists)
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                Assert.Inconclusive("Unix file permissions are tested on Linux and macOS.");
                return;
            }

            // Arrange
            string dir = Path.Combine(Directory.GetCurrentDirectory(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "cache.bin");
            const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            try
            {
                if (cacheAlreadyExists)
                {
                    File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
                    File.SetUnixFileMode(path, OwnerReadWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }

                // Act
                byte[] data = { 5, 6 };
                FileIOWithRetries.CreateAndWriteToFile(path, data, setChmod600: true, new TraceSourceLogger(_logger));

                // Assert
                Assert.AreEqual(OwnerReadWrite, File.GetUnixFileMode(path));
                CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        [TestMethod]
        public void TouchFile_UnixCache_UsesOwnerOnlyModeWithoutChangingContentsOrAccessTime()
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                Assert.Inconclusive("Unix file permissions are tested on Linux and macOS.");
                return;
            }

            // Arrange
            string dir = Path.Combine(Directory.GetCurrentDirectory(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "cache.bin");
            var logger = new TraceSourceLogger(_logger);
            const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            try
            {
                // Act / Assert: first touch creates an empty, owner-only file.
                FileIOWithRetries.TouchFile(path, logger);
                Assert.AreEqual(OwnerReadWrite, File.GetUnixFileMode(path));
                Assert.AreEqual(0L, new FileInfo(path).Length);

                // Arrange an existing cache with old timestamps.
                byte[] data = { 1, 2, 3 };
                var previousTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.WriteAllBytes(path, data);
                File.SetUnixFileMode(path, OwnerReadWrite | UnixFileMode.OtherRead);
                File.SetLastWriteTimeUtc(path, previousTime);
                File.SetLastAccessTimeUtc(path, previousTime);
                DateTime originalWriteTime = File.GetLastWriteTimeUtc(path);
                DateTime originalAccessTime = File.GetLastAccessTimeUtc(path);

                // Act
                FileIOWithRetries.TouchFile(path, logger);

                // Assert
                Assert.AreEqual(OwnerReadWrite, File.GetUnixFileMode(path));
                Assert.IsTrue(File.GetLastWriteTimeUtc(path) > originalWriteTime);
                Assert.AreEqual(originalAccessTime, File.GetLastAccessTimeUtc(path));
                CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }
#endif

        [TestMethod]
        public async Task Touch_FiresEvent_Async()
        {
            _logger.TraceInformation($"Starting test on " + TestHelper.GetOs());

            // a directory and a path that do not exist
            string dir = Path.Combine(Directory.GetCurrentDirectory(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(dir);
            string fileName = "testFile";
            string path = Path.Combine(dir, fileName);

            var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(dir, fileName);
            FileSystemEventHandler onChanged = (_, _) => changed.TrySetResult(true);
            watcher.Changed += onChanged;
            watcher.EnableRaisingEvents = true;

            Assert.IsFalse(File.Exists(path));
            try
            {
                _logger.TraceInformation($"Touch once");

                FileIOWithRetries.TouchFile(path, new TraceSourceLogger(_logger));
                Assert.IsTrue(File.Exists(path));

                Assert.AreSame(changed.Task, await Task.WhenAny(changed.Task, Task.Delay(5000)).ConfigureAwait(false),
                    "The watcher did not receive a change notification after touching the cache file.");
            }
            finally
            {
                _logger.TraceInformation("Cleaning up");
                Trace.WriteLine(_testListener.CurrentLog);
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= onChanged;
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
