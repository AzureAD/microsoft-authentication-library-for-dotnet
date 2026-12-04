// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{

    [Preserve(AllMembers = true)]
    internal class CommonCryptographyManager : ICryptographyManager
    {
        private static readonly ConcurrentDictionary<string, RSA> s_certificateToRsaMap = new ConcurrentDictionary<string, RSA>();
        private static readonly int s_maximumMapSize = 1000;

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

            string encodedHeader;
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("alg", algorithm);
                    foreach (var header in headerClaims)
                    {
                        writer.WriteString(header.Key, (string)header.Value);
                    }
                    writer.WriteEndObject();
                }

                encodedHeader = Base64UrlHelpers.Encode(stream.ToArray());
            }

            string token = string.Concat(encodedHeader, ".", Base64UrlHelpers.EncodeString(payload));
            byte[] signature = SignClientAssertion(token, certificate, algorithm);
            return string.Concat(token, ".", Base64UrlHelpers.Encode(signature));
        }

        private byte[] SignClientAssertion(string message, X509Certificate2 certificate, string algorithm)
        {
            switch (algorithm)
            {
                case "PS256":
                    return SignWithCertificate(message, certificate, RSASignaturePadding.Pss);
                case "RS256":
                    return SignWithCertificate(message, certificate, RSASignaturePadding.Pkcs1);
                case "ML-DSA-44":
                case "ML-DSA-65":
                case "ML-DSA-87":
                    return SignWithMlDsaPrivateKey(message, certificate, algorithm);
            }

            HashAlgorithmName hashAlgorithm = algorithm switch
            {
                "ES256" => HashAlgorithmName.SHA256,
                "ES384" => HashAlgorithmName.SHA384,
                "ES512" => HashAlgorithmName.SHA512,
                _ => throw new ArgumentException("Unsupported client assertion signing algorithm.", nameof(algorithm))
            };

            using (ECDsa ecdsa = certificate.GetECDsaPrivateKey())
            {
                if (ecdsa is null)
                {
                    throw new MsalClientException(MsalError.CertWithoutPrivateKey, "An ECDSA private key is required to sign the client assertion.");
                }

                // ECDsa.SignData uses the fixed-width IEEE P1363 format required by JOSE.
                return ecdsa.SignData(Encoding.UTF8.GetBytes(message), hashAlgorithm);
            }
        }

#pragma warning disable SYSLIB5006 // The BCL backport marks its ML-DSA APIs as experimental.
        private static byte[] SignWithMlDsaPrivateKey(string message, X509Certificate2 certificate, string algorithm)
        {
            if (!certificate.HasPrivateKey)
            {
                throw new MsalClientException(MsalError.CertWithoutPrivateKey, "An ML-DSA private key is required to sign the client assertion.");
            }

            try
            {
                using (MLDsa key = certificate.GetMLDsaPrivateKey())
                {
                    if (key is null)
                    {
                        throw new MsalClientException(MsalError.CertWithoutPrivateKey, "An ML-DSA private key is required to sign the client assertion.");
                    }

                    if (!string.Equals(key.Algorithm.Name, algorithm, StringComparison.Ordinal))
                    {
                        throw new ArgumentException("The signing algorithm does not match the ML-DSA key.", nameof(algorithm));
                    }

                    // RFC 9964 uses pure ML-DSA with an empty context, not HashML-DSA.
                    return key.SignData(Encoding.UTF8.GetBytes(message));
                }
            }
            catch (PlatformNotSupportedException ex)
            {
                throw new MsalClientException(
                    MsalError.PlatformNotSupported,
                    "ML-DSA certificate signing is not supported by this runtime or key provider.",
                    ex);
            }
        }
#pragma warning restore SYSLIB5006

        public virtual byte[] SignWithCertificate(string message, X509Certificate2 certificate, RSASignaturePadding signaturePadding)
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
                var signedData = rsa.SignData(Encoding.UTF8.GetBytes(message), HashAlgorithmName.SHA256, signaturePadding);

                // Cache only valid RSA crypto providers, which are able to sign data successfully
                s_certificateToRsaMap[certificate.Thumbprint] = rsa;
                return signedData;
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
