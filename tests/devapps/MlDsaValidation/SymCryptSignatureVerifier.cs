// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

internal static class SymCryptSignatureVerifier
{
    internal static bool Verify(X509Certificate2 certificate, byte[] input, byte[] signature)
    {
#if NET462
        // net462 has no SymCrypt implementation. Package tests also verify its signatures with OpenSSL.
#pragma warning disable SYSLIB5006
        using (MLDsa key = certificate.GetMLDsaPublicKey())
        { return key is not null && key.VerifyData(input, signature); }
#pragma warning restore SYSLIB5006
#else
        int parameters = certificate.PublicKey.Oid.Value switch
        {
            "2.16.840.1.101.3.4.3.17" => 1,
            "2.16.840.1.101.3.4.3.18" => 2,
            "2.16.840.1.101.3.4.3.19" => 3,
            _ => throw new CryptographicException("Unsupported ML-DSA public key.")
        };
        // Reuse the actual package loader and key ownership; bind verification only in this test process.
        Type adapter = typeof(ConfidentialClientApplicationBuilder).Assembly.GetType(
            "Microsoft.Identity.Client.PlatformsCommon.Shared.SymCryptMlDsa", true);
        object lazy = adapter.GetField("s_api", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        object api = lazy.GetType().GetProperty("Value").GetValue(lazy);
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
        using (var key = (SafeHandle)api.GetType().GetMethod("Allocate", Members).Invoke(api, new object[] { parameters }))
        {
            byte[] publicKey = certificate.GetPublicKey();
            var import = (Delegate)api.GetType().GetField("SetValue", Members).GetValue(api);
            if ((uint)import.DynamicInvoke(publicKey, (UIntPtr)publicKey.Length, 3, 0u, key) != 0)
            {
                throw new CryptographicException("Independent verification public-key import failed.");
            }
            string path;
            using (Process process = Process.GetCurrentProcess())
            {
                path = process.Modules.Cast<ProcessModule>().Single(module =>
                    string.Equals(Path.GetFileName(module.FileName), "symcrypt.dll", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(module.FileName) == "libsymcrypt.so").FileName;
            }
#if NETFRAMEWORK
            IntPtr address = GetProcAddress(GetModuleHandle(path), "SymCryptMlDsaVerify");
#else
            IntPtr module = NativeLibrary.Load(path);
            try
            {
                IntPtr address = NativeLibrary.GetExport(module, "SymCryptMlDsaVerify");
#endif
                if (address == IntPtr.Zero)
                { throw new EntryPointNotFoundException("SymCryptMlDsaVerify"); }
                var verify = Marshal.GetDelegateForFunctionPointer<VerifyData>(address);
                uint error = verify(key, input, (UIntPtr)input.Length, IntPtr.Zero, UIntPtr.Zero,
                    signature, (UIntPtr)signature.Length, 0);
                if (error == 0x8010)
                { return false; } // SYMCRYPT_SIGNATURE_VERIFICATION_FAILURE
                if (error != 0)
                { throw new CryptographicException("Independent verification failed: 0x" + error.ToString("X8")); }
                return true;
#if !NETFRAMEWORK
            }
            finally { NativeLibrary.Free(module); }
#endif
        }
#endif
    }

#if NETFRAMEWORK
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetModuleHandle(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
#endif

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint VerifyData(SafeHandle key, [In] byte[] data, UIntPtr size, IntPtr context, UIntPtr contextSize,
        [In] byte[] signature, UIntPtr signatureSize, uint flags);
}
