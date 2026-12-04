// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.Utils;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{

    [Preserve(AllMembers = true)]
    internal class CommonCryptographyManager : ICryptographyManager
    {
        private static readonly ConcurrentDictionary<string, RSA> s_certificateToRsaMap = new ConcurrentDictionary<string, RSA>();
        private static readonly int s_maximumMapSize = 1000;
        // Do not inherit host-wide Wilson overrides or cache providers beyond disposed EC handles.
        private static readonly CryptoProviderFactory s_clientAssertionCryptoProviderFactory = new ClientAssertionCryptoProviderFactory
        {
            CacheSignatureProviders = false
        };
        private static readonly JsonWebTokenHandler s_clientAssertionTokenHandler = new JsonWebTokenHandler
        {
            SetDefaultTimesOnTokenCreation = false
        };

        protected ILoggerAdapter Logger { get; }

        public CommonCryptographyManager(ILoggerAdapter logger = null)
        {
            Logger = logger;
        }

        public string CreateBase64UrlEncodedSha256Hash(string input)
        {
            return string.IsNullOrEmpty(input) ? null : Base64UrlHelpers.Encode(CreateSha256HashBytes(input));
        }

        public string GenerateCodeVerifier()
        {
            byte[] buffer = new byte[Constants.CodeVerifierByteSize];
            using (var randomSource = RandomNumberGenerator.Create())
            {
                randomSource.GetBytes(buffer);
            }

            return Base64UrlHelpers.Encode(buffer);
        }

        public string CreateSha256Hash(string input)
        {
            return string.IsNullOrEmpty(input) ? null : Convert.ToBase64String(CreateSha256HashBytes(input));
        }

        public byte[] CreateSha256HashBytes(string input)
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            }
        }

        public string CreateSha256HashHex(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return null;
            }

            byte[] hashBytes = CreateSha256HashBytes(input);

            // Convert to hex using BitConverter, removing dashes and forcing lowercase
            return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
        }

        public virtual string CreateClientAssertion(
            string payload, X509Certificate2 certificate, string algorithm, IDictionary<string, object> headerClaims)
        {
            if (payload is null)
            {
                throw new ArgumentNullException(nameof(payload));
            }

            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            if (headerClaims is null)
            {
                throw new ArgumentNullException(nameof(headerClaims));
            }

            switch (algorithm)
            {
                case SecurityAlgorithms.RsaSsaPssSha256:
                    return SignWithRsaPrivateKey(certificate,
                        rsa => CreateSignedToken(new RsaSecurityKey(rsa), algorithm, payload, headerClaims));
                case SecurityAlgorithms.RsaSha256:
                    // Wilson reserves x5t for X509SecurityKey, which supplies the SHA-1 thumbprint.
                    var legacyHeaders = new Dictionary<string, object>(headerClaims, StringComparer.Ordinal);
                    legacyHeaders.Remove(JwtHeaderParameterNames.X5t);
                    return SignWithRsaPrivateKey(certificate,
                        rsa => CreateSignedToken(new CachedRsaCertificateKey(certificate, rsa), algorithm, payload, legacyHeaders));
            }

            if (algorithm != SecurityAlgorithms.EcdsaSha256 &&
                algorithm != SecurityAlgorithms.EcdsaSha384 &&
                algorithm != SecurityAlgorithms.EcdsaSha512)
            {
                throw new ArgumentException("Unsupported client assertion signing algorithm.", nameof(algorithm));
            }

            using (ECDsa ecdsa = certificate.GetECDsaPrivateKey())
            {
                if (ecdsa is null)
                {
                    throw new MsalClientException(MsalError.CertWithoutPrivateKey, "An ECDSA private key is required to sign the client assertion.");
                }

                return CreateSignedToken(new ECDsaSecurityKey(ecdsa), algorithm, payload, headerClaims);
            }
        }

        public virtual byte[] SignWithCertificate(string message, X509Certificate2 certificate, RSASignaturePadding signaturePadding)
        {
            return SignWithRsaPrivateKey(certificate,
                rsa => rsa.SignData(Encoding.UTF8.GetBytes(message), HashAlgorithmName.SHA256, signaturePadding));
        }

        private TResult SignWithRsaPrivateKey<TResult>(X509Certificate2 certificate, Func<RSA, TResult> sign)
        {
            // MSAL used to check min key size by looking at certificate.GetRSAPublicKey().KeySize
            // but this causes sporadic failures in the crypto stack. Rely on AAD to perform key size validations.
            if (!s_certificateToRsaMap.TryGetValue(certificate.Thumbprint, out RSA rsa))
            {
                if (s_certificateToRsaMap.Count >= s_maximumMapSize)
                    s_certificateToRsaMap.Clear();

                rsa = certificate.GetRSAPrivateKey();
            }

            //Ensure certificate is of type RSA.
            if (rsa == null)
            {
                throw new MsalClientException(MsalError.CertificateNotRsa, MsalErrorMessage.CertMustBeRsa(certificate.PublicKey?.Oid?.FriendlyName));
            }

            try
            {
                return SignDataAndCacheProvider();
            }
            catch (Exception ex)
            {
                Logger?.Warning($"Exception occurred when signing data with a certificate. {ex}");

                rsa = certificate.GetRSAPrivateKey();

                return SignDataAndCacheProvider();
            }

            TResult SignDataAndCacheProvider()
            {
                TResult signedData = sign(rsa);

                // Cache only valid RSA crypto providers, which are able to sign data successfully
                s_certificateToRsaMap[certificate.Thumbprint] = rsa;
                return signedData;
            }
        }

        private static string CreateSignedToken(
            SecurityKey key, string algorithm, string payload, IDictionary<string, object> headerClaims)
        {
            // TODO: Use a Wilson X509SecurityKey flag for SHA-256 thumbprints once available;
            // until then, modern assertions supply x5t#S256 explicitly without adding x5t.
            key.KeyId = null;
            key.CryptoProviderFactory = s_clientAssertionCryptoProviderFactory;
            var credentials = new SigningCredentials(key, algorithm)
            {
                CryptoProviderFactory = s_clientAssertionCryptoProviderFactory
            };
            try
            {
                return s_clientAssertionTokenHandler.CreateToken(payload, credentials, headerClaims);
            }
            catch (NotSupportedException ex) when (string.Equals(algorithm, SecurityAlgorithms.RsaSsaPssSha256, StringComparison.Ordinal))
            {
                // Preserve MSAL's existing PSS-to-PKCS#1 fallback for legacy key providers.
                throw new CryptographicException("RSA-PSS is not supported by this key provider.", ex);
            }
        }

        private sealed class CachedRsaCertificateKey : X509SecurityKey
        {
            public CachedRsaCertificateKey(X509Certificate2 certificate, RSA rsa) : base(certificate)
            {
                SigningKey = new RsaSecurityKey(rsa)
                {
                    CryptoProviderFactory = s_clientAssertionCryptoProviderFactory
                };
            }

            public RsaSecurityKey SigningKey { get; }
        }

        private sealed class ClientAssertionCryptoProviderFactory : CryptoProviderFactory
        {
            public override SignatureProvider CreateForSigning(SecurityKey key, string algorithm)
            {
                // Keep Wilson's automatic legacy x5t header while signing with MSAL's cached RSA handle.
                return base.CreateForSigning(
                    key is CachedRsaCertificateKey certificateKey ? certificateKey.SigningKey : key,
                    algorithm,
                    cacheProvider: false);
            }
        }

        /// <summary>
        /// Attaches a private key to a certificate for use in mTLS authentication.
        /// </summary>
        /// <param name="rawCertificate">The certificate received from the Imds server</param>
        /// <param name="privateKey">The RSA private key to attach</param>
        /// <returns>An X509Certificate2 with the private key attached</returns>
        /// <exception cref="ArgumentNullException">Thrown when rawCertificate or privateKey is null</exception>
        /// <exception cref="FormatException">Thrown when rawCertificate is empty, invalid, and cannot be parsed</exception>
        internal static X509Certificate2 AttachPrivateKeyToCert(string rawCertificate, RSA privateKey)
        {
            if (string.IsNullOrEmpty(rawCertificate))
                throw new MsalServiceException(MsalError.InvalidCertificate, MsalErrorMessage.InvalidCertificate);
            if (privateKey == null)
                throw new ArgumentNullException(nameof(privateKey));

            X509Certificate2 certificate = null;

            try
            {
                byte[] certBytes = Convert.FromBase64String(rawCertificate);
                certificate = new X509Certificate2(certBytes);
            }
            catch (FormatException ex)
            {
                throw new MsalServiceException(MsalError.InvalidCertificate, MsalErrorMessage.InvalidCertificate, ex);
            }

            try
            {
#if NET8_0_OR_GREATER || NET472
                // Attach the private key and return a new certificate instance
                return certificate.CopyWithPrivateKey(privateKey);
#else
                // .NET Framework 4.6.2 and .NET Standard 2.0 - manual private key attachment
                return AttachPrivateKeyToOlderFrameworks(certificate, privateKey);
#endif
            }
            catch (Exception ex)
            {
                throw new MsalServiceException(MsalError.InvalidCertificate, MsalErrorMessage.InvalidCertificate, ex);
            }
        }

#if !NET8_0_OR_GREATER && !NET472
        /// <summary>
        /// Attaches a private key to a certificate for older .NET Framework versions.
        /// This method uses RSACryptoServiceProvider for .NET Framework 4.6.2 and .NET Standard 2.0.
        /// </summary>
        /// <param name="certificate">The certificate without private key</param>
        /// <param name="privateKey">The RSA private key to attach</param>
        /// <returns>An X509Certificate2 with the private key attached</returns>
        /// <exception cref="NotSupportedException">Thrown when private key attachment fails</exception>
        private static X509Certificate2 AttachPrivateKeyToOlderFrameworks(X509Certificate2 certificate, RSA privateKey)
        {
            // For older frameworks, we need to use the legacy approach with RSACryptoServiceProvider
            // First, export the RSA parameters from the provided private key
            var parameters = privateKey.ExportParameters(includePrivateParameters: true);

            // Create a new RSACryptoServiceProvider with the correct key size
            int keySize = parameters.Modulus.Length * 8;
            using (var rsaProvider = new RSACryptoServiceProvider(keySize))
            {
                // Import the parameters into the new provider
                rsaProvider.ImportParameters(parameters);

                // Create a new certificate instance from the raw data
                var certWithPrivateKey = new X509Certificate2(certificate.RawData);

                // Assign the private key using the legacy property
                certWithPrivateKey.PrivateKey = rsaProvider;

                return certWithPrivateKey;
            }
        }
#endif
    }
}
