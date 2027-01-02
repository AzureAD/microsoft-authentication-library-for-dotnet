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
    /// <summary>
    /// Creates the req_cnf_proof that binds a bearer federated assertion to an mTLS PoP certificate.
    /// </summary>
    internal static class BearerFicProof
    {
        private static readonly TimeSpan ProofLifetime = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Creates a proof over the client assertion in a fully composed token request form. It runs before
        /// OnBeforeTokenRequest handlers; a handler that changes the assertion owns the consequences.
        /// </summary>
        internal static string Create(IReadOnlyDictionary<string, string> form, X509Certificate2 certificate, ICryptographyManager crypto)
        {
            if (form.ContainsKey(OAuth2Parameter.RequestConfirmation) || form.ContainsKey(OAuth2Parameter.RequestConfirmationProof) ||
                !form.TryGetValue(OAuth2Parameter.ClientAssertionType, out string type) || type != OAuth2AssertionType.JwtBearer ||
                !form.TryGetValue(OAuth2Parameter.TokenType, out string tokenType) || tokenType != Constants.MtlsPoPTokenType ||
                !form.TryGetValue(OAuth2Parameter.ClientAssertion, out string assertion) || string.IsNullOrWhiteSpace(assertion))
            {
                throw new MsalClientException(MsalError.InvalidCredentialMaterial, MsalErrorMessage.BearerFicProofRequestInvalid);
            }

            return Create(assertion, certificate, crypto, DateTimeOffset.UtcNow);
        }

        // Internal for tests, which need a fixed clock.
        internal static string Create(string assertion, X509Certificate2 certificate, ICryptographyManager crypto, DateTimeOffset now)
        {
            // The assertion is opaque to MSAL (it may be a JWS, a JWE or another format) and ESTS validates it.
            // The proof only needs to outlive the token request.
            long expiry = now.Add(ProofLifetime).ToUnixTimeSeconds();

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
    }
}
