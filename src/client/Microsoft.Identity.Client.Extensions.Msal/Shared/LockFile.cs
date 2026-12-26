// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.Extensions.Msal
{
    internal static class LockFile
    {
        internal static FileStream Open(string path)
        {
            bool windows = SharedUtilities.IsWindowsPlatform();
            SafeFileHandle handle = windows ? OpenWindows(path) : OpenUnix(path);
            try
            {
                if (windows)
                {
                    if (!GetFileInformationByHandle(handle, out WindowsInfo info))
                    {
                        throw NativeError();
                    }

                    if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.Links != 1)
                    {
                        throw new InvalidOperationException("Expected a single, regular lock file.");
                    }
                }
                else
                {
                    // Same non-blocking exclusive flock as FileShare.None on Unix.
                    const int ExclusiveNonBlocking = 2 | 4;
                    if (Flock(handle, ExclusiveNonBlocking) != 0)
                    {
                        throw NativeError();
                    }

                    // A previous holder may have unlinked this inode between open and flock.
                    if (!StillOwnsName(path, handle, acquiring: true))
                    {
                        throw new IOException("Lock file changed during acquisition.");
                    }
                }

                return new FileStream(handle, FileAccess.ReadWrite);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static IOException NativeError()
        {
            return new IOException("Lock file operation failed.", new Win32Exception(Marshal.GetLastWin32Error()));
        }

        private static SafeFileHandle OpenWindows(string path)
        {
            const uint ReadWriteDelete = 0xC0010000;
            const uint OpenReparsePoint = 0x00200000;
            var handle = CreateFileW(WindowsPath(path), ReadWriteDelete, FileShare.Read, IntPtr.Zero, FileMode.OpenOrCreate, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw NativeError();
            }

            return handle;
        }

        internal static string WindowsPath(string fullPath)
        {
            // CreateFileW does not add the extended prefix that FileStream uses for long paths.
            if (fullPath.Length < 260 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) || fullPath.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                return fullPath;
            }

            return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + fullPath.Substring(2)
                : @"\\?\" + fullPath;
        }

        [StructLayout(LayoutKind.Explicit, Size = 52)]
        private struct WindowsInfo
        {
            [FieldOffset(0)] internal FileAttributes Attributes;
            [FieldOffset(40)] internal uint Links;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsInfo info);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte delete, uint size);

        private static SafeFileHandle OpenUnix(string path)
        {
            bool mac = SharedUtilities.IsMacPlatform();
            if (!mac && !SharedUtilities.IsLinuxPlatform())
            {
                throw new PlatformNotSupportedException();
            }

            // O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK (never truncate).
            var architecture = RuntimeInformation.ProcessArchitecture;
            int flags = mac ? 2 | 0x200 | 0x100 | 0x1000000 | 4 : LinuxOpenFlags(architecture);
            const int OwnerReadWrite = 0x180;
            int fd = mac && architecture == Architecture.Arm64
                ? OpenAppleArm64(path, flags, 0, 0, 0, 0, 0, 0, OwnerReadWrite)
                : PosixOpen(path, flags, OwnerReadWrite);
            if (fd < 0)
            {
                if (Marshal.GetLastWin32Error() == (mac ? 62 : 40)) // ELOOP
                {
                    throw new InvalidOperationException("The lock file must not be a symbolic link.");
                }

                throw NativeError();
            }

            return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        }

        // These Architecture members are not available in the netstandard2.0 reference assembly.
        private const Architecture S390x = (Architecture)5;
        private const Architecture LoongArch64 = (Architecture)6;
        private const Architecture Armv6 = (Architecture)7;
        private const Architecture Ppc64le = (Architecture)8;
        private const Architecture RiscV64 = (Architecture)9;

        internal static int LinuxOpenFlags(Architecture architecture)
        {
            int noFollow = architecture is Architecture.Arm64 or Architecture.Arm or Armv6 or Ppc64le ? 0x8000 : 0x20000;
            return 2 | 0x40 | noFollow | 0x80000 | 0x800;
        }

        internal static void RemoveIfOwned(string path, SafeFileHandle handle)
        {
            if (SharedUtilities.IsWindowsPlatform())
            {
                // Mark the validated handle only at release. Marking it sooner changes
                // sharing violations into access denied for other lock participants.
                const int FileDispositionInfo = 4;
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1))
                {
                    throw NativeError();
                }

                return;
            }

            // POSIX unlink is name-based. Keep the lock through unlink; the caller must
            // control the parent directory so entries cannot be swapped during cleanup.
            if (StillOwnsName(path, handle, acquiring: false))
            {
                File.Delete(path);
            }
        }

        private static bool StillOwnsName(string path, SafeFileHandle handle, bool acquiring)
        {
            if (SharedUtilities.IsMacPlatform())
            {
                bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
                int result = arm ? FStat(handle, out DarwinStat file) : FStat64(handle, out file);
                if (result != 0)
                {
                    throw NativeError();
                }

                if (acquiring)
                {
                    Validate(file.Mode, file.Links);
                }

                result = arm ? LStat(path, out DarwinStat entry) : LStat64(path, out entry);
                return result == 0 && file.Links == 1 && file.Device == entry.Device && file.Inode == entry.Inode;
            }

            try
            {
                return LinuxOwnsName(path, handle, acquiring, Statx);
            }
            catch (EntryPointNotFoundException)
            {
                // Older glibc and musl may lack the wrapper even when the kernel supports statx.
                return LinuxOwnsName(path, handle, acquiring, StatxSyscall);
            }
        }

        internal static bool LinuxOwnsName(string path, SafeFileHandle handle, bool acquiring, StatxOperation stat)
        {
            const int EmptyPath = 0x1000;
            const int NoFollow = 0x100;
            const int CurrentDirectory = -100;
            const uint BasicStats = 0x7ff;
            int result = stat(handle.DangerousGetHandle().ToInt32(), "", EmptyPath, BasicStats, out LinuxStat fileInfo);
            GC.KeepAlive(handle);
            if (result != 0)
            {
                throw NativeError();
            }

            if (acquiring)
            {
                Validate(fileInfo.Mode, fileInfo.Links);
            }

            return fileInfo.Links == 1 && stat(CurrentDirectory, path, NoFollow, BasicStats, out LinuxStat nameInfo) == 0
                && fileInfo.Device == nameInfo.Device && fileInfo.Inode == nameInfo.Inode;
        }

        internal static int StatxSyscall(int fd, string path, int flags, uint mask, out LinuxStat info)
        {
            // Linux UAPI syscall tables; never guess a syscall number for an unknown ABI.
            int number = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => 332,
                Architecture.X86 or Ppc64le => 383,
                Architecture.Arm or Armv6 => 397,
                Architecture.Arm64 or LoongArch64 or RiscV64 => 291,
                S390x => 379,
                _ => throw new PlatformNotSupportedException()
            };
            return Syscall((IntPtr)number, (IntPtr)fd, path, (IntPtr)flags, (UIntPtr)mask, out info).ToInt32();
        }

        private static void Validate(ushort mode, uint links)
        {
            if ((mode & 0xF000) != 0x8000 || links > 1)
            {
                throw new InvalidOperationException("Expected a single, regular lock file.");
            }
        }

        // Linux statx has the same layout on all architectures. Darwin uses the 64-bit inode ABI.
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        internal struct LinuxStat
        {
            [FieldOffset(16)] internal uint Links;
            [FieldOffset(28)] internal ushort Mode;
            [FieldOffset(32)] internal ulong Inode;
            [FieldOffset(136)] internal ulong Device;
        }

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct DarwinStat
        {
            [FieldOffset(0)] internal int Device;
            [FieldOffset(4)] internal ushort Mode;
            [FieldOffset(6)] internal ushort Links;
            [FieldOffset(8)] internal ulong Inode;
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int PosixOpen(string path, int flags, int mode);

        // Apple arm64 passes the variadic mode on the stack, after the eight argument registers.
        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int OpenAppleArm64(string path, int flags, int x2, int x3, int x4, int x5, int x6, int x7, int mode);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(SafeFileHandle handle, int operation);

        internal delegate int StatxOperation(int fd, string path, int flags, uint mask, out LinuxStat info);

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern IntPtr Syscall(IntPtr number, IntPtr fd, string path, IntPtr flags, UIntPtr mask, out LinuxStat info);

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStat info);

        [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
        private static extern int FStat(SafeFileHandle handle, out DarwinStat info);

        [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
        private static extern int LStat(string path, out DarwinStat info);

        [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
        private static extern int FStat64(SafeFileHandle handle, out DarwinStat info);

        [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
        private static extern int LStat64(string path, out DarwinStat info);
    }
}
