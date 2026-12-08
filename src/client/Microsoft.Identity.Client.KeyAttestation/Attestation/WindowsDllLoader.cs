// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using Microsoft.Identity.Client.PlatformsCommon.Shared;

namespace Microsoft.Identity.Client.KeyAttestation.Attestation
{
    /// <summary>
    /// Windows‑only helper that loads a native DLL from an absolute path.
    /// </summary>
    internal static class WindowsDllLoader
    {
        /// <summary>
        /// Load the DLL and throw when the OS loader fails.
        /// </summary>
        /// <param name="path">Absolute path to AttestationClientLib.dll</param>
        /// <returns>Module handle (never zero on success).</returns>
        /// <exception cref="MsalClientException">
        /// Preserves the Win32Exception as the inner exception when the OS loader fails.
        /// </exception>
        internal static IntPtr Load(string path)
        {
            try
            {
                // Preserve MAA's existing dependency search; SymCrypt requests restricted flags.
                return WindowsNativeLibrary.Load(path, 0);
            }
            catch (Win32Exception error)
            {
                throw new MsalClientException(
                    "attestationmodule_load_failure",
                    $"Key Attestation Module load failed (Win32 error={error.NativeErrorCode}).",
                    error);
            }
        }

        /// <summary>
        /// Optionally expose a Free helper so callers can unload if needed.
        /// </summary>
        internal static void Free(IntPtr handle)
        {
            WindowsNativeLibrary.Free(handle);
        }
    }
}
