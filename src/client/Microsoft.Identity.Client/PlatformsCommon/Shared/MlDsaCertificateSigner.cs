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
                    // Key acquisition cannot be repaired by a SignData fallback.
                    acquiredKey = GetPrivateKey(certificate);
                }
                catch (Exception ex) when (ex is CryptographicException ||
                    ex is NotSupportedException && !(ex is PlatformNotSupportedException))
                {
                    throw new MsalClientException(MsalError.InvalidClientAssertion,
                        "The runtime/provider cannot access the certificate's ML-DSA private key. Check credential loading and signing permissions; same-key signing fallback cannot repair key access.", ex);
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

                    return Sign(key, certificate.GetPublicKey(), Encoding.UTF8.GetBytes(message), logger);
                }
            }
            catch (PlatformNotSupportedException ex)
            {
                throw new MsalClientException(
                    MsalError.PlatformNotSupported,
                    "The runtime/provider cannot access the certificate's ML-DSA private key. Use a runtime/provider that can load this credential; signing fallback cannot repair key access.",
                    ex);
            }
        }

        internal virtual MLDsa GetPrivateKey(X509Certificate2 certificate) => certificate.GetMLDsaPrivateKey();

        internal static byte[] Sign(MLDsa key, byte[] certificatePublicKey, byte[] data, ILoggerAdapter logger = null)
        {
            return SignWithFallback(key, certificatePublicKey, data, logger, SymCryptMlDsa.Sign);
        }

        internal static byte[] SignWithFallback(MLDsa key, byte[] certificatePublicKey, byte[] data,
            ILoggerAdapter logger, Func<MLDsa, byte[], byte[], byte[]> fallback)
        {
            string backend = "Native";
            bool succeeded = false;
            Exception nativeFailure = null;
            Exception fallbackFailure = null;
            try
            {
                try
                {
                    // Always try the actual key/provider, including nonexportable OS and HSM keys.
                    byte[] signature = key.SignData(data);
                    succeeded = true;
                    return signature;
                }
                catch (Exception ex) when (CanFallbackToSymCrypt(ex))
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
                    byte[] signature = fallback(key, certificatePublicKey, data);
                    succeeded = true;
                    return signature;
                }
                catch (Exception ex)
                {
                    fallbackFailure = ex;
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
                    logger?.Info($"ML-DSA signing backend={backend}; outcome={(succeeded ? "success" : "failure")}; nativeHResult=0x{(nativeFailure?.HResult ?? 0):X8}; " +
                        $"fallback={SymCryptMlDsa.SafeFailureCode(fallbackFailure)}; fallbackHResult=0x{(fallbackFailure?.InnerException?.HResult ?? fallbackFailure?.HResult ?? 0):X8}; " +
                        $"nativeCode=0x{(fallbackFailure?.Data["SymCryptNativeError"] as uint? ?? 0):X8}; win32={(fallbackFailure?.InnerException as System.ComponentModel.Win32Exception)?.NativeErrorCode ?? 0}");
                }
                catch (Exception)
                {
                    // A logging callback must never trigger fallback or replace the signing result.
                }
            }
        }

        // NotSupported reports an unavailable operation; NTE_NOT_SUPPORTED is the provider equivalent.
        // These describe this SignData operation, not a permanent OS-wide limitation.
        // Key acquisition and permission/credential errors are deliberately outside this predicate.
        internal static bool CanFallbackToSymCrypt(Exception exception) =>
            exception is NotSupportedException ||
            exception is CryptographicException && exception.HResult == unchecked((int)0x80090029);

        private static MsalClientException MissingPrivateKey() => new MsalClientException(
            MsalError.CertWithoutPrivateKey, "Supply the ML-DSA certificate with its accessible matching private key and grant the application signing access. Do not weaken key export protection.");
    }
#pragma warning restore SYSLIB5006
}
