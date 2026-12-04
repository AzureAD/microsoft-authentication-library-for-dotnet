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

            ClientAssertionSigningProfile profile = ClientAssertionSigningProfile.Resolve(certificate, useSha2AndPss);
            string payload = CreateJsonPayload();
            return profile.Sign(signingProfile =>
            {
                IDictionary<string, object> headers = signingProfile.CreateHeaderClaims(certificate, sendX5C);
                signingProfile.ValidateTokenSize(payload, headers);
                return _cryptographyManager.CreateClientAssertion(payload, certificate, signingProfile.Algorithm, headers);
            });
        }
    }
}
