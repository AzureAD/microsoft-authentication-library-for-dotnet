// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
#pragma warning disable SYSLIB5006 // The BCL backport marks ML-DSA APIs as experimental.
    internal static class MlDsaCertificateSigner
    {
        internal static byte[] Sign(string message, X509Certificate2 certificate, string algorithm)
        {
            if (!certificate.HasPrivateKey)
            {
                throw MissingPrivateKey();
            }

            try
            {
                // If this accessor fails, no supported same-key handle is available to the fallback.
                using (MLDsa key = certificate.GetMLDsaPrivateKey())
                {
                    if (key is null)
                    {
                        throw MissingPrivateKey();
                    }

                    if (!string.Equals(key.Algorithm.Name, algorithm, StringComparison.Ordinal))
                    {
                        throw new ArgumentException("The signing algorithm does not match the ML-DSA key.", nameof(algorithm));
                    }

                    return Sign(key, certificate.GetPublicKey(), Encoding.UTF8.GetBytes(message));
                }
            }
            catch (PlatformNotSupportedException ex)
            {
                throw new MsalClientException(
                    MsalError.PlatformNotSupported,
                    "ML-DSA requires a usable certificate-associated private key and a supported signing implementation.",
                    ex);
            }
        }

        internal static byte[] Sign(MLDsa key, byte[] certificatePublicKey, byte[] data)
        {
            if (!key.ExportMLDsaPublicKey().SequenceEqual(certificatePublicKey))
            {
                throw new CryptographicException("The ML-DSA private key does not match the certificate's public key.");
            }

            Exception nativeFailure;
            try
            {
                // Always try the actual key/provider, including nonexportable OS and HSM keys.
                MlDsaSigningDiagnostics.Notify("NativeSigning");
                byte[] signature = key.SignData(data);
                MlDsaSigningDiagnostics.Notify("Native");
                return signature;
            }
            catch (NotSupportedException ex)
            {
                nativeFailure = ex;
                MlDsaSigningDiagnostics.Notify("NativeCapabilityFailure", ex.HResult);
            }
            catch (CryptographicException ex) when (ex.HResult == unchecked((int)0x80090029)) // NTE_NOT_SUPPORTED
            {
                nativeFailure = ex;
                MlDsaSigningDiagnostics.Notify("NativeCapabilityFailure", ex.HResult);
            }

            try
            {
                byte[] fallbackSignature = SymCryptMlDsa.Sign(key, certificatePublicKey, data);
                MlDsaSigningDiagnostics.Notify("SymCrypt");
                return fallbackSignature;
            }
            catch (Exception fallbackFailure)
            {
                throw new CryptographicException("Neither the native provider nor SymCrypt could sign the ML-DSA assertion.",
                    new AggregateException("ML-DSA signing failures.", nativeFailure, fallbackFailure));
            }
        }

        private static MsalClientException MissingPrivateKey() => new MsalClientException(
            MsalError.CertWithoutPrivateKey, "An ML-DSA private key is required to sign the client assertion.");
    }
#pragma warning restore SYSLIB5006
}
