// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.Utils;
using System.Security.Cryptography;
using System.Text.Json;
using System.Formats.Asn1;

namespace Microsoft.Identity.Client.Internal
{
    internal class JsonWebToken
    {
        // (64K) This is an arbitrary large value for the token length. We can adjust it as needed.
        private const int MaxTokenLength = 65536;
        public const long JwtToAadLifetimeInSeconds = 60 * 10; // Ten minutes

        private readonly IDictionary<string, string> _claimsToSign;
        private readonly string _claimsToSignJson;
        private readonly ICryptographyManager _cryptographyManager;
        private readonly string _clientId;
        private readonly string _audience;
        private readonly bool _appendDefaultClaims;

        public JsonWebToken(ICryptographyManager cryptographyManager, string clientId, string audience)
        {
            _cryptographyManager = cryptographyManager;
            _clientId = clientId;
            _audience = audience;
        }

        public JsonWebToken(
             ICryptographyManager cryptographyManager,
             string clientId,
             string audience,
             IDictionary<string, string> claimsToSign,
             bool appendDefaultClaims = false)
         : this(cryptographyManager, clientId, audience)
        {
            _claimsToSign = claimsToSign;
            _appendDefaultClaims = appendDefaultClaims;
        }

        public JsonWebToken(
             ICryptographyManager cryptographyManager,
             string clientId,
             string audience,
             string claimsToSignJson,
             bool appendDefaultClaims = false)
         : this(cryptographyManager, clientId, audience)
        {
            _claimsToSignJson = claimsToSignJson;
            _appendDefaultClaims = appendDefaultClaims;
        }

        private string CreateJsonPayload()
        {
            long validFrom = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long validTo = validFrom + JwtToAadLifetimeInSeconds; // 10 min

            bool hasClaimsFromDictionary = _claimsToSign != null && _claimsToSign.Count > 0;
            bool hasClaimsFromJson = !string.IsNullOrWhiteSpace(_claimsToSignJson);

            if (!hasClaimsFromDictionary && !hasClaimsFromJson)
            {
                return $$"""{"aud":"{{_audience}}","iss":"{{_clientId}}","sub":"{{_clientId}}","nbf":{{validFrom}},"exp":{{validTo}},"jti":"{{Guid.NewGuid()}}"}""";
            }

            // extra claims
            StringBuilder payload = new StringBuilder();

            if (_appendDefaultClaims)
            {
                string defaultClaims = $$"""{"aud":"{{_audience}}","iss":"{{_clientId}}","sub":"{{_clientId}}","nbf":{{validFrom}},"exp":{{validTo}},"jti":"{{Guid.NewGuid()}}",""";
                payload.Append(defaultClaims);
            }
            else
            {
                payload.Append('{');
            }

            // Handle claims from JSON string
            if (hasClaimsFromJson)
            {
                // Remove outer braces from JSON string and append
                string jsonClaims = _claimsToSignJson.Trim();
                if (jsonClaims.StartsWith("{") && jsonClaims.EndsWith("}"))
                {
                    jsonClaims = jsonClaims.Substring(1, jsonClaims.Length - 2);
                }

                payload.Append(jsonClaims);
            }

            // Handle claims from dictionary
            else if (hasClaimsFromDictionary)
            {
                using (var stream = new MemoryStream())
                {
                    using (var writer = new Utf8JsonWriter(stream))
                    {
                        writer.WriteStartObject();

                        foreach (var claim in _claimsToSign)
                        {
                            writer.WriteString(claim.Key, claim.Value);
                        }

                        writer.WriteEndObject();
                    }

                    var jsonClaims = Encoding.UTF8.GetString(stream.ToArray());

                    //Remove extra brackets from JSON result
                    payload.Append(jsonClaims.Substring(1, jsonClaims.Length - 2));
                }
            }

            payload.Append('}');

            return payload.ToString();
        }

        public string Sign(X509Certificate2 certificate, bool sendX5C, bool useSha2AndPss)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            string algorithm = GetSigningAlgorithm(certificate, useSha2AndPss);
            string encodedPayload = Base64UrlHelpers.EncodeString(CreateJsonPayload());

            // Base64Url encoded header and claims
            string token = CreateJwtHeaderAndBody(
                certificate,
                sendX5C,
                useSha2AndPss || algorithm.StartsWith("ES", StringComparison.Ordinal),
                algorithm,
                encodedPayload);

            try
            {
                return SignToken(
                    token,
                    certificate,
                    algorithm);
            }
            catch (CryptographicException) when (string.Equals(algorithm, "PS256", StringComparison.Ordinal))
            {
                // Some private key providers do not support PSS. Retry with an RS256 header
                // so the JWT algorithm and thumbprint remain consistent with PKCS#1 signing.
                string fallbackToken = CreateJwtHeaderAndBody(
                    certificate,
                    sendX5C,
                    useSha2AndPss: false,
                    algorithm: "RS256",
                    encodedPayload);

                return SignToken(
                    fallbackToken,
                    certificate,
                    "RS256");
            }
        }

        private static string GetSigningAlgorithm(X509Certificate2 certificate, bool useSha2AndPss)
        {
            if (!string.Equals(certificate.PublicKey.Oid.Value, "1.2.840.10045.2.1", StringComparison.Ordinal))
            {
                return useSha2AndPss ? "PS256" : "RS256";
            }

            // Read the named curve, not just the key size: other curves can have the same size.
            var reader = new AsnReader(certificate.PublicKey.EncodedParameters.RawData, AsnEncodingRules.DER);
            string curve = reader.ReadObjectIdentifier();
            reader.ThrowIfNotEmpty();

            return curve switch
            {
                "1.2.840.10045.3.1.7" => "ES256",
                "1.3.132.0.34" => "ES384",
                "1.3.132.0.35" => "ES512",
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "Client assertions support only the P-256, P-384 and P-521 elliptic curves.")
            };
        }

        private string SignToken(
            string token,
            X509Certificate2 certificate,
            string algorithm)
        {
            if (MaxTokenLength < token.Length)
            {
                throw new MsalClientException(MsalError.EncodedTokenTooLong);
            }

            //codeql [SM03799] Backwards Compatibility: Requires using PKCS1 padding for Identity Providers not supporting PSS (AAD, B2C, CIAM support it)
            byte[] signature = _cryptographyManager.SignWithCertificate(
                token,
                certificate,
                algorithm);

            return string.Concat(token, ".", Base64UrlHelpers.Encode(signature));
        }

        private static string CreateJsonHeader(X509Certificate2 certificate, bool sendX5C, bool useSha2AndPss, string alg)
        {
            string thumbprint = ComputeCertThumbprint(certificate, useSha2AndPss);

            string thumbprintKey = useSha2AndPss ? "x5t#S256" : "x5t";
            string header;

            if (sendX5C)
            {
#if NETFRAMEWORK
                string x5cValue = Convert.ToBase64String(certificate.GetRawCertData());
#else
                string x5cValue = Convert.ToBase64String(certificate.RawData);
#endif
                header = $$"""{"alg":"{{alg}}","typ":"JWT","{{thumbprintKey}}":"{{thumbprint}}","x5c":"{{x5cValue}}"}""";
            }
            else
            {

                header = $$"""{"alg":"{{alg}}","typ":"JWT","{{thumbprintKey}}":"{{thumbprint}}"}""";
            }

            return header;
        }

        private static string ComputeCertThumbprint(X509Certificate2 certificate, bool useSha2)
        {
            string thumbprint = null;
            try
            {
                if (useSha2)
                {
#if NET8_0_OR_GREATER

                    thumbprint = Base64UrlHelpers.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256));
#else
                    using (var hasher = SHA256.Create())
                    {
                        byte[] hash = hasher.ComputeHash(certificate.RawData);
                        thumbprint = Base64UrlHelpers.Encode(hash);
                    }
#endif
                }
                else
                {
                    thumbprint = Base64UrlHelpers.Encode(certificate.GetCertHash());
                }
            }
            catch (CryptographicException ex)
            {
                throw new MsalClientException(MsalError.CryptographicError, MsalErrorMessage.CryptographicError, ex);
            }
            return thumbprint;
        }

        private string CreateJwtHeaderAndBody(
            X509Certificate2 certificate,
            bool addX5C,
            bool useSha2AndPss,
            string algorithm,
            string encodedPayload)
        {
            string jsonHeader = CreateJsonHeader(certificate, addX5C, useSha2AndPss, algorithm);
            string encodedHeader = Base64UrlHelpers.EncodeString(jsonHeader);

            return string.Concat(encodedHeader, ".", encodedPayload);
        }
    }
}
