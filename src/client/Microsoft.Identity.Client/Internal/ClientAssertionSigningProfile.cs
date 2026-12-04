// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.Internal
{
    internal class ClientAssertionSigningProfile
    {
        private readonly bool _useSha256Thumbprint;

        private ClientAssertionSigningProfile(string algorithm, bool useSha256Thumbprint = true)
        {
            Algorithm = algorithm;
            _useSha256Thumbprint = useSha256Thumbprint;
        }

        public string Algorithm { get; }

        public static ClientAssertionSigningProfile Resolve(X509Certificate2 certificate, bool useSha2AndPss)
        {
            return certificate.PublicKey.Oid.Value switch
            {
                "1.2.840.113549.1.1.1" => RsaSigningProfile.Resolve(useSha2AndPss),
                "1.2.840.10045.2.1" => ResolveEc(certificate),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "The certificate key algorithm is not supported for client assertions.")
            };
        }

        private static ClientAssertionSigningProfile ResolveEc(X509Certificate2 certificate)
        {
            string curve;
            try
            {
                // Named-curve identity matters: unrelated curves can have the same key size.
                var reader = new AsnReader(certificate.PublicKey.EncodedParameters.RawData, AsnEncodingRules.DER);
                curve = reader.ReadObjectIdentifier();
                reader.ThrowIfNotEmpty();
            }
            catch (AsnContentException ex)
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion,
                    "ECDSA client assertions require named NIST curve parameters. Explicit or malformed EC parameters are not supported.", ex);
            }

            foreach (X509Extension extension in certificate.Extensions)
            {
                if (extension is X509KeyUsageExtension usage &&
                    (usage.KeyUsages & X509KeyUsageFlags.KeyAgreement) != 0 &&
                    (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) == 0)
                {
                    throw new MsalClientException(MsalError.InvalidClientAssertion,
                        "An ECDH-only certificate cannot sign client assertions. Supply an ECDSA signing certificate.");
                }
            }

            return curve switch
            {
                "1.2.840.10045.3.1.7" => new ClientAssertionSigningProfile("ES256"),
                "1.3.132.0.34" => new ClientAssertionSigningProfile("ES384"),
                "1.3.132.0.35" => new ClientAssertionSigningProfile("ES512"),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "Client assertions support only the P-256, P-384 and P-521 elliptic curves.")
            };
        }

        public virtual string Sign(Func<ClientAssertionSigningProfile, string> createAssertion)
        {
            return createAssertion(this);
        }

        public IDictionary<string, object> CreateHeaderClaims(X509Certificate2 certificate, bool sendX5C)
        {
            var headers = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "typ", "JWT" },
                { _useSha256Thumbprint ? "x5t#S256" : "x5t", ComputeThumbprint(certificate) }
            };

            if (sendX5C)
            {
                headers.Add("x5c", Convert.ToBase64String(certificate.RawData));
            }

            return headers;
        }

        public void ValidateTokenSize(string payload, IDictionary<string, object> headers)
        {
            // These generated header names/values are unescaped ASCII strings. Count their
            // compact JSON without serializing the header a second time in the JWT backend.
            long headerLength = "{\"alg\":\"\"}".Length + Algorithm.Length;
            foreach (var header in headers)
            {
                headerLength += ",\"\":\"\"".Length + header.Key.Length + ((string)header.Value).Length;
            }

            long encodedHeaderLength = (headerLength * 4 + 2) / 3;
            long encodedPayloadLength = ((long)Encoding.UTF8.GetByteCount(payload) * 4 + 2) / 3;
            if (encodedHeaderLength + encodedPayloadLength + 1 > 65536)
            {
                throw new MsalClientException(MsalError.EncodedTokenTooLong);
            }
        }

        private string ComputeThumbprint(X509Certificate2 certificate)
        {
            try
            {
                if (!_useSha256Thumbprint)
                {
                    return Base64UrlHelpers.Encode(certificate.GetCertHash());
                }

                using (var hasher = SHA256.Create())
                {
                    return Base64UrlHelpers.Encode(hasher.ComputeHash(certificate.RawData));
                }
            }
            catch (CryptographicException ex)
            {
                throw new MsalClientException(MsalError.CryptographicError, MsalErrorMessage.CryptographicError, ex);
            }
        }

        private sealed class RsaSigningProfile : ClientAssertionSigningProfile
        {
            private static readonly ClientAssertionSigningProfile s_legacy = new ClientAssertionSigningProfile("RS256", false);
            private static readonly RsaSigningProfile s_modern = new RsaSigningProfile();

            private RsaSigningProfile() : base("PS256")
            {
            }

            public static ClientAssertionSigningProfile Resolve(bool useSha2AndPss)
            {
                return useSha2AndPss ? s_modern : s_legacy;
            }

            public override string Sign(Func<ClientAssertionSigningProfile, string> createAssertion)
            {
                try
                {
                    return createAssertion(this);
                }
                catch (CryptographicException)
                {
                    // Preserve released RSA provider compatibility, including Entra authorities.
                    // Only RSA can retry with the legacy RS256 / SHA-1 thumbprint profile.
                    return createAssertion(s_legacy);
                }
            }
        }
    }
}
