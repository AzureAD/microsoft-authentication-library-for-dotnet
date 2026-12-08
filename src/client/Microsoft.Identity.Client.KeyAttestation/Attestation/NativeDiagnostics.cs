// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.IO;

namespace Microsoft.Identity.Client.KeyAttestation.Attestation
{
    internal static class NativeDiagnostics
    {
        private const string NativeDll = "AttestationClientLib.dll";

        internal static string ProbeNativeDll()
        {
            string path = Path.Combine(AppContext.BaseDirectory, NativeDll);

            if (!File.Exists(path))
                return $"Native DLL not found at: {path}";

            IntPtr h;

            try
            {
                h = WindowsDllLoader.Load(path);
            }
            catch (Exception ex)
            {
                return DescribeLoadFailure(ex);
            }

            // success – unload and return null (meaning "no error")
            WindowsDllLoader.Free(h);
            return null;
        }

        internal static string DescribeLoadFailure(Exception error)
        {
            if (error is MsalClientException && error.InnerException is Win32Exception w32)
            {
                return w32.NativeErrorCode switch
                {
                    193 or 216 => $"{NativeDll} is the wrong architecture for this process.",
                    126 => $"{NativeDll} found but one of its dependencies is missing (libcurl, OpenSSL, or VC++ runtime).",
                    _ => $"{NativeDll} could not be loaded (Win32 error 0x{w32.NativeErrorCode:X})."
                };
            }

            return $"Unable to load {NativeDll} (HRESULT 0x{error.HResult:X8}).";
        }
    }
}
