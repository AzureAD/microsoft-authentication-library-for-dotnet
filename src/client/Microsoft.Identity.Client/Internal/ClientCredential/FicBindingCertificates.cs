// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if NET10_0_OR_GREATER && !ANDROID && !IOS
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client.AppConfig;

namespace Microsoft.Identity.Client.Internal.ClientCredential
{
    internal sealed class FicBindingCertificates
    {
        private readonly Dictionary<string, X509Certificate2> _managed = new(StringComparer.Ordinal);
        private readonly ConditionalWeakTable<IDisposable, X509Certificate2> _wrapped = new();

        internal X509Certificate2 Resolve(PoPOptions options, DateTimeOffset now)
        {
            if (options.MinStrength != MtlsBindingStrength.None ||
                (options.BindingCertificate != null && options.BindingKey != null) ||
                (options.ManagedKeyAlgorithm != null && (options.BindingCertificate != null || options.BindingKey != null)))
            {
                throw new ArgumentException("Choose a certificate, a key, or an MSAL-managed algorithm, without attestation.", nameof(options));
            }

            if (options.BindingCertificate is { } supplied)
            {
                if (!supplied.HasPrivateKey || supplied.NotBefore.ToUniversalTime() > now.UtcDateTime ||
                    supplied.NotAfter.ToUniversalTime() <= now.UtcDateTime.Add(Constants.AccessTokenExpirationBuffer))
                {
                    throw new MsalClientException(MsalError.InvalidCertificate, "A current binding certificate with a private key is required.");
                }

                return supplied;
            }

            // Serialize minting per credential. Old certificates can still be in use by returned results.
            lock (_managed)
            {
                DateTime renewBy = now.UtcDateTime.AddDays(1).Add(Constants.AccessTokenExpirationBuffer);
                if (options.BindingKey is { } key)
                {
                    if (!_wrapped.TryGetValue(key, out var wrapper) || wrapper.NotAfter.ToUniversalTime() <= renewBy)
                    {
                        wrapper = Wrap(key, now);
                        _wrapped.AddOrUpdate(key, wrapper);
                    }

                    return wrapper;
                }

                string algorithm = options.ManagedKeyAlgorithm ?? ClientAssertionSigningProfile.LegacyRsa.Algorithm;
                if (!_managed.TryGetValue(algorithm, out var certificate) || certificate.NotAfter.ToUniversalTime() <= renewBy)
                {
                    using var generated = Generate(algorithm);
                    certificate = Wrap(generated, now);
                    _managed[algorithm] = certificate;
                }

                return certificate;
            }
        }

#pragma warning disable SYSLIB5006 // Experimental .NET ML-DSA API.
        private static IDisposable Generate(string algorithm) => algorithm switch
        {
            "RS256" => RSA.Create(2048),
            "ES256" => ECDsa.Create(ECCurve.NamedCurves.nistP256),
            "ES384" => ECDsa.Create(ECCurve.NamedCurves.nistP384),
            "ES512" => ECDsa.Create(ECCurve.NamedCurves.nistP521),
            "ML-DSA-44" => MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44),
            "ML-DSA-65" => MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65),
            "ML-DSA-87" => MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87),
            _ => throw new ArgumentException("Unsupported managed binding algorithm.", nameof(algorithm))
        };

        private static X509Certificate2 Wrap(IDisposable key, DateTimeOffset now)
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
                MLDsa ml => new CertificateRequest(Subject, ml),
                _ => throw new ArgumentException("Unsupported binding key.", nameof(key))
            };

            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
            return request.CreateSelfSigned(now, now.AddDays(7));
        }
#pragma warning restore SYSLIB5006
    }
}
#endif
