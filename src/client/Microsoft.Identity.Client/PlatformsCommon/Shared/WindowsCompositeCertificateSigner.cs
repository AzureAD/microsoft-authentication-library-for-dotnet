// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
    internal static class WindowsCompositeCertificateSigner
    {
        private const int CertNCryptKeyHandleProperty = 78;
        private const int CryptENotFound = unchecked((int)0x80092004);
        private const int AcquireOnlyNCryptAndSilent = 0x00040040;
        private const int NCryptPadPqDsa = 0x20;
        private const int MaxSignatureSize = 16384;

        internal static byte[] Sign(X509Certificate2 certificate, byte[] data)
        {
            using (NativeKeyHandle key = AcquireKey(certificate))
            {
                // BCRYPT_PQDSA_PADDING_INFO: no context and no prehash algorithm.
                PqDsaPadding padding = default;
                CheckStatus(NCryptSignHash(key, ref padding, data, data.Length,
                    null, 0, out int size, NCryptPadPqDsa));
                if (size <= 0 || size > MaxSignatureSize)
                {
                    throw new CryptographicException("Invalid composite signature size returned by the provider.");
                }
                byte[] signature = new byte[size];
                CheckStatus(NCryptSignHash(key, ref padding, data, data.Length,
                    signature, signature.Length, out int written, NCryptPadPqDsa));
                if (written <= 0 || written > signature.Length)
                {
                    throw new CryptographicException("Invalid composite signature length returned by the provider.");
                }
                Array.Resize(ref signature, written);
                GC.KeepAlive(certificate);
                return signature;
            }
        }

        private static NativeKeyHandle AcquireKey(X509Certificate2 certificate)
        {
            int size = IntPtr.Size;
            if (CertGetCertificateContextProperty(certificate.Handle, CertNCryptKeyHandleProperty, out IntPtr key, ref size))
            {
                if (size != IntPtr.Size || key == IntPtr.Zero || key == new IntPtr(-1))
                {
                    throw new CryptographicException("The certificate has an invalid native private-key handle.");
                }
                // Ephemeral PFX keys belong to the certificate context; never free them here.
                return new NativeKeyHandle(key, false);
            }

            int error = Marshal.GetLastWin32Error();
            if (error != CryptENotFound)
            {
                throw new CryptographicException(error);
            }
            if (!CryptAcquireCertificatePrivateKey(certificate.Handle, AcquireOnlyNCryptAndSilent,
                IntPtr.Zero, out key, out _, out bool callerFree))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }
            // ONLY_NCRYPT guarantees an NCrypt handle. Respect ownership for cached and newly opened keys.
            return new NativeKeyHandle(key, callerFree);
        }

        private static void CheckStatus(int status)
        {
            if (status == unchecked((int)0x80090029) || status == unchecked((int)0x80090008))
            {
                throw new PlatformNotSupportedException("The CNG provider does not support composite ML-DSA signing.");
            }
            if (status != 0)
            {
                throw new CryptographicException(status);
            }
        }

        private sealed class NativeKeyHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal NativeKeyHandle(IntPtr handle, bool ownsHandle) : base(ownsHandle) => SetHandle(handle);

            protected override bool ReleaseHandle() => NCryptFreeObject(handle) == 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PqDsaPadding
        {
            internal IntPtr Context;
            internal int ContextLength;
            internal IntPtr PreHashAlgorithm;
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertGetCertificateContextProperty(
            IntPtr certificate, int property, out IntPtr value, ref int length);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptAcquireCertificatePrivateKey(
            IntPtr certificate, int flags, IntPtr reserved, out IntPtr key,
            out int keySpec, [MarshalAs(UnmanagedType.Bool)] out bool callerFree);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptSignHash(NativeKeyHandle key, ref PqDsaPadding padding,
            byte[] data, int dataLength, [Out] byte[] signature, int signatureLength,
            out int resultLength, int flags);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptFreeObject(IntPtr key);
    }
}
