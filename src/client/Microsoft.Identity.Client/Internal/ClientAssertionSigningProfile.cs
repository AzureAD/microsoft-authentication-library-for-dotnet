// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Formats.Asn1;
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
        private const string MlDsa44Es256PublicKeyOid = "1.3.6.1.5.5.7.6.40";
        private const string MlDsa65Es256PublicKeyOid = "1.3.6.1.5.5.7.6.45";
        private const string MlDsa65Es384PublicKeyOid = "1.3.6.1.5.5.7.6.46";
        private const string MlDsa87Es384PublicKeyOid = "1.3.6.1.5.5.7.6.49";
        private const string P256CurveOid = "1.2.840.10045.3.1.7";
        private const string P384CurveOid = "1.3.132.0.34";
        private const string P521CurveOid = "1.3.132.0.35";
        private const string Secp256k1CurveOid = "1.3.132.0.10";

        private ClientAssertionSigningProfile(
            string algorithm,
            HashAlgorithmName hashAlgorithm = default,
            int signatureSize = 0,
            RSASignaturePadding rsaPadding = null,
            bool isComposite = false)
        {
            Algorithm = algorithm;
            HashAlgorithm = hashAlgorithm;
            SignatureSize = signatureSize;
            RsaPadding = rsaPadding;
            IsComposite = isComposite;
        }

        public string Algorithm { get; }
        internal HashAlgorithmName HashAlgorithm { get; }
        internal int SignatureSize { get; }
        internal RSASignaturePadding RsaPadding { get; }
        internal bool IsComposite { get; }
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
                MlDsa44Es256PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-44-ES256", isComposite: true),
                MlDsa65Es256PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-65-ES256", isComposite: true),
                MlDsa65Es384PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-65-ES384", isComposite: true),
                MlDsa87Es384PublicKeyOid => ResolveMlDsa(certificate, "ML-DSA-87-ES384", isComposite: true),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "The certificate key algorithm is not supported for client assertions.")
            };
        }

        private static ClientAssertionSigningProfile ResolveMlDsa(X509Certificate2 certificate, string algorithm, bool isComposite = false)
        {
            byte[] parameters = certificate.GetKeyAlgorithmParameters();
            if (parameters is not null && parameters.Length != 0)
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion,
                    "The ML-DSA certificate is invalid: subject public-key AlgorithmIdentifier parameters must be absent. Obtain a correctly encoded ML-DSA certificate; do not remove its subject or public key.");
            }

            const X509KeyUsageFlags assertionSigningUsages =
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation;
            const X509KeyUsageFlags allowed =
                assertionSigningUsages | X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign;
            foreach (X509Extension extension in certificate.Extensions)
            {
                if (extension is X509KeyUsageExtension usage &&
                    ((usage.KeyUsages & assertionSigningUsages) == 0 || (usage.KeyUsages & ~allowed) != 0))
                {
                    throw new MsalClientException(
                        MsalError.InvalidClientAssertion,
                        "The ML-DSA certificate key usage does not permit client assertion signing.");
                }
            }

            return new ClientAssertionSigningProfile(algorithm, isComposite: isComposite);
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
                    "ECDSA client assertions require named curve parameters. Explicit or malformed EC parameters are not supported.", ex);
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
                Secp256k1CurveOid => new ClientAssertionSigningProfile("ES256K", HashAlgorithmName.SHA256, 64),
                _ => throw new MsalClientException(
                    MsalError.InvalidClientAssertion,
                    "Client assertions support only the P-256, P-384, P-521 and secp256k1 elliptic curves.")
            };
        }

    }
}
