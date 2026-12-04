// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Extensibility;

namespace Microsoft.Identity.Client.KeySigning
{
    /// <summary>Explicit RSA and ECDSA adapters; neither requires a private key attached to the certificate.</summary>
    /// <remarks>
    /// Keys and certificates remain application-owned. Do not mutate or dispose keys while requests can
    /// use them. Rotate by selecting a new provider instance and immutable version. These local native
    /// operations cannot be interrupted; cancellation is checked before and after each operation.
    /// </remarks>
    public static class KeySigningProviders
    {
        /// <summary>Creates a bound RSA provider using an application-owned, potentially non-exportable key.</summary>
        /// <param name="certificate">Public certificate containing the matching RSA subject key.</param>
        /// <param name="key">Application-owned signing key; no private-key export is performed.</param>
        /// <param name="algorithm">Exactly PS256 or RS256. No fallback is performed.</param>
        /// <param name="credentialVersion">Stable non-sensitive key/certificate version.</param>
        /// <returns>A provider usable with WithClientAssertionSigningProvider.</returns>
        public static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> ForRsa(
            X509Certificate2 certificate, RSA key, string algorithm, string credentialVersion)
        {
            if (certificate is null)
            { throw new ArgumentNullException(nameof(certificate)); }
            if (key is null)
            { throw new ArgumentNullException(nameof(key)); }
            RSASignaturePadding padding;
            if (string.Equals(algorithm, "PS256", StringComparison.Ordinal))
            { padding = RSASignaturePadding.Pss; }
            else if (string.Equals(algorithm, "RS256", StringComparison.Ordinal))
            { padding = RSASignaturePadding.Pkcs1; }
            else
            { throw new ArgumentException("Select exactly PS256 or RS256.", nameof(algorithm)); }
            if (key.KeySize < 2048)
            { throw new ArgumentException("RSA keys must be at least 2048 bits.", nameof(key)); }
            using (RSA publicKey = certificate.GetRSAPublicKey())
            {
                byte[] challenge = CreateChallenge();
                if (publicKey is null || !publicKey.VerifyData(challenge, key.SignData(challenge, HashAlgorithmName.SHA256, padding),
                    HashAlgorithmName.SHA256, padding))
                {
                    throw new CryptographicException("The signing key does not match the certificate.");
                }
            }
            return Bind(certificate.RawData, algorithm, credentialVersion, data => key.SignData(data, HashAlgorithmName.SHA256, padding));
        }

        /// <summary>Creates an ECDSA provider returning JOSE fixed-width R||S signatures.</summary>
        /// <param name="certificate">Public certificate containing the matching ECDSA subject key.</param>
        /// <param name="key">Application-owned private key.</param>
        /// <param name="algorithm">Exactly ES256/P-256, ES384/P-384 or ES512/P-521.</param>
        /// <param name="credentialVersion">Stable non-sensitive key/certificate version.</param>
        /// <returns>A provider usable with WithClientAssertionSigningProvider.</returns>
        public static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> ForEcdsa(
            X509Certificate2 certificate, ECDsa key, string algorithm, string credentialVersion)
        {
            if (certificate is null)
            { throw new ArgumentNullException(nameof(certificate)); }
            if (key is null)
            { throw new ArgumentNullException(nameof(key)); }
            string curve;
            HashAlgorithmName hash;
            int signatureSize;
            switch (algorithm)
            {
                case "ES256":
                    curve = "1.2.840.10045.3.1.7";
                    hash = HashAlgorithmName.SHA256;
                    signatureSize = 64;
                    break;
                case "ES384":
                    curve = "1.3.132.0.34";
                    hash = HashAlgorithmName.SHA384;
                    signatureSize = 96;
                    break;
                case "ES512":
                    curve = "1.3.132.0.35";
                    hash = HashAlgorithmName.SHA512;
                    signatureSize = 132;
                    break;
                default:
                    throw new ArgumentException("Select exactly ES256, ES384 or ES512.", nameof(algorithm));
            }
            using (ECDsa publicKey = certificate.GetECDsaPublicKey())
            {
                byte[] challenge = CreateChallenge();
                // Framework's exported ECCurve can omit Oid.Value. Read the certificate's actual named-curve OID.
                var parameters = new AsnReader(certificate.PublicKey.EncodedParameters.RawData, AsnEncodingRules.DER);
                string certificateCurve = parameters.ReadObjectIdentifier();
                parameters.ThrowIfNotEmpty();
                if (publicKey is null || !string.Equals(certificateCurve, curve, StringComparison.Ordinal) ||
                    !publicKey.VerifyData(challenge, key.SignData(challenge, hash), hash))
                {
                    throw new CryptographicException("The signing key, curve and certificate must match the selected profile.");
                }
            }
            return Bind(certificate.RawData, algorithm, credentialVersion, data =>
            {
                // .NET's byte-array ECDsa.SignData contract returns IEEE-P1363, which is JOSE's R||S format.
                byte[] signature = key.SignData(data, hash);
                if (signature.Length != signatureSize)
                { throw new CryptographicException("The backend did not return a JOSE ECDSA signature."); }
                return signature;
            });
        }

        private static byte[] CreateChallenge()
        {
            byte[] challenge = new byte[32];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            { random.GetBytes(challenge); }
            return challenge;
        }

        private static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> Bind(
            byte[] certificate, string algorithm, string version, Func<byte[], byte[]> sign)
        {
            if (string.IsNullOrWhiteSpace(version) || version.Length > 1024)
            {
                throw new ArgumentException("A bounded, non-sensitive credential version is required.", nameof(version));
            }
            var gate = new SemaphoreSlim(1, 1);
            return async options =>
            {
                await gate.WaitAsync(options.CancellationToken).ConfigureAwait(false);
                try
                {
                    return new ClientAssertionSigningCredential(algorithm, certificate, version, (data, cancellationToken) =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        byte[] signature = sign(data);
                        cancellationToken.ThrowIfCancellationRequested();
                        return Task.FromResult(signature);
                    }, () => gate.Release());
                }
                catch
                {
                    gate.Release();
                    throw;
                }
            };
        }
    }
}
