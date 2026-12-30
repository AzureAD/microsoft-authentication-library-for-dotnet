// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.OAuth2
{
    internal static class BearerFicProof
    {
        internal static void AddTo(IDictionary<string, string> form, X509Certificate2 certificate, ICryptographyManager crypto)
        {
            if (form.ContainsKey(OAuth2Parameter.RequestConfirmation) || form.ContainsKey(OAuth2Parameter.RequestConfirmationProof) ||
                !form.TryGetValue(OAuth2Parameter.ClientAssertionType, out string type) || type != OAuth2AssertionType.JwtBearer ||
                !form.TryGetValue(OAuth2Parameter.TokenType, out string tokenType) || tokenType != Constants.MtlsPoPTokenType ||
                !form.TryGetValue(OAuth2Parameter.ClientAssertion, out string assertion) || string.IsNullOrWhiteSpace(assertion))
            {
                throw new MsalClientException(MsalError.InvalidCredentialMaterial,
                    "A bearer federated assertion must request mtls_pop without a separate req_cnf or req_cnf_proof.");
            }

            form.Add(OAuth2Parameter.RequestConfirmationProof, Create(assertion, certificate, crypto, DateTimeOffset.UtcNow));
        }

        internal static string Create(string assertion, X509Certificate2 certificate, ICryptographyManager crypto, DateTimeOffset now)
        {
            long expiry = Math.Min(ReadAssertionExpiry(assertion), now.AddMinutes(10).ToUnixTimeSeconds());
            if (expiry <= now.ToUnixTimeSeconds())
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion, "The federated assertion has expired.");
            }

            var profile = ClientAssertionSigningProfile.Resolve(certificate, useRsaPssAndSha256Thumbprint: false);
            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteString("alg", profile.Algorithm);
            writer.WriteString("typ", "JWT");
            writer.WriteStartArray("x5c");
            writer.WriteBase64StringValue(certificate.RawData);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            string header = Base64UrlHelpers.Encode(stream.ToArray());

            stream.SetLength(0);
            writer.Reset(stream);
            writer.WriteStartObject();
            writer.WriteNumber("iat", now.ToUnixTimeSeconds());
            writer.WriteNumber("exp", expiry);
            writer.WriteString("client_assertion_sha256", crypto.CreateBase64UrlEncodedSha256Hash(assertion));
            writer.WriteEndObject();
            writer.Flush();
            string input = header + "." + Base64UrlHelpers.Encode(stream.ToArray());
            return input + "." + Base64UrlHelpers.Encode(crypto.SignClientAssertionInput(input, certificate, profile));
        }

        // The assertion is authenticated by ESTS. Read exp only to cap the local proof lifetime.
        private static long ReadAssertionExpiry(string assertion)
        {
            try
            {
                string[] parts = assertion.Split('.');
                if (parts.Length == 3)
                {
                    using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(parts[1]));
                    if (payload.RootElement.ValueKind == JsonValueKind.Object &&
                        payload.RootElement.TryGetProperty("exp", out var exp) &&
                        exp.ValueKind == JsonValueKind.Number && exp.TryGetInt64(out long seconds))
                    {
                        return seconds;
                    }
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                // Do not include the assertion or parser diagnostics in the exception.
            }

            throw new MsalClientException(MsalError.InvalidClientAssertion, "Expected a federated JWT with a numeric expiration.");
        }
    }
}
