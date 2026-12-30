// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.Extensions.Msal
{
    // Only the fields needed for lock identity. glibc bits/struct_stat.h and musl
    // arch/*/bits/stat.h agree on these offsets with 64-bit file offsets. Reserve
    // space for the entire native record, including musl's 32-bit time64 extension.
    [StructLayout(LayoutKind.Explicit, Size = 160)]
    internal struct LinuxFileStatus
    {
        [FieldOffset(0)] internal ulong Device;
        [FieldOffset(8)] private ulong _inode;
        [FieldOffset(16)] private uint _mode;
        [FieldOffset(20)] private uint _links;
        [FieldOffset(16)] private ulong _wideLinks;
        [FieldOffset(24)] private uint _wideMode;
        [FieldOffset(88)] private ulong _x86Inode;
        [FieldOffset(96)] private ulong _armInode;

        // Architecture values introduced after netstandard2.0.
        private const Architecture S390x = (Architecture)5;
        private const Architecture LoongArch64 = (Architecture)6;
        private const Architecture Armv6 = (Architecture)7;
        private const Architecture Ppc64le = (Architecture)8;
        private const Architecture RiscV64 = (Architecture)9;

        internal (ulong Device, ulong Inode, uint Mode, ulong Links) Decode(Architecture arch) => arch switch
        {
            Architecture.X86 => (Device, _x86Inode, _mode, _links),
            Architecture.Arm or Armv6 => (Device, _armInode, _mode, _links),
            Architecture.X64 or Ppc64le or S390x => (Device, _inode, _wideMode, _wideLinks),
            Architecture.Arm64 or LoongArch64 or RiscV64 => (Device, _inode, _mode, _links),
            _ => throw new PlatformNotSupportedException()
        };

        private static readonly int s_version = Version(RuntimeInformation.ProcessArchitecture);

        // glibc before 2.33 exports the versioned entry points (Linux xstatver.h).
        internal static int Version(Architecture arch) => arch switch
        {
            Architecture.X86 or Architecture.Arm or Armv6 => 3,
            Architecture.X64 or Ppc64le or S390x => 1,
            Architecture.Arm64 or LoongArch64 or RiscV64 => 0,
            _ => throw new PlatformNotSupportedException()
        };

        internal static int Read(SafeFileHandle handle, out LinuxFileStatus status)
        {
            try
            {
                // On 32-bit musl, fstat64 is a source alias, not necessarily an export.
                // Use the time64 entry point; 32-bit glibc provides __fxstat64 instead.
                return IntPtr.Size == 8 ? FStat(handle, out status) : FStatTime64(handle, out status);
            }
            catch (EntryPointNotFoundException)
            {
                return FXStat64(s_version, handle, out status);
            }
        }

        internal static int Read(string path, out LinuxFileStatus status)
        {
            try
            {
                return IntPtr.Size == 8 ? LStat(path, out status) : LStatTime64(path, out status);
            }
            catch (EntryPointNotFoundException)
            {
                return LXStat64(s_version, path, out status);
            }
        }

        [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
        private static extern int FStat(SafeFileHandle handle, out LinuxFileStatus status);
        [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
        private static extern int LStat(string path, out LinuxFileStatus status);
        [DllImport("libc", EntryPoint = "__fstat_time64", SetLastError = true)]
        private static extern int FStatTime64(SafeFileHandle handle, out LinuxFileStatus status);
        [DllImport("libc", EntryPoint = "__lstat_time64", SetLastError = true)]
        private static extern int LStatTime64(string path, out LinuxFileStatus status);
        [DllImport("libc", EntryPoint = "__fxstat64", SetLastError = true)]
        internal static extern int FXStat64(int version, SafeFileHandle handle, out LinuxFileStatus status);
        [DllImport("libc", EntryPoint = "__lxstat64", SetLastError = true)]
        internal static extern int LXStat64(int version, string path, out LinuxFileStatus status);
    }
}
