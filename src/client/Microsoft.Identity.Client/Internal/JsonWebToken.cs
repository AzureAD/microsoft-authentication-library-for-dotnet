// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using System.Text.Json;

namespace Microsoft.Identity.Client.Internal
{
    internal class JsonWebToken
    {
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

            JsonDocument extraClaims = hasClaimsFromJson ? ParseExtraClaims(_claimsToSignJson.Trim()) : null;
            using (extraClaims)
            {
                // Without default claims the caller owns the whole payload; it is validated and used as-is.
                if (extraClaims != null && !_appendDefaultClaims)
                {
                    return _claimsToSignJson.Trim();
                }

                using (var stream = new MemoryStream())
                {
                    using (var writer = new Utf8JsonWriter(stream))
                    {
                        writer.WriteStartObject();

                        if (_appendDefaultClaims || (!hasClaimsFromDictionary && extraClaims == null))
                        {
                            writer.WriteString("aud", _audience);
                            writer.WriteString("iss", _clientId);
                            writer.WriteString("sub", _clientId);
                            writer.WriteNumber("nbf", validFrom);
                            writer.WriteNumber("exp", validTo);
                            writer.WriteString("jti", Guid.NewGuid().ToString());
                        }

                        if (extraClaims != null)
                        {
                            foreach (JsonProperty property in extraClaims.RootElement.EnumerateObject())
                            {
                                property.WriteTo(writer);
                            }
                        }
                        else if (hasClaimsFromDictionary)
                        {
                            foreach (var claim in _claimsToSign)
                            {
                                writer.WriteString(claim.Key, claim.Value);
                            }
                        }

                        writer.WriteEndObject();
                    }

                    return Encoding.UTF8.GetString(stream.ToArray());
                }
            }
        }
        private static JsonDocument ParseExtraClaims(string json)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw new MsalClientException(
                    MsalError.JsonParseError,
                    MsalErrorMessage.ClientAssertionClaimsNotJsonObject,
                    ex);
            }

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw new MsalClientException(
                    MsalError.JsonParseError,
                    MsalErrorMessage.ClientAssertionClaimsNotJsonObject);
            }

            return document;
        }

        public string Sign(X509Certificate2 certificate, bool sendX5C, bool useSha2AndPss)
        {
            return _cryptographyManager.CreateClientAssertion(CreateJsonPayload(), certificate, sendX5C, useSha2AndPss);
        }

    }
}
