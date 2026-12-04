// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#pragma warning disable SYSLIB5006 // The experimental runtime API is confined to this opt-in backend.
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Extensibility;

namespace Microsoft.Identity.Client.KeySigning
{
    /// <summary>
    /// Explicit pure ML-DSA platform adapters. No experimental type appears in the public contract.
    /// Runtime support, key access, and service acceptance are separate requirements.
    /// </summary>
    public static class DotNetMlDsaSigningProviders
    {
        /// <summary>Uses the certificate's platform private key without exporting it.</summary>
        /// <param name="certificate">Application-owned certificate; keep it alive until acquisitions finish.</param>
        /// <param name="algorithm">Exactly ML-DSA-44, ML-DSA-65 or ML-DSA-87; ML-DSA-65 is recommended for the prototype.</param>
        /// <param name="credentialVersion">Immutable non-sensitive key/certificate version.</param>
        /// <returns>A provider resolving an integration-owned key handle for each signing attempt.</returns>
        public static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> ForCertificate(
            X509Certificate2 certificate, string algorithm, string credentialVersion)
        {
            if (certificate is null)
            { throw new ArgumentNullException(nameof(certificate)); }
            return Bind(certificate, algorithm, credentialVersion, () => certificate.GetMLDsaPrivateKey());
        }

        /// <summary>Opens a named Windows CNG key paired with a public-only certificate; never exports the private key.</summary>
        /// <param name="certificate">Public certificate containing the matching ML-DSA key.</param>
        /// <param name="keyName">Application-configured persisted CNG key name. Never logged by this adapter.</param>
        /// <param name="storageProvider">Explicit CNG key storage provider, not an automatic fallback list.</param>
        /// <param name="algorithm">Exact standardized ML-DSA JOSE identifier.</param>
        /// <param name="credentialVersion">Immutable non-sensitive key/certificate version.</param>
        /// <returns>A provider opening and releasing an owned handle per attempt.</returns>
        public static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> ForCngKey(
            X509Certificate2 certificate, string keyName, string storageProvider, string algorithm, string credentialVersion)
        {
            if (string.IsNullOrWhiteSpace(keyName))
            { throw new ArgumentException("A key name is required.", nameof(keyName)); }
            if (string.IsNullOrWhiteSpace(storageProvider))
            { throw new ArgumentException("An explicit storage provider is required.", nameof(storageProvider)); }
            return Bind(certificate, algorithm, credentialVersion, () =>
            {
#if NET10_0_OR_GREATER
                if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("Named CNG keys require Windows."); }
#endif
                using (CngKey key = CngKey.Open(keyName, new CngProvider(storageProvider)))
                {
                    return new MLDsaCng(key);
                }
            });
        }

        private static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> Bind(
            X509Certificate2 certificate, string algorithm, string version, Func<MLDsa> openKey)
        {
            if (certificate is null)
            { throw new ArgumentNullException(nameof(certificate)); }
            if (!MLDsa.IsSupported)
            { throw new PlatformNotSupportedException("The selected platform does not support ML-DSA."); }
            MLDsaAlgorithm selected;
            switch (algorithm)
            {
                case "ML-DSA-44":
                    selected = MLDsaAlgorithm.MLDsa44;
                    break;
                case "ML-DSA-65":
                    selected = MLDsaAlgorithm.MLDsa65;
                    break;
                case "ML-DSA-87":
                    selected = MLDsaAlgorithm.MLDsa87;
                    break;
                default:
                    throw new ArgumentException("Select an exact standardized pure ML-DSA profile.", nameof(algorithm));
            }
            if (string.IsNullOrWhiteSpace(version) || version.Length > 1024)
            {
                throw new ArgumentException("A bounded, non-sensitive credential version is required.", nameof(version));
            }
            byte[] der = certificate.RawData;
            using (MLDsa publicKey = certificate.GetMLDsaPublicKey())
            {
                if (publicKey is null || publicKey.Algorithm != selected)
                {
                    throw new CryptographicException("The certificate does not match the selected ML-DSA profile.");
                }
            }

            return options =>
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                MLDsa key = openKey();
                try
                {
                    if (key is null || key.Algorithm != selected)
                    {
                        throw new CryptographicException("The configured ML-DSA private key is unavailable or incompatible.");
                    }
#if NET10_0_OR_GREATER
                    using (X509Certificate2 publicCertificate = X509CertificateLoader.LoadCertificate(der))
#else
                    using (var publicCertificate = new X509Certificate2(der))
#endif
                    using (MLDsa publicKey = publicCertificate.GetMLDsaPublicKey())
                    {
                        byte[] challenge = new byte[32];
                        using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                        { random.GetBytes(challenge); }
                        if (!publicKey.VerifyData(challenge, key.SignData(challenge, Array.Empty<byte>()), Array.Empty<byte>()))
                        {
                            throw new CryptographicException("The ML-DSA signing key does not match the certificate.");
                        }
                    }
                    options.CancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(new ClientAssertionSigningCredential(algorithm, der, version, (data, cancellationToken) =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // RFC 9964 uses pure ML-DSA, the complete signing input, and an empty context.
                        byte[] signature = key.SignData(data, Array.Empty<byte>());
                        cancellationToken.ThrowIfCancellationRequested();
                        return Task.FromResult(signature);
                    }, key.Dispose));
                }
                catch
                {
                    key?.Dispose();
                    throw;
                }
            };
        }
    }
}
