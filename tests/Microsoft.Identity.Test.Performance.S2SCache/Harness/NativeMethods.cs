// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    internal static class NativeMethods
    {
        private const int ProcessPowerThrottling = 4;
        private const uint PowerThrottlingCurrentVersion = 1;
        private const uint PowerThrottlingExecutionSpeed = 0x1;
        private const uint PowerThrottlingIgnoreTimerResolution = 0x4;

        /// <summary>
        /// Raises the Windows timer resolution to 1 ms so the fake token endpoint's Task.Delay latency is honored. Windows 11
        /// may ignore timer resolution requests from power-throttled processes, so opt out of throttling first.
        /// </summary>
        public static void EnableHighResolutionTimer()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var state = new PowerThrottlingState
            {
                Version = PowerThrottlingCurrentVersion,
                ControlMask = PowerThrottlingExecutionSpeed | PowerThrottlingIgnoreTimerResolution,
                StateMask = 0,
            };
            _ = SetProcessInformation(new IntPtr(-1), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
            _ = TimeBeginPeriod(1);
        }

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState information, uint size);

        [StructLayout(LayoutKind.Sequential)]
        private struct PowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }
    }
}
