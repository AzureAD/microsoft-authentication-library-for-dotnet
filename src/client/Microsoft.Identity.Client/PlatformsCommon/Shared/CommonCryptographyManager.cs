// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.Utils;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{

    [Preserve(AllMembers = true)]
    internal class CommonCryptographyManager : ICryptographyManager
    {
        private static readonly ConcurrentDictionary<string, RSA> s_certificateToRsaMap = new ConcurrentDictionary<string, RSA>();
        private static readonly int s_maximumMapSize = 1000;
        private static readonly CryptoProviderFactory s_clientAssertionCryptoProviderFactory = new CryptoProviderFactory
        {
            CacheSignatureProviders = false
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

        public virtual byte[] SignWithCertificate(string message, X509Certificate2 certificate, string algorithm)
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            switch (algorithm)
            {
                case "PS256":
                    return SignWithCertificate(message, certificate, RSASignaturePadding.Pss, useIdentityModel: true);
                case "RS256":
                    return SignWithCertificate(message, certificate, RSASignaturePadding.Pkcs1, useIdentityModel: true);
            }

            if (algorithm != "ES256" && algorithm != "ES384" && algorithm != "ES512")
            {
                throw new ArgumentException("Unsupported client assertion signing algorithm.", nameof(algorithm));
            }

            using (ECDsa ecdsa = certificate.GetECDsaPrivateKey())
            {
                if (ecdsa is null)
                {
                    throw new MsalClientException(MsalError.CertWithoutPrivateKey, "An ECDSA private key is required to sign the client assertion.");
                }

                return SignClientAssertion(new ECDsaSecurityKey(ecdsa), algorithm, message);
            }
        }

        public virtual byte[] SignWithCertificate(string message, X509Certificate2 certificate, RSASignaturePadding signaturePadding)
        {
            return SignWithCertificate(message, certificate, signaturePadding, useIdentityModel: false);
        }

        private byte[] SignWithCertificate(
            string message,
            X509Certificate2 certificate,
            RSASignaturePadding signaturePadding,
            bool useIdentityModel)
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
                return SignDataAndCacheProvider(message);
            }
            catch (Exception ex)
            {
                Logger?.Warning($"Exception occurred when signing data with a certificate. {ex}");

                rsa = certificate.GetRSAPrivateKey();

                return SignDataAndCacheProvider(message);
            }

            byte[] SignDataAndCacheProvider(string message)
            {
                // CodeQL [SM03799] PKCS1 padding is for Identity Providers not supporting PSS (older ADFS, dSTS)
                byte[] signedData = useIdentityModel
                    ? SignClientAssertion(new RsaSecurityKey(rsa), signaturePadding == RSASignaturePadding.Pss ? "PS256" : "RS256", message)
                    : rsa.SignData(Encoding.UTF8.GetBytes(message), HashAlgorithmName.SHA256, signaturePadding);

                // Cache only valid RSA crypto providers, which are able to sign data successfully
                s_certificateToRsaMap[certificate.Thumbprint] = rsa;
                return signedData;
            }
        }

        private static byte[] SignClientAssertion(SecurityKey key, string algorithm, string message)
        {
            // Providers must not outlive the certificate's private-key handle, particularly for EC keys.
            SignatureProvider provider = null;
            try
            {
                provider = s_clientAssertionCryptoProviderFactory.CreateForSigning(key, algorithm, cacheProvider: false);
                return provider.Sign(Encoding.UTF8.GetBytes(message));
            }
            catch (NotSupportedException ex) when (string.Equals(algorithm, "PS256", StringComparison.Ordinal))
            {
                // Preserve MSAL's existing PSS-to-PKCS#1 fallback for legacy key providers.
                throw new CryptographicException("RSA-PSS is not supported by this key provider.", ex);
            }
            finally
            {
                if (provider is not null)
                {
                    s_clientAssertionCryptoProviderFactory.ReleaseSignatureProvider(provider);
                }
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
