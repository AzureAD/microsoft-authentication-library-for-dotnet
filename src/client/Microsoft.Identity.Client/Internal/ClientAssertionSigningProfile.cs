// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.Internal
{
    internal class ClientAssertionSigningProfile
    {
        private const string RsaPublicKeyOid = "1.2.840.113549.1.1.1"; // rsaEncryption (RSA public key).
        private const string EcPublicKeyOid = "1.2.840.10045.2.1"; // id-ecPublicKey (elliptic-curve public key).
        private const string MlDsa44PublicKeyOid = "2.16.840.1.101.3.4.3.17";
        private const string MlDsa65PublicKeyOid = "2.16.840.1.101.3.4.3.18";
        private const string MlDsa87PublicKeyOid = "2.16.840.1.101.3.4.3.19";
        private const string P256CurveOid = "1.2.840.10045.3.1.7";
        private const string P384CurveOid = "1.3.132.0.34";
        private const string P521CurveOid = "1.3.132.0.35";

        private readonly bool _useX5TS256ClaimInHeader;
        private readonly Func<ICryptographyManager, string, X509Certificate2, byte[]> _signer;

        private ClientAssertionSigningProfile(
            string algorithm,
            Func<ICryptographyManager, string, X509Certificate2, byte[]> signer,
            bool useX5TS256ClaimInHeader = true)
        {
            Algorithm = algorithm;
            _signer = signer;
            _useX5TS256ClaimInHeader = useX5TS256ClaimInHeader;
        }

        public string Algorithm { get; }

        public static ClientAssertionSigningProfile Resolve(X509Certificate2 certificate, bool useRsaPssAndSha256Thumbprint)
        {
            return certificate.PublicKey.Oid.Value switch
            {
                RsaPublicKeyOid => RsaSigningProfile.Resolve(useRsaPssAndSha256Thumbprint),
                EcPublicKeyOid => ResolveEc(certificate),
                MlDsa44PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-44"),
                MlDsa65PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-65"),
                MlDsa87PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-87"),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "The certificate key algorithm is not supported for client assertions.")
            };
        }

        private static ClientAssertionSigningProfile ResolveMlDsa(X509Certificate2 certificate, string algorithm)
        {
            byte[] parameters = certificate.GetKeyAlgorithmParameters();
            if (parameters is not null && parameters.Length != 0)
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion, "ML-DSA subject public key parameters must be absent.");
            }

            const X509KeyUsageFlags allowed = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation |
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign;
            foreach (X509Extension extension in certificate.Extensions)
            {
                if (extension is X509KeyUsageExtension usage &&
                    ((usage.KeyUsages & allowed) == 0 || (usage.KeyUsages & ~allowed) != 0))
                {
                    throw new MsalClientException(MsalError.InvalidClientAssertion, "ML-DSA certificates must have signature-only key usage.");
                }
            }

            return new ClientAssertionSigningProfile(algorithm,
                (_, message, cert) => CommonCryptographyManager.SignWithMlDsaPrivateKey(message, cert, algorithm));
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
                P256CurveOid => new ClientAssertionSigningProfile("ES256",
                    (_, message, cert) => CommonCryptographyManager.SignWithEcdsaCertificate(message, cert, HashAlgorithmName.SHA256, 64)),
                P384CurveOid => new ClientAssertionSigningProfile("ES384",
                    (_, message, cert) => CommonCryptographyManager.SignWithEcdsaCertificate(message, cert, HashAlgorithmName.SHA384, 96)),
                P521CurveOid => new ClientAssertionSigningProfile("ES512",
                    (_, message, cert) => CommonCryptographyManager.SignWithEcdsaCertificate(message, cert, HashAlgorithmName.SHA512, 132)),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "Client assertions support only the P-256, P-384 and P-521 elliptic curves.")
            };
        }

        public virtual string Sign(Func<ClientAssertionSigningProfile, string> createAssertion)
        {
            return createAssertion(this);
        }

        public byte[] SignData(ICryptographyManager cryptographyManager, string message, X509Certificate2 certificate)
        {
            return _signer(cryptographyManager, message, certificate);
        }

        public IDictionary<string, object> CreateHeaderClaims(X509Certificate2 certificate, bool sendX5C)
        {
            var headers = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "typ", "JWT" },
                { _useX5TS256ClaimInHeader ? "x5t#S256" : "x5t", ComputeThumbprint(certificate) }
            };

            if (sendX5C)
            {
                headers.Add("x5c", Convert.ToBase64String(certificate.RawData));
            }

            return headers;
        }

        private string ComputeThumbprint(X509Certificate2 certificate)
        {
            try
            {
                if (!_useX5TS256ClaimInHeader)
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

        private sealed class RsaSigningProfile : ClientAssertionSigningProfile
        {
            private static readonly ClientAssertionSigningProfile s_legacy = new ClientAssertionSigningProfile("RS256",
                (crypto, message, cert) => crypto.SignWithCertificate(message, cert, RSASignaturePadding.Pkcs1),
                useX5TS256ClaimInHeader: false);
            private static readonly RsaSigningProfile s_modern = new RsaSigningProfile();

            private RsaSigningProfile() : base("PS256",
                (crypto, message, cert) => crypto.SignWithCertificate(message, cert, RSASignaturePadding.Pss))
            {
            }

            public static ClientAssertionSigningProfile Resolve(bool useRsaPssAndSha256Thumbprint)
            {
                return useRsaPssAndSha256Thumbprint ? s_modern : s_legacy;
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
