// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.Extensions.Msal.Accessors
{
    internal static class FileWithPermissions
    {
        #region Unix specific

        private const int OwnerReadWriteMode = 0x180; // 0600
        private const int DefaultWriteMode = 0x1B6; // 0666, filtered by umask
        private const int OpenReadOnly = 0;
        private const int OpenWriteOnly = 1;

        private static readonly bool s_isMacOS = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int PosixOpen([MarshalAs(UnmanagedType.LPStr)] string pathname, int flags, int mode);

        // Darwin arm64 passes open's variadic mode on the stack, after the eight argument registers.
        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int PosixOpenMacArm64(
            [MarshalAs(UnmanagedType.LPStr)] string pathname, int flags,
            long unused2, long unused3, long unused4, long unused5, long unused6, long unused7, long mode);

        [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
        private static extern int PosixFchmod(SafeFileHandle file, int mode);

        [DllImport("libc", EntryPoint = "futimens", SetLastError = true)]
        private static extern int PosixFutimens(SafeFileHandle file, in FileTimes times);

        // Two timespec values as used by the libc futimens symbol (including the 32-bit Linux ABI).
        [StructLayout(LayoutKind.Sequential)]
        private readonly struct FileTimes
        {
            public readonly IntPtr AccessSeconds;
            public readonly IntPtr AccessNanoseconds;
            public readonly IntPtr ModificationSeconds;
            public readonly IntPtr ModificationNanoseconds;

            public FileTimes(int accessNanoseconds, int modificationNanoseconds)
            {
                AccessSeconds = IntPtr.Zero;
                AccessNanoseconds = new IntPtr(accessNanoseconds);
                ModificationSeconds = IntPtr.Zero;
                ModificationNanoseconds = new IntPtr(modificationNanoseconds);
            }
        }

        internal sealed class UnixFileIOException : IOException
        {
            internal UnixFileIOException(string operation, int errno)
                : base($"Unix {operation} failed for the cache file (errno {errno}).")
            {
                // EINTR, EBUSY, ETXTBSY and EAGAIN/EWOULDBLOCK (Darwin: 35, Linux: 11).
                IsTransient = errno is 4 or 16 or 26 || errno == (s_isMacOS ? 35 : 11);
            }

            internal bool IsTransient { get; }
        }

        #endregion

        /// <summary>
        /// Writes data to a file with "600" permissions (i.e. read / write only by the owner).
        /// On Windows, file security is more complex, but an equivalent is achieved.
        /// </summary>
        /// <remarks>
        /// This logic will not work on Mono, see https://github.com/NuGet/NuGet.Client/commit/d62db666c710bf95121fe8f5c6a6cbe01985456f
        /// </remarks>
        /// <exception cref="PlatformNotSupportedException"></exception>
        public static void WriteToNewFileWithOwnerRWPermissions(string path, byte[] data)
        {
            if (SharedUtilities.IsWindowsPlatform())
            {
                WriteToNewFileWithOwnerRWPermissionsWindows(path, data);
            }
            else if (SharedUtilities.IsMacPlatform() || SharedUtilities.IsLinuxPlatform())
            {
                WriteToFileUnix(path, data, ownerOnly: true);
            }
            else
            {
                throw new PlatformNotSupportedException();
            }
        }

        internal static void WriteToFileUnix(string path, byte[] data, bool ownerOnly)
        {
            using var file = OpenUnixFile(path, OpenWriteOnly, ownerOnly);
            using var stream = new FileStream(file, FileAccess.Write);

            // Truncate only after the descriptor's permissions have been secured.
            stream.SetLength(0);
            stream.Write(data, 0, data.Length);
        }

        internal static void TouchFileUnix(string path)
        {
            using var file = OpenUnixFile(path, OpenReadOnly, ownerOnly: true);

            // UTIME_OMIT for atime and UTIME_NOW for mtime.
            var times = s_isMacOS ? new FileTimes(-2, -1) : new FileTimes(0x3FFFFFFE, 0x3FFFFFFF);
            if (PosixFutimens(file, in times) != 0)
            {
                throw new UnixFileIOException("futimens", Marshal.GetLastWin32Error());
            }
        }

        private static SafeFileHandle OpenUnixFile(string path, int access, bool ownerOnly)
        {
            if (path.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("The cache file path contains a null character.", nameof(path));
            }

            int mode = ownerOnly ? OwnerReadWriteMode : DefaultWriteMode;
            int flags = access | GetUnixOpenFlags();
            int fileDescriptor = s_isMacOS && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? PosixOpenMacArm64(path, flags, 0, 0, 0, 0, 0, 0, mode)
                : PosixOpen(path, flags, mode);
            if (fileDescriptor == -1)
            {
                int errno = Marshal.GetLastWin32Error();
                if (errno == (s_isMacOS ? 62 : 40)) // ELOOP
                {
                    throw new InvalidOperationException(
                        $"The cache file path '{path}' is a symbolic link. MSAL cache paths must not be symbolic links.");
                }

                throw new UnixFileIOException("open", errno);
            }

            var file = new SafeFileHandle((IntPtr)fileDescriptor, ownsHandle: true);
            try
            {
                // open's creation mode does not fix permissions on an existing file.
                if (ownerOnly && PosixFchmod(file, mode) != 0)
                {
                    throw new UnixFileIOException("fchmod", Marshal.GetLastWin32Error());
                }

                return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        private static int GetUnixOpenFlags()
        {
            if (s_isMacOS)
            {
                // XNU bsd/sys/fcntl.h: O_CREAT | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK.
                return 0x200 | 0x100 | 0x1000000 | 0x4;
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                throw new PlatformNotSupportedException();
            }

            // Linux UAPI asm-generic/fcntl.h and the arm, arm64 and powerpc overrides.
            // Values 5–9 in Architecture are not named in the netstandard2.0 reference assembly.
            int noFollow = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm or Architecture.Arm64
                    or (Architecture)7 /* Armv6 */ or (Architecture)8 /* Ppc64le */ => 0x8000,
                Architecture.X86 or Architecture.X64
                    or (Architecture)5 /* S390x */ or (Architecture)6 /* LoongArch64 */ or (Architecture)9 /* RiscV64 */ => 0x20000,
                _ => throw new PlatformNotSupportedException()
            };

            return 0x40 | noFollow | 0x80000 | 0x800; // O_CREAT | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK
        }

        /// <summary>
        /// Windows has a more complex file security system. "600" mode, i.e. read/write for owner translates to this in Windows.
        /// </summary>
        /// <param name="filePath"></param>
        /// <param name="data"></param>
        private static void WriteToNewFileWithOwnerRWPermissionsWindows(string filePath, byte[] data)
        {
            FileSecurity security = new FileSecurity();
            var rights = FileSystemRights.Read | FileSystemRights.Write;

            // https://stackoverflow.com/questions/39480255/c-sharp-how-to-grant-access-only-to-current-user-and-restrict-access-to-others
            security.AddAccessRule(
                new FileSystemAccessRule(
                        WindowsIdentity.GetCurrent().Name,
                        rights,
                        InheritanceFlags.None,
                        PropagationFlags.NoPropagateInherit,
                        AccessControlType.Allow));

            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            FileStream fs = null;

            try
            {
#if NET45_OR_GREATER
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                fs = File.Create(filePath, data.Length, FileOptions.None, security);
#else
                FileInfo info = new FileInfo(filePath);
                fs = info.Create(FileMode.Create, rights, FileShare.Read, data.Length, FileOptions.None, security);
#endif

                fs.Write(data, 0, data.Length);
            }
            finally
            {
                fs?.Dispose();
            }
        }

    }
}
