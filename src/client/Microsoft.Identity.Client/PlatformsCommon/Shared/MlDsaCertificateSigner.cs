// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.Core;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
#pragma warning disable SYSLIB5006 // The BCL backport marks ML-DSA APIs as experimental.
    internal static class MlDsaCertificateSigner
    {
        internal static byte[] Sign(string message, X509Certificate2 certificate, string algorithm, ILoggerAdapter logger = null)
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

                    return Sign(key, certificate.GetPublicKey(), Encoding.UTF8.GetBytes(message), logger);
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

        internal static byte[] Sign(MLDsa key, byte[] certificatePublicKey, byte[] data, ILoggerAdapter logger = null)
        {
            string backend = "Native";
            bool succeeded = false;
            Exception nativeFailure = null;
            try
            {
                try
                {
                    // Always try the actual key/provider, including nonexportable OS and HSM keys.
                    byte[] signature = key.SignData(data);
                    succeeded = true;
                    return signature;
                }
                catch (NotSupportedException ex)
                {
                    nativeFailure = ex;
                }
                catch (CryptographicException ex) when (ex.HResult == unchecked((int)0x80090029)) // NTE_NOT_SUPPORTED
                {
                    nativeFailure = ex;
                }
                catch (Exception ex)
                {
                    nativeFailure = ex;
                    throw;
                }

                backend = "SymCrypt";
                try
                {
                    byte[] signature = SymCryptMlDsa.Sign(key, certificatePublicKey, data);
                    succeeded = true;
                    return signature;
                }
                catch (Exception fallbackFailure)
                {
                    throw new CryptographicException(
                        "Native ML-DSA signing failed (0x" + nativeFailure.HResult.ToString("X8") + "). " +
                        SymCryptMlDsa.DescribeFailure(fallbackFailure),
                        new AggregateException("ML-DSA signing failures.", nativeFailure, fallbackFailure));
                }
            }
            finally
            {
                try
                {
                    logger?.Info($"ML-DSA signing backend={backend}; outcome={(succeeded ? "success" : "failure")}; nativeHResult=0x{(nativeFailure?.HResult ?? 0):X8}");
                }
                catch (Exception)
                {
                    // A logging callback must never trigger fallback or replace the signing result.
                }
            }
        }

        private static MsalClientException MissingPrivateKey() => new MsalClientException(
            MsalError.CertWithoutPrivateKey, "An ML-DSA private key is required to sign the client assertion.");
    }
#pragma warning restore SYSLIB5006
}
