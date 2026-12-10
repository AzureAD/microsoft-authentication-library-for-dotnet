// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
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
        private const int MaxTokenLength = 65536;
        private static readonly ConcurrentDictionary<string, RSA> s_certificateToRsaMap = new ConcurrentDictionary<string, RSA>();
        private static readonly int s_maximumMapSize = 1000;
        private readonly MlDsaCertificateSigner _mlDsaSigner = new MlDsaCertificateSigner();
#pragma warning disable SYSLIB5006
        private static readonly ConditionalWeakTable<CompositeMLDsa, object> s_compositeKeyLocks = new ConditionalWeakTable<CompositeMLDsa, object>();
#pragma warning restore SYSLIB5006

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

        public string CreateClientAssertion(
            string payload, X509Certificate2 certificate, bool sendX5C, bool useRsaPssAndSha256Thumbprint)
        {
            ClientAssertionSigningProfile profile = ClientAssertionSigningProfile.Resolve(certificate, useRsaPssAndSha256Thumbprint);
            try
            {
                return CreateSignedAssertion(payload, certificate, profile, sendX5C,
                    input => SignClientAssertionInput(input, certificate, profile));
            }
            catch (CryptographicException) when (profile.RsaPadding == RSASignaturePadding.Pss)
            {
                // Preserve the released RSA compatibility retry; rebuild the header/input, not the payload.
                return CreateSignedAssertion(payload, certificate, ClientAssertionSigningProfile.LegacyRsa, sendX5C,
                    input => SignClientAssertionInput(input, certificate, ClientAssertionSigningProfile.LegacyRsa));
            }
        }

#pragma warning disable SYSLIB5006 // No private-key export or certificate key association is needed.
        internal static string CreateCompositeClientAssertion(
            string payload, X509Certificate2 certificate, CompositeMLDsa key, bool sendX5C)
        {
            try
            {
                // Serialize access even when multiple applications share the caller-owned key.
                lock (s_compositeKeyLocks.GetValue(key, _ => new object()))
                {
                    var profile = ClientAssertionSigningProfile.ResolveComposite(certificate, key);
                    return CreateSignedAssertion(payload, certificate, profile, sendX5C,
                        input => key.SignData(Encoding.UTF8.GetBytes(input)));
                }
            }
            catch (NotSupportedException ex)
            {
                throw new MsalClientException(MsalError.PlatformNotSupported,
                    "The runtime/provider does not support this composite signing operation.", ex);
            }
            catch (CryptographicException ex)
            {
                throw new MsalClientException(MsalError.CryptographicError, MsalErrorMessage.CryptographicError, ex);
            }
        }
#pragma warning restore SYSLIB5006

        private static string CreateSignedAssertion(
            string payload, X509Certificate2 certificate, ClientAssertionSigningProfile signingProfile, bool sendX5C,
            Func<string, byte[]> sign)
        {
            string encodedHeader;
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("alg", signingProfile.Algorithm);
                    writer.WriteString("typ", "JWT");
                    writer.WriteString(signingProfile.UseSha256Thumbprint ? "x5t#S256" : "x5t",
                        ComputeThumbprint(certificate, signingProfile.UseSha256Thumbprint));
                    if (sendX5C)
                    {
                        writer.WriteString("x5c", Convert.ToBase64String(certificate.RawData));
                    }
                    writer.WriteEndObject();
                }

                encodedHeader = Base64UrlHelpers.Encode(stream.ToArray());
            }

            string token = string.Concat(encodedHeader, ".", Base64UrlHelpers.EncodeString(payload));
            if (token.Length > MaxTokenLength)
            {
                throw new MsalClientException(MsalError.EncodedTokenTooLong);
            }

            byte[] signature = sign(token);
            return string.Concat(token, ".", Base64UrlHelpers.Encode(signature));
        }

        internal virtual byte[] SignClientAssertionInput(
            string input, X509Certificate2 certificate, ClientAssertionSigningProfile profile)
        {
            if (profile.RsaPadding is not null)
            {
                return SignWithRsa(input, certificate, profile.RsaPadding);
            }
            if (profile.SignatureSize != 0)
            {
                return SignWithEcdsaCertificate(input, certificate, profile.HashAlgorithm, profile.SignatureSize);
            }
            return _mlDsaSigner.SignCertificate(input, certificate, profile.Algorithm, Logger);
        }

        private static string ComputeThumbprint(X509Certificate2 certificate, bool useSha256)
        {
            try
            {
                if (!useSha256)
                {
                    return Base64UrlHelpers.Encode(certificate.GetCertHash());
                }
#if NET8_0_OR_GREATER
                return Base64UrlHelpers.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256));
#else
                using (var hasher = SHA256.Create())
                {
                    return Base64UrlHelpers.Encode(hasher.ComputeHash(certificate.RawData));
                }
#endif
            }
            catch (CryptographicException ex)
            {
                throw new MsalClientException(MsalError.CryptographicError, MsalErrorMessage.CryptographicError, ex);
            }
        }

        internal static byte[] SignWithEcdsaCertificate(
            string message, X509Certificate2 certificate, HashAlgorithmName hashAlgorithm, int signatureSize)
        {
            using (ECDsa ecdsa = certificate.GetECDsaPrivateKey())
            {
                if (ecdsa is null)
                {
                    throw new MsalClientException(MsalError.CertWithoutPrivateKey, "An ECDSA private key is required to sign the client assertion.");
                }

                return SignWithEcdsa(ecdsa, message, hashAlgorithm, signatureSize);
            }
        }

        internal static byte[] SignWithEcdsa(ECDsa ecdsa, string message, HashAlgorithmName hashAlgorithm, int signatureSize)
        {
            byte[] data = Encoding.UTF8.GetBytes(message);
#if NET8_0_OR_GREATER
            byte[] signature = ecdsa.SignData(data, hashAlgorithm, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
#else
            // The legacy byte-array ECDsa APIs return IEEE P1363, not DER.
            byte[] signature = ecdsa.SignData(data, hashAlgorithm);
#endif
            if (signature.Length != signatureSize)
            {
                throw new CryptographicException("The ECDSA provider did not return a fixed-width JOSE signature.");
            }

            return signature;
        }

        /// <remarks>RSA signing shared by application assertions and the RS256 device-authentication protocol.</remarks>
        public virtual byte[] SignWithRsa(string message, X509Certificate2 certificate, RSASignaturePadding signaturePadding)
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
#if NET9_0_OR_GREATER
                certificate = X509CertificateLoader.LoadCertificate(certBytes);
#else
                certificate = new X509Certificate2(certBytes);
#endif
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
