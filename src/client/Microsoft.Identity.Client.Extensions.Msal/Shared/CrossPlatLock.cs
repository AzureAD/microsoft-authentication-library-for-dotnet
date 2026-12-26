// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Microsoft.Identity.Client.Extensions.Msal
{
    /// <summary>
    /// A cross-process lock that works on all platforms, implemented using files.
    /// Does not ensure thread safety, i.e. 2 threads from the same process will pass through this lock.
    /// </summary>
    /// <remarks>
    /// Thread locking should be done using <see cref="SemaphoreSlim"/> or another such primitive.
    /// Use a dedicated lock name in a trusted directory. Only trusted participants may
    /// change the directory, its ancestors or its entries while this lock is in use.
    /// </remarks>
    public sealed class CrossPlatLock : IDisposable
    {
        internal const int LockfileRetryDelayDefault = 100;
        internal const int LockfileRetryCountDefault = 60000 / LockfileRetryDelayDefault;
        private FileStream _lockFileStream;
        private readonly string _path;

        /// <summary>
        /// Creates a file lock and maintains it until the lock is disposed. Any other process trying to get the lock will wait (spin waiting) until the lock is released. 
        /// Works on Windows, Mac and Linux.
        /// </summary>
        /// <param name="lockfilePath">The path of the lock file, e.g. {MsalCacheHelper.UserRootDirectory}/MyAppsSecrets.lockfile </param>
        /// <param name="lockFileRetryDelay">Delay between each attempt to get the lock. Defaults to 100ms</param>
        /// <param name="lockFileRetryCount">How many times to try to get the lock before bailing. Defaults to 600 times.</param>
        /// <remarks>This class is experimental and may be removed from the public API.</remarks>
        public CrossPlatLock(string lockfilePath, int lockFileRetryDelay = LockfileRetryDelayDefault, int lockFileRetryCount = LockfileRetryCountDefault)
        {
            Exception exception = null;
            FileStream fileStream = null;

            _path = Path.GetFullPath(lockfilePath);
            CacheDirectory.Create(Path.GetDirectoryName(_path));
            string lockerProcessInfo = $"{SharedUtilities.GetCurrentProcessId()} {SharedUtilities.GetCurrentProcessName()}";

            for (int tryCount = 0; tryCount < lockFileRetryCount; tryCount++)
            {
                try
                {
                    const int defaultBufferSize = 4096;
                    fileStream = LockFile.Open(_path);

                    if (SharedUtilities.IsMonoPlatform())
                    {
                        // Mono requires FileStream.Lock to be called to lock the file. Using FileShare.None when creating the
                        // FileStream is not enough to lock the file on Mono.
                        fileStream.Lock(0, 0);
                    }

                    using (var writer = new StreamWriter(fileStream, Encoding.UTF8, defaultBufferSize, leaveOpen: true))
                    {
                        writer.WriteLine(lockerProcessInfo);
                    }
                    break;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    fileStream?.Dispose();
                    fileStream = null;
                    exception = ex;
                    Thread.Sleep(lockFileRetryDelay);
                }
                catch
                {
                    fileStream?.Dispose();
                    throw;
                }
            }

            _lockFileStream = fileStream ?? throw new InvalidOperationException("Could not get access to the shared lock file.", exception);
        }

        /// <summary>
        /// Releases the lock
        /// </summary>
        public void Dispose()
        {
            using (var stream = Interlocked.Exchange(ref _lockFileStream, null))
            {
                if (stream is not null && !SharedUtilities.IsMonoPlatform())
                {
                    LockFile.RemoveIfOwned(_path, stream.SafeFileHandle);
                }
            }
        }
    }
}
