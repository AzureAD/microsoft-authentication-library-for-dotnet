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
            string encodedPayload = Base64UrlHelpers.EncodeString(CreateJsonPayload());

            // Base64Url encoded header and claims
            string token = CreateJwtHeaderAndBody(
                certificate,
                sendX5C,
                useSha2AndPss,
                encodedPayload);

            try
            {
                return SignToken(
                    token,
                    certificate,
                    useSha2AndPss ?
                        RSASignaturePadding.Pss :      // ESTS added support for PSS
                        RSASignaturePadding.Pkcs1);    // Other IdPs may only support PKCS1
            }
            catch (CryptographicException) when (useSha2AndPss)
            {
                // Some private key providers do not support PSS. Retry with an RS256 header
                // so the JWT algorithm and thumbprint remain consistent with PKCS#1 signing.
                string fallbackToken = CreateJwtHeaderAndBody(
                    certificate,
                    sendX5C,
                    useSha2AndPss: false,
                    encodedPayload);

                return SignToken(
                    fallbackToken,
                    certificate,
                    RSASignaturePadding.Pkcs1);
            }
        }

        internal string CreateProviderSigningInput(string algorithm, byte[] certificate, bool sendX5C)
        {
            string header;
            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream))
                using (var sha256 = SHA256.Create())
                {
                    writer.WriteStartObject();
                    writer.WriteString("alg", algorithm);
                    writer.WriteString("typ", "JWT");
                    writer.WriteString("x5t#S256", Base64UrlHelpers.Encode(sha256.ComputeHash(certificate)));
                    if (sendX5C)
                    {
                        writer.WriteStartArray("x5c");
                        writer.WriteStringValue(Convert.ToBase64String(certificate));
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();
                }
                header = Base64UrlHelpers.Encode(stream.ToArray());
            }

            using (var stream = new MemoryStream())
            {
                using (var writer = new Utf8JsonWriter(stream))
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    writer.WriteStartObject();
                    writer.WriteString("aud", _audience);
                    writer.WriteString("iss", _clientId);
                    writer.WriteString("sub", _clientId);
                    writer.WriteNumber("nbf", now);
                    writer.WriteNumber("exp", now + JwtToAadLifetimeInSeconds);
                    writer.WriteString("jti", Guid.NewGuid().ToString());
                    if (!string.IsNullOrWhiteSpace(_claimsToSignJson))
                    {
                        using (JsonDocument claims = JsonDocument.Parse(_claimsToSignJson))
                        {
                            var names = new HashSet<string>(StringComparer.Ordinal)
                            {
                                "aud", "iss", "sub", "nbf", "exp", "jti"
                            };
                            foreach (JsonProperty property in claims.RootElement.EnumerateObject())
                            {
                                if (!names.Add(property.Name))
                                {
                                    throw new MsalClientException(MsalError.InvalidClientAssertion,
                                        "Extra assertion claims must not duplicate or replace protocol-owned claims.");
                                }
                                property.WriteTo(writer);
                            }
                        }
                    }
                    writer.WriteEndObject();
                }
                return string.Concat(header, ".", Base64UrlHelpers.Encode(stream.ToArray()));
            }
        }

        private string SignToken(
            string token,
            X509Certificate2 certificate,
            RSASignaturePadding signaturePadding)
        {
            if (MaxTokenLength < token.Length)
            {
                throw new MsalClientException(MsalError.EncodedTokenTooLong);
            }

            //codeql [SM03799] Backwards Compatibility: Requires using PKCS1 padding for Identity Providers not supporting PSS (AAD, B2C, CIAM support it)
            byte[] signature = _cryptographyManager.SignWithCertificate(
                token,
                certificate,
                signaturePadding);

            return string.Concat(token, ".", Base64UrlHelpers.Encode(signature));
        }

        private static string CreateJsonHeader(X509Certificate2 certificate, bool sendX5C, bool useSha2AndPss)
        {
            string thumbprint = ComputeCertThumbprint(certificate, useSha2AndPss);

            string alg = useSha2AndPss ? "PS256" : "RS256";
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
            string encodedPayload)
        {
            string jsonHeader = CreateJsonHeader(certificate, addX5C, useSha2AndPss);
            string encodedHeader = Base64UrlHelpers.EncodeString(jsonHeader);

            return string.Concat(encodedHeader, ".", encodedPayload);
        }
    }
}
