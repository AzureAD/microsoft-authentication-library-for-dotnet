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
    internal class MlDsaCertificateSigner
    {
        internal byte[] SignCertificate(string message, X509Certificate2 certificate, string algorithm, ILoggerAdapter logger = null)
        {
            if (!certificate.HasPrivateKey)
            {
                throw MissingPrivateKey();
            }

            try
            {
                MLDsa acquiredKey;
                try
                {
                    acquiredKey = GetPrivateKey(certificate);
                }
                catch (Exception ex) when (ex is CryptographicException ||
                    ex is NotSupportedException && !(ex is PlatformNotSupportedException))
                {
                    throw new MsalClientException(MsalError.InvalidClientAssertion,
                        "The runtime/provider cannot access the certificate's ML-DSA private key. Check credential loading and signing permissions.", ex);
                }

                using (MLDsa key = acquiredKey)
                {
                    if (key is null)
                    {
                        throw MissingPrivateKey();
                    }

                    if (!string.Equals(key.Algorithm.Name, algorithm, StringComparison.Ordinal))
                    {
                        throw new MsalClientException(MsalError.InvalidClientAssertion,
                            "The certificate and its associated private key use different ML-DSA algorithms. Supply the matching certificate and private key.");
                    }

                    return Sign(key, Encoding.UTF8.GetBytes(message), logger);
                }
            }
            catch (PlatformNotSupportedException ex)
            {
                throw new MsalClientException(
                    MsalError.PlatformNotSupported,
                    "The runtime/provider does not support this ML-DSA certificate signing operation.",
                    ex);
            }
            catch (NotSupportedException ex)
            {
                throw new MsalClientException(
                    MsalError.PlatformNotSupported,
                    "The runtime/provider does not support this ML-DSA certificate signing operation.",
                    ex);
            }
            catch (CryptographicException ex)
            {
                throw new MsalClientException(
                    MsalError.CryptographicError,
                    MsalErrorMessage.CryptographicError,
                    ex);
            }
        }

        internal virtual MLDsa GetPrivateKey(X509Certificate2 certificate) => certificate.GetMLDsaPrivateKey();

        internal static byte[] Sign(MLDsa key, byte[] data, ILoggerAdapter logger = null)
        {
            Exception signingFailure = null;
            try
            {
                return key.SignData(data);
            }
            catch (Exception ex)
            {
                signingFailure = ex;
                throw;
            }
            finally
            {
                try
                {
                    logger?.Info($"ML-DSA signing backend=Native; outcome={(signingFailure is null ? "success" : "failure")}; " +
                        $"nativeHResult=0x{(signingFailure?.HResult ?? 0):X8}; algorithm={key.Algorithm.Name}");
                }
                catch (Exception)
                {
                }
            }
        }

        private static MsalClientException MissingPrivateKey() => new MsalClientException(
            MsalError.CertWithoutPrivateKey, "Supply the ML-DSA certificate with its accessible matching private key.");
    }
#pragma warning restore SYSLIB5006
}
