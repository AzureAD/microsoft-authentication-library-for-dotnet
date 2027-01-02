// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.ManagedIdentity.KeyProviders;
using Microsoft.Identity.Client.PlatformsCommon.Shared;

namespace Microsoft.Identity.Client.Internal.ClientCredential
{
    /// <summary>
    /// Resource binding keys for a bearer federated assertion. Each key is wrapped in a self-signed
    /// certificate that is presented at the resource; the token endpoint never sees it over TLS.
    /// </summary>
    internal sealed class BearerFicBindingKeys
    {
#if NET8_0_OR_GREATER || NET472
        private readonly ConditionalWeakTable<AsymmetricAlgorithm, X509Certificate2> _wrapped = new();
        private X509Certificate2 _managed;
        private RSA _managedKey;
        private RSA _retiredManagedKey;

        internal X509Certificate2 Resolve(MtlsPopKey bindingKey, DateTimeOffset now)
        {
            // Serialize minting per credential. Old certificates can still be in use by returned results.
            lock (_wrapped)
            {
                DateTime renewBy = now.UtcDateTime.AddDays(1).Add(Constants.AccessTokenExpirationBuffer);
                if (bindingKey is null)
                {
                    if (_managed is null || _managed.NotAfter.ToUniversalTime() <= renewBy)
                    {
                        RotateManagedKey(now);
                    }

                    return _managed;
                }

                // Different MtlsPopKey wrappers can refer to the same caller-owned key.
                AsymmetricAlgorithm key = bindingKey.AsymmetricKey;
                if (!_wrapped.TryGetValue(key, out var certificate) || certificate.NotAfter.ToUniversalTime() <= renewBy)
                {
                    certificate = Wrap(key, now);
                    ThrowIfEphemeralWindowsKey(certificate);
                    _wrapped.Remove(key);
                    _wrapped.Add(key, certificate);
                }

                return certificate;
            }
        }

        private void RotateManagedKey(DateTimeOffset now)
        {
            // Same key creation as managed identity mTLS: a persisted CNG key on Windows, because
            // Schannel cannot use ephemeral keys for TLS client authentication.
            RSA key = InMemoryManagedIdentityKeyProvider.CreateRsaKeyPair();
            X509Certificate2 certificate;
            try
            {
                certificate = Wrap(key, now);
            }
            catch
            {
                DeletePersistedKey(key);
                throw;
            }

            // Rotation happens at least a day before expiry and certificates live seven days, so the
            // key retired at the previous rotation has expired and no result can still use it.
            DeletePersistedKey(_retiredManagedKey);
            _retiredManagedKey = _managedKey;
            _managedKey = key;
            _managed = certificate;
        }

        private static void DeletePersistedKey(RSA key)
        {
            if (key is null)
            {
                return;
            }

            try
            {
                if (DesktopOsHelper.IsWindows() && key is RSACng cng && !cng.Key.IsEphemeral)
                {
                    cng.Key.Delete();
                }
            }
            catch (CryptographicException)
            {
                // Best effort: a leftover key file does not affect correctness.
            }
            finally
            {
                key.Dispose();
            }
        }

        private static void ThrowIfEphemeralWindowsKey(X509Certificate2 certificate)
        {
            if (!DesktopOsHelper.IsWindows())
            {
                return;
            }

            using AsymmetricAlgorithm privateKey = (AsymmetricAlgorithm)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            bool ephemeral = privateKey switch
            {
                RSACng rsa => rsa.Key.IsEphemeral,
                ECDsaCng ec => ec.Key.IsEphemeral,
                _ => false
            };

            if (ephemeral)
            {
                throw new MsalClientException(MsalError.InvalidCredentialMaterial, MsalErrorMessage.MtlsPopEphemeralWindowsKey);
            }
        }

        private static X509Certificate2 Wrap(AsymmetricAlgorithm key, DateTimeOffset now)
        {
            const string Subject = "CN=MSAL workload binding";
            var request = key switch
            {
                RSA rsa => new CertificateRequest(Subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                ECDsa ec => new CertificateRequest(Subject, ec, ec.KeySize switch
                {
                    384 => HashAlgorithmName.SHA384,
                    521 => HashAlgorithmName.SHA512,
                    _ => HashAlgorithmName.SHA256
                }),
                _ => throw new NotSupportedException("Unsupported binding key.")
            };

            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
            return request.CreateSelfSigned(now, now.AddDays(7));
        }
#else
        internal X509Certificate2 Resolve(MtlsPopKey bindingKey, DateTimeOffset now) =>
            throw new PlatformNotSupportedException("Creating mTLS binding certificates requires the .NET Framework 4.7.2 or .NET 8+");
#endif
    }
}
