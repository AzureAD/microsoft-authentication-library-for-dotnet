// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.Extensions.Msal
{
    internal static class LockFile
    {
        internal static SafeHandle Open(string path, bool mono)
        {
            bool windows = SharedUtilities.IsWindowsPlatform();
            SafeHandle handle = windows ? OpenWindows(path) : OpenUnix(path, mono);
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

                    // Legacy Mono FileStream.Lock(0, 0) uses a POSIX record lock, not flock.
                    // The newly opened descriptor is still at offset zero.
                    const int TryLock = 2;
                    if (mono && LockF(handle, TryLock, 0) != 0)
                    {
                        throw NativeError();
                    }

                    // A previous holder may have unlinked this inode between open and flock.
                    if (!StillOwnsName(path, handle, acquiring: true))
                    {
                        throw new IOException("Lock file changed during acquisition.");
                    }
                }

                return handle;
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
        private static extern bool GetFileInformationByHandle(SafeHandle handle, out WindowsInfo info);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeHandle handle, int kind, ref byte delete, uint size);

        private static UnixLockHandle OpenUnix(string path, bool mono)
        {
            bool mac = SharedUtilities.IsMacPlatform();
            if (!mac && !SharedUtilities.IsLinuxPlatform())
            {
                throw new PlatformNotSupportedException();
            }

            return mono ? MonoLocks.Open(path, OpenDescriptor) : OpenDescriptor(path);
        }

        internal static UnixLockHandle OpenDescriptor(string path)
        {
            bool mac = SharedUtilities.IsMacPlatform();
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

            return new UnixLockHandle(fd);
        }

        // Mono's SafeFileHandle closes only descriptors registered by its own I/O layer.
        internal sealed class UnixLockHandle : SafeHandleMinusOneIsInvalid
        {
            internal (ulong Device, ulong Inode)? RegisteredFile { get; set; }

            internal UnixLockHandle(int fd) : base(ownsHandle: true)
            {
                SetHandle((IntPtr)fd);
            }

            protected override bool ReleaseHandle() => RegisteredFile is { } file
                ? MonoLocks.Close(file, handle.ToInt32())
                : PosixClose(handle.ToInt32()) == 0;
        }

        // Closing ANY descriptor for an inode drops this process's POSIX record locks
        // on it. Reserve by identity, not path, even while an acquisition is in flight.
        internal static class MonoLocks
        {
            private static readonly Dictionary<(ulong Device, ulong Inode), List<UnixLockHandle>> s_open = new();

            internal static UnixLockHandle Open(string path, Func<string, UnixLockHandle> openDescriptor)
            {
                lock (s_open)
                {
                    if (s_open.Count > 0)
                    {
                        if (TryReadName(path, out var name))
                        {
                            if (s_open.ContainsKey(name))
                            {
                                throw new IOException("The lock file is already open in this process.");
                            }
                        }
                        else if (Marshal.GetLastWin32Error() != 2) // ENOENT
                        {
                            throw NativeError();
                        }
                    }

                    var handle = openDescriptor(path);
                    try
                    {
                        var info = ReadFile(handle);
                        var key = (info.Device, info.Inode);
                        if (s_open.TryGetValue(key, out var pending))
                        {
                            // The name changed between lstat and open. Defer this close
                            // until the original owner releases its record lock.
                            pending ??= s_open[key] = new List<UnixLockHandle>();
                            pending.Add(handle);
                            handle = null;
                            throw new IOException("The lock file changed during acquisition.");
                        }

                        s_open.Add(key, null);
                        handle.RegisteredFile = key;
                        return handle;
                    }
                    catch
                    {
                        handle?.Dispose();
                        throw;
                    }
                }
            }

            internal static bool Close((ulong Device, ulong Inode) key, int fd)
            {
                lock (s_open)
                {
                    var pending = s_open[key];
                    s_open.Remove(key);
                    pending?.ForEach(handle => handle.Dispose());
                    return PosixClose(fd) == 0;
                }
            }
        }

        // These Architecture members are not available in the netstandard2.0 reference assembly.
        private const Architecture Armv6 = (Architecture)7;
        private const Architecture Ppc64le = (Architecture)8;

        internal static int LinuxOpenFlags(Architecture architecture)
        {
            int noFollow = architecture is Architecture.Arm64 or Architecture.Arm or Armv6 or Ppc64le ? 0x8000 : 0x20000;
            return 2 | 0x40 | noFollow | 0x80000 | 0x800;
        }

        internal static void RemoveIfOwned(string path, SafeHandle handle)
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

        internal static bool StillOwnsName(string path, SafeHandle handle, bool acquiring)
        {
            var file = ReadFile(handle);
            if (acquiring)
            {
                Validate(file.Mode, file.Links);
            }

            return file.Links == 1 && TryReadName(path, out var name) &&
                file.Device == name.Device && file.Inode == name.Inode;
        }

        private static (ulong Device, ulong Inode, uint Mode, ulong Links) ReadFile(SafeHandle handle)
        {
            if (SharedUtilities.IsMacPlatform())
            {
                bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
                int result = arm ? FStat(handle, out DarwinStat file) : FStat64(handle, out file);
                if (result != 0)
                {
                    throw NativeError();
                }

                return (unchecked((uint)file.Device), file.Inode, file.Mode, file.Links);
            }

            if (LinuxFileStatus.Read(handle, out var status) != 0)
            {
                throw NativeError();
            }

            return status.Decode(RuntimeInformation.ProcessArchitecture);
        }

        private static bool TryReadName(string path, out (ulong Device, ulong Inode) name)
        {
            if (SharedUtilities.IsMacPlatform())
            {
                bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
                int result = arm ? LStat(path, out DarwinStat entry) : LStat64(path, out entry);
                name = (unchecked((uint)entry.Device), entry.Inode);
                return result == 0;
            }

            if (LinuxFileStatus.Read(path, out var nameStatus) != 0)
            {
                name = default;
                return false;
            }

            var nameInfo = nameStatus.Decode(RuntimeInformation.ProcessArchitecture);
            name = (nameInfo.Device, nameInfo.Inode);
            return true;
        }

        private static void Validate(uint mode, ulong links)
        {
            if ((mode & 0xF000) != 0x8000 || links > 1)
            {
                throw new InvalidOperationException("Expected a single, regular lock file.");
            }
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
        private static extern int Flock(SafeHandle handle, int operation);

        [DllImport("libc", EntryPoint = "lockf", SetLastError = true)]
        private static extern int LockF(SafeHandle handle, int operation, long length);

        [DllImport("libc", EntryPoint = "close")]
        private static extern int PosixClose(int fd);

        [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
        private static extern int FStat(SafeHandle handle, out DarwinStat info);

        [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
        private static extern int LStat(string path, out DarwinStat info);

        [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
        private static extern int FStat64(SafeHandle handle, out DarwinStat info);

        [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
        private static extern int LStat64(string path, out DarwinStat info);
    }
}
