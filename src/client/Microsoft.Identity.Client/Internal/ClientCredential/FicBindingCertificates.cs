// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client.AppConfig;

namespace Microsoft.Identity.Client.Internal.ClientCredential
{
    internal sealed class FicBindingCertificates
    {
#if NET8_0_OR_GREATER || NET472
        private readonly ConditionalWeakTable<AsymmetricAlgorithm, X509Certificate2> _wrapped = new();
        private X509Certificate2 _managed;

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
                        using var generated = RSA.Create(2048);
                        _managed = Wrap(generated, now);
                    }

                    return _managed;
                }

                // FromKey can produce a fresh options object for each request using the same key.
                AsymmetricAlgorithm key = bindingKey.AsymmetricKey;
                if (!_wrapped.TryGetValue(key, out var certificate) || certificate.NotAfter.ToUniversalTime() <= renewBy)
                {
                    certificate = Wrap(key, now);
                    _wrapped.Remove(key);
                    _wrapped.Add(key, certificate);
                }

                return certificate;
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
            throw new PlatformNotSupportedException("Creating mTLS binding certificates requires the .NET Framework 4.7.2 or .NET 8+ MSAL asset.");
#endif
    }
}
