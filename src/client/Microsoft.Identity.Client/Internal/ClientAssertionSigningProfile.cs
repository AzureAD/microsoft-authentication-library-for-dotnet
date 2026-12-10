// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Formats.Asn1;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Microsoft.Identity.Client.Internal
{
    internal sealed class ClientAssertionSigningProfile
    {
        private const string RsaPublicKeyOid = "1.2.840.113549.1.1.1"; // rsaEncryption (RSA public key).
        private const string EcPublicKeyOid = "1.2.840.10045.2.1"; // id-ecPublicKey (elliptic-curve public key).
        private const string MlDsa44PublicKeyOid = "2.16.840.1.101.3.4.3.17";
        private const string MlDsa65PublicKeyOid = "2.16.840.1.101.3.4.3.18";
        private const string MlDsa87PublicKeyOid = "2.16.840.1.101.3.4.3.19";
        private const string P256CurveOid = "1.2.840.10045.3.1.7";
        private const string P384CurveOid = "1.3.132.0.34";
        private const string P521CurveOid = "1.3.132.0.35";

        private ClientAssertionSigningProfile(
            string algorithm,
            HashAlgorithmName hashAlgorithm = default,
            int signatureSize = 0,
            RSASignaturePadding rsaPadding = null)
        {
            Algorithm = algorithm;
            HashAlgorithm = hashAlgorithm;
            SignatureSize = signatureSize;
            RsaPadding = rsaPadding;
        }

        public string Algorithm { get; }
        internal HashAlgorithmName HashAlgorithm { get; }
        internal int SignatureSize { get; }
        internal RSASignaturePadding RsaPadding { get; }
        internal bool UseSha256Thumbprint => Algorithm != "RS256";
        internal static ClientAssertionSigningProfile LegacyRsa { get; } =
            new ClientAssertionSigningProfile("RS256", HashAlgorithmName.SHA256, rsaPadding: RSASignaturePadding.Pkcs1);
        private static readonly ClientAssertionSigningProfile s_modernRsa =
            new ClientAssertionSigningProfile("PS256", HashAlgorithmName.SHA256, rsaPadding: RSASignaturePadding.Pss);

        public static ClientAssertionSigningProfile Resolve(X509Certificate2 certificate, bool useRsaPssAndSha256Thumbprint)
        {
            return certificate.PublicKey.Oid.Value switch
            {
                RsaPublicKeyOid => useRsaPssAndSha256Thumbprint ? s_modernRsa : LegacyRsa,
                EcPublicKeyOid => ResolveEc(certificate),
                MlDsa44PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-44"),
                MlDsa65PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-65"),
                MlDsa87PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-87"),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "The certificate key algorithm is not supported for client assertions.")
            };
        }

#pragma warning disable SYSLIB5006 // Only used by explicitly opted-in composite credentials.
        internal static ClientAssertionSigningProfile ResolveComposite(X509Certificate2 certificate, CompositeMLDsa key)
        {
            string algorithm = key.Algorithm.Name switch
            {
                "MLDSA44-ECDSA-P256-SHA256" => "ML-DSA-44-ES256",
                "MLDSA65-ECDSA-P256-SHA512" => "ML-DSA-65-ES256",
                "MLDSA65-ECDSA-P384-SHA512" => "ML-DSA-65-ES384",
                "MLDSA87-ECDSA-P384-SHA512" => "ML-DSA-87-ES384",
                _ => throw new MsalClientException(MsalError.InvalidClientAssertion,
                    "This composite algorithm is not supported for client assertions.")
            };

            using (CompositeMLDsa publicKey = certificate.GetCompositeMLDsaPublicKey())
            {
                if (publicKey is null ||
                    !string.Equals(publicKey.Algorithm.Name, key.Algorithm.Name, StringComparison.Ordinal) ||
                    !publicKey.ExportCompositeMLDsaPublicKey().SequenceEqual(key.ExportCompositeMLDsaPublicKey()))
                {
                    throw new MsalClientException(MsalError.InvalidClientAssertion,
                        "The certificate and supplied composite key must have the same algorithm and complete public key.");
                }
            }

            return ResolveMlDsa(certificate, algorithm);
        }
#pragma warning restore SYSLIB5006

        private static ClientAssertionSigningProfile ResolveMlDsa(X509Certificate2 certificate, string algorithm)
        {
            byte[] parameters = certificate.GetKeyAlgorithmParameters();
            if (parameters is not null && parameters.Length != 0)
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion,
                    "The ML-DSA certificate is invalid: subject public-key AlgorithmIdentifier parameters must be absent. Obtain a correctly encoded ML-DSA certificate; do not remove its subject or public key.");
            }

            const X509KeyUsageFlags allowed = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation |
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign;
            foreach (X509Extension extension in certificate.Extensions)
            {
                if (extension is X509KeyUsageExtension usage &&
                    ((usage.KeyUsages & allowed) == 0 || (usage.KeyUsages & ~allowed) != 0))
                {
                    throw new MsalClientException(MsalError.InvalidClientAssertion, "Obtain an ML-DSA certificate with signature-only key usage.");
                }
            }

            return new ClientAssertionSigningProfile(algorithm);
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
                P256CurveOid => new ClientAssertionSigningProfile("ES256", HashAlgorithmName.SHA256, 64),
                P384CurveOid => new ClientAssertionSigningProfile("ES384", HashAlgorithmName.SHA384, 96),
                P521CurveOid => new ClientAssertionSigningProfile("ES512", HashAlgorithmName.SHA512, 132),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "Client assertions support only the P-256, P-384 and P-521 elliptic curves.")
            };
        }

    }
}
