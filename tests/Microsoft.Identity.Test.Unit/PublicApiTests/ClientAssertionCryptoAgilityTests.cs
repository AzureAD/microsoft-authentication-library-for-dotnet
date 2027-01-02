// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
    [TestClass]
    public class ClientAssertionCryptoAgilityTests : TestBase
    {
        [TestMethod]
        [DynamicData(nameof(CompositeKeyUsageCases))]
        public void CompositeProfilesPreserveAssertionSigningKeyUsage(
            string oid, string algorithm, int publicKeySize, X509KeyUsageFlags? usage, bool accepted)
        {
            // Arrange
            string compositeOid = oid switch
            {
                "2.16.840.1.101.3.4.3.17" => "1.3.6.1.5.5.7.6.40",
                "2.16.840.1.101.3.4.3.18" => "1.3.6.1.5.5.7.6.45",
                "2.16.840.1.101.3.4.3.19" => "1.3.6.1.5.5.7.6.49",
                "1.3.6.1.5.5.7.6.46" => oid,
                _ => throw new ArgumentOutOfRangeException(nameof(oid))
            };
            bool usesP384 = algorithm == "ML-DSA-87" || compositeOid == "1.3.6.1.5.5.7.6.46";
            using X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate(
                compositeOid, new byte[publicKeySize + (usesP384 ? 97 : 65)], usage: usage);

            // Act / Assert
            if (accepted)
            {
                ClientAssertionSigningProfile profile = ClientAssertionSigningProfile.Resolve(certificate, false);
                Assert.IsTrue(profile.IsComposite);
                Assert.AreEqual(algorithm + (usesP384 ? "-ES384" : "-ES256"), profile.Algorithm);
            }
            else
            {
                var crypto = new TestCryptographyManager();
                var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");
                MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
                Assert.AreEqual(0, crypto.SigningAttempts);
            }
        }

        public static IEnumerable<object[]> CompositeKeyUsageCases
        {
            get
            {
                foreach (object[] row in ClientAssertionMlDsaTests.MlDsaKeyUsageCases)
                {
                    yield return row;
                    if ((string)row[1] == "ML-DSA-65")
                    {
                        yield return new object[] { "1.3.6.1.5.5.7.6.46", row[1], row[2], row[3], row[4] };
                    }
                }
            }
        }

        [TestMethod]
        public void InconsistentCompositeSigningAlgorithmIsAnInternalError()
        {
            // Arrange
            using X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate(
                "1.3.6.1.5.5.7.6.40", new byte[1312 + 65]);

            // Act
            var error = Assert.ThrowsExactly<MsalException>(() =>
                CompositeMlDsaCertificateSigner.SignCertificate("input", certificate, "ML-DSA-65-ES256"));

            // Assert
            Assert.AreEqual(MsalError.InternalError, error.ErrorCode);
        }

        [TestMethod]
        public void PublicOnlyCompositeCertificateCannotBeUsed()
        {
            // Arrange
            using X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate(
                "1.3.6.1.5.5.7.6.40", new byte[1312 + 65]);

            // Act / Assert
            Assert.AreEqual(MsalError.CertWithoutPrivateKey, Assert.ThrowsExactly<MsalClientException>(() =>
                ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId).WithCertificate(certificate)).ErrorCode);
        }

        [TestMethod]
        public void CompositeP521WithoutAgreedJoseIdentifierIsRejectedBeforeSigning()
        {
            // Arrange
            using X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate(
                "1.3.6.1.5.5.7.6.54", new byte[2592 + 133]);
            var crypto = new TestCryptographyManager();
            var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");

            // Act
            MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));

            // Assert
            Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
            Assert.AreEqual(0, crypto.SigningAttempts);
        }

        [TestMethod]
        [DataRow("1.2.840.10045.3.1.7", "ES256", 64, false, false)]
        [DataRow("1.2.840.10045.3.1.7", "ES256", 64, false, true)]
        [DataRow("1.2.840.10045.3.1.7", "ES256", 64, true, false)]
        [DataRow("1.2.840.10045.3.1.7", "ES256", 64, true, true)]
        [DataRow("1.3.132.0.34", "ES384", 96, false, false)]
        [DataRow("1.3.132.0.34", "ES384", 96, false, true)]
        [DataRow("1.3.132.0.34", "ES384", 96, true, false)]
        [DataRow("1.3.132.0.34", "ES384", 96, true, true)]
        [DataRow("1.3.132.0.35", "ES512", 132, false, false)]
        [DataRow("1.3.132.0.35", "ES512", 132, false, true)]
        [DataRow("1.3.132.0.35", "ES512", 132, true, false)]
        [DataRow("1.3.132.0.35", "ES512", 132, true, true)]
        public void EcAssertionsUseCurveSpecificAlgorithms(
            string curveOid, string algorithm, int signatureLength, bool sendX5C, bool useSha2AndPss) =>
            VerifyEcAssertion(curveOid, algorithm, signatureLength, sendX5C, useSha2AndPss);

        [TestMethod]
        [TestCategory("RequiresSecp256k1")]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public void Secp256k1AssertionsUseES256K(bool sendX5C, bool useSha2AndPss) =>
            VerifyEcAssertion("1.3.132.0.10", "ES256K", 64, sendX5C, useSha2AndPss);

        private void VerifyEcAssertion(
            string curveOid, string algorithm, int signatureLength, bool sendX5C, bool useSha2AndPss)
        {
            // Arrange
            using (ECDsa key = CreateSigningKey(curveOid))
            using (X509Certificate2 certificate = CreateCertificate(key))
            {
                var jwt = new JsonWebToken(
                    new CommonCryptographyManager(),
                    TestConstants.ClientId,
                    TestConstants.AuthorityTestTenant,
                    new Dictionary<string, string> { { "custom", "value" } },
                    appendDefaultClaims: true);

                // Act
                string assertion = jwt.Sign(certificate, sendX5C, useSha2AndPss);

                // Assert
                AssertEcAssertion(certificate, assertion, algorithm, signatureLength, sendX5C);
                Assert.AreEqual("value", new JwtSecurityToken(assertion).Payload["custom"]);
            }
        }

        [TestMethod]
        [DataRow("1.2.840.10045.3.1.7", "ES256", 64)]
        [DataRow("1.3.132.0.34", "ES384", 96)]
        [DataRow("1.3.132.0.35", "ES512", 132)]
        public Task AcquireTokenForClientSendsEcAssertionAsync(string curveOid, string algorithm, int signatureLength) =>
            VerifyEcTokenRequestAsync(curveOid, algorithm, signatureLength);

        [TestMethod]
        [TestCategory("RequiresSecp256k1")]
        public Task AcquireTokenForClientSendsES256KAssertionAsync() =>
            VerifyEcTokenRequestAsync("1.3.132.0.10", "ES256K", 64);

        private async Task VerifyEcTokenRequestAsync(string curveOid, string algorithm, int signatureLength)
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (ECDsa key = CreateSigningKey(curveOid))
            using (X509Certificate2 certificate = CreateCertificate(key))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager)
                    .WithCertificate(certificate)
                    .Build();
                bool assertionValidated = false;
                var handler = new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = request =>
                    {
                        string body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        IDictionary<string, string> form = CoreHelpers.ParseKeyValueList(body, '&', true, null);
                        Assert.AreEqual(OAuth2AssertionType.JwtBearer, form[OAuth2Parameter.ClientAssertionType]);
                        AssertEcAssertion(certificate, form[OAuth2Parameter.ClientAssertion], algorithm, signatureLength, true);
                        assertionValidated = true;
                    }
                };
                harness.HttpManager.AddMockHandler(handler);

                // Act
                AuthenticationResult result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithSendX5C(true)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                // Assert
                Assert.IsTrue(assertionValidated);
                Assert.IsNotNull(result.AccessToken);
            }
        }

        [TestMethod]
        [DataRow("1.2.840.10045.3.1.7", "ES256")]
        [DataRow("1.3.132.0.10", "ES256K")]
        public void EcSigningFailureDoesNotFallBackToRsa(string curveOid, string expectedAlgorithm)
        {
            // Arrange
            var parameters = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
            parameters.WriteObjectIdentifier(curveOid);
            using X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate(
                "1.2.840.10045.2.1", new byte[65], parameters.Encode());
            var crypto = new TestCryptographyManager { ThrowOnSigning = true };
            var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");

            // Act
            Assert.ThrowsExactly<CryptographicException>(() => jwt.Sign(certificate, false, true));

            // Assert
            Assert.AreEqual(expectedAlgorithm, ClientAssertionSigningProfile.Resolve(certificate, true).Algorithm);
            Assert.AreEqual(1, crypto.SigningAttempts);
        }

        private static ECDsa CreateSigningKey(string curveOid)
        {
            try
            {
                return ECDsa.Create(ECCurve.CreateFromValue(curveOid));
            }
            catch (PlatformNotSupportedException) when (curveOid == "1.3.132.0.10")
            {
                Assert.Inconclusive("The platform provider does not support secp256k1 key generation.");
                throw;
            }
        }

        [TestMethod]
        public void UnsupportedEcCurveIsRejectedEvenWhenItHas256BitKeyMaterial()
        {
            // Arrange
            using (ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (X509Certificate2 supportedCertificate = CreateCertificate(key))
            using (RSA issuerKey = RSA.Create(2048))
            {
                var publicKey = new PublicKey(
                    new Oid("1.2.840.10045.2.1"),
                    // brainpoolP256r1: unsupported named-curve metadata with a 256-bit point.
                    new AsnEncodedData(new byte[] { 0x06, 0x09, 0x2B, 0x24, 0x03, 0x03, 0x02, 0x08, 0x01, 0x01, 0x07 }),
                    supportedCertificate.PublicKey.EncodedKeyValue);
                var request = new CertificateRequest(new X500DistinguishedName("CN=Unsupported curve"), publicKey, HashAlgorithmName.SHA256);
                using (X509Certificate2 certificate = request.Create(
                    new X500DistinguishedName("CN=Issuer"),
                    X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(1),
                    new byte[] { 1 }))
                {
                    var crypto = new TestCryptographyManager();
                    var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");

                    // Act
                    MsalClientException exception = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));

                    // Assert
                    Assert.AreEqual(MsalError.InvalidClientAssertion, exception.ErrorCode);
                    Assert.AreEqual(0, crypto.SigningAttempts);
                }
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void UnknownKeyFamilyIsRejectedBeforeSigning(bool useSha2AndPss)
        {
            // Arrange
            using (RSA issuerKey = RSA.Create(2048))
            using (X509Certificate2 issuer = new CertificateRequest(
                "CN=Issuer", issuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                var publicKey = new PublicKey(
                    new Oid("1.2.3.4"),
                    issuer.PublicKey.EncodedParameters,
                    issuer.PublicKey.EncodedKeyValue);
                var request = new CertificateRequest(new X500DistinguishedName("CN=Unknown key family"), publicKey, HashAlgorithmName.SHA256);
                using (X509Certificate2 certificate = request.Create(
                    issuer.SubjectName,
                    X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(1),
                    new byte[] { 1 }))
                {
                    var crypto = new TestCryptographyManager { ThrowOnSigning = true };
                    var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");

                    // Act
                    MsalClientException exception = Assert.ThrowsExactly<MsalClientException>(
                        () => jwt.Sign(certificate, false, useSha2AndPss));

                    // Assert
                    Assert.AreEqual(MsalError.InvalidClientAssertion, exception.ErrorCode);
                    Assert.AreEqual(0, crypto.SigningAttempts);
                }
            }
        }

        [TestMethod]
        public void EcCertificateWithoutPrivateKeyIsRejected()
        {
            // Arrange
            using (ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (X509Certificate2 original = CreateCertificate(key))
            using (var certificate = X509CertificateLoader.LoadCertificate(original.RawData))
            {
                var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud");

                // Act
                MsalClientException exception = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));

                // Assert
                Assert.AreEqual(MsalError.CertWithoutPrivateKey, exception.ErrorCode);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void RawClaimsArePreservedWithoutAddingDefaults(bool useSha2AndPss)
        {
            // Arrange
            const string payload = """{"nested":{"values":[true,null,123]},"custom":"\u0061","aud":"first","aud":"second"}""";
            using (RSA key = RSA.Create(2048))
            using (X509Certificate2 certificate = new CertificateRequest(
                "CN=Raw claims test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud", payload);

                // Act
                string assertion = jwt.Sign(certificate, false, useSha2AndPss);

                // Assert
                Assert.AreEqual(payload, Base64UrlHelpers.Decode(assertion.Split('.')[1]));
                Assert.HasCount(3, new JwtSecurityToken(assertion).Header);
            }
        }

        [TestMethod]
        [DataRow(false, false, false)]
        [DataRow(false, false, true)]
        [DataRow(false, true, false)]
        [DataRow(false, true, true)]
        [DataRow(true, false, false)]
        [DataRow(true, false, true)]
        [DataRow(true, true, false)]
        [DataRow(true, true, true)]
        public void TokenSizeLimitIsEnforcedBeforeSigning(bool useSha2AndPss, bool sendX5C, bool useUnicode)
        {
            // Arrange
            using (RSA key = RSA.Create(2048))
            using (X509Certificate2 certificate = new CertificateRequest(
                "CN=Token size test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                var crypto = new SigningTrackingCryptographyManager();
                string baseline = new JsonWebToken(crypto, TestConstants.ClientId, "aud", "{}")
                    .Sign(certificate, sendX5C, useSha2AndPss);
                int headerLength = baseline.IndexOf('.') + 1;
                char valueCharacter = useUnicode ? '\u00e9' : 'a';
                int bytesPerCharacter = Encoding.UTF8.GetByteCount(valueCharacter.ToString());
                int startLength = ((65536 - headerLength) * 3 / 4 - "{\"custom\":\"\"}".Length) / bytesPerCharacter - 1;
                bool sawSuccess = false;
                bool sawRejection = false;

                for (int offset = 0; offset < 5; offset++)
                {
                    string payload = "{\"custom\":\"" + new string(valueCharacter, startLength + offset) + "\"}";
                    int expectedLength = headerLength + Base64UrlHelpers.EncodeString(payload).Length;
                    int attemptsBefore = crypto.SigningAttempts;
                    var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud", payload);

                    // Act
                    if (expectedLength <= 65536)
                    {
                        string assertion = jwt.Sign(certificate, sendX5C, useSha2AndPss);

                        // Assert
                        Assert.AreEqual(expectedLength, assertion.LastIndexOf('.'));
                        Assert.AreEqual(attemptsBefore + 1, crypto.SigningAttempts);
                        sawSuccess = true;
                    }
                    else
                    {
                        MsalClientException exception = Assert.ThrowsExactly<MsalClientException>(
                            () => jwt.Sign(certificate, sendX5C, useSha2AndPss));

                        // Assert
                        Assert.AreEqual(MsalError.EncodedTokenTooLong, exception.ErrorCode);
                        Assert.AreEqual(attemptsBefore, crypto.SigningAttempts);
                        sawRejection = true;
                    }
                }

                Assert.IsTrue(sawSuccess);
                Assert.IsTrue(sawRejection);
            }
        }

        [TestMethod]
        [DataRow(1024, false)]
        [DataRow(1024, true)]
        [DataRow(2048, false)]
        [DataRow(2048, true)]
        public void RsaAssertionsPreserveSignatureAndHeaders(int keySize, bool useSha2AndPss)
        {
            // Arrange
            using (RSA key = RSA.Create(keySize))
            using (X509Certificate2 certificate = new CertificateRequest(
                "CN=RSA assertion test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud");

                // Act
                string assertion = jwt.Sign(certificate, true, useSha2AndPss);

                // Assert
                var decoded = new JwtSecurityToken(assertion);
                Assert.AreEqual(useSha2AndPss ? "PS256" : "RS256", decoded.Header.Alg);
                Assert.IsTrue(decoded.Header.ContainsKey(useSha2AndPss ? "x5t#S256" : "x5t"));
                Assert.IsFalse(decoded.Header.ContainsKey(useSha2AndPss ? "x5t" : "x5t#S256"));
                Assert.HasCount(4, decoded.Header);
                string[] segments = assertion.Split('.');
                Assert.IsTrue(key.VerifyData(
                    Encoding.UTF8.GetBytes(segments[0] + "." + segments[1]),
                    Base64UrlHelpers.DecodeBytes(segments[2]),
                    HashAlgorithmName.SHA256,
                    useSha2AndPss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1));
            }
        }

        [TestMethod]
        public void RsaCompatibilityRetryRebuildsHeaderButPreservesPayload()
        {
            // Arrange
            using (RSA key = RSA.Create(2048))
            using (X509Certificate2 certificate = new CertificateRequest(
                "CN=Retry", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                var manager = new RsaRetryCryptographyManager();
                var jwt = new JsonWebToken(manager, TestConstants.ClientId, "aud");

                // Act
                string assertion = jwt.Sign(certificate, true, true);

                // Assert
                Assert.HasCount(2, manager.Inputs);
                string[] first = manager.Inputs[0].Split('.');
                string[] second = manager.Inputs[1].Split('.');
                Assert.AreEqual(first[1], second[1]);
                Assert.AreNotEqual(first[0], second[0]);
                var decoded = new JwtSecurityToken(assertion);
                Assert.AreEqual("RS256", decoded.Header.Alg);
                Assert.AreEqual(Base64UrlHelpers.Encode(certificate.GetCertHash()), decoded.Header["x5t"]);
                Assert.IsFalse(decoded.Header.ContainsKey("x5t#S256"));
                Assert.AreEqual(Convert.ToBase64String(certificate.RawData), decoded.Header["x5c"]);
                Assert.IsTrue(key.VerifyData(Encoding.UTF8.GetBytes(manager.Inputs[1]),
                    Base64UrlHelpers.DecodeBytes(assertion.Split('.')[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
        }

        private sealed class RsaRetryCryptographyManager : CommonCryptographyManager
        {
            internal List<string> Inputs { get; } = new List<string>();
            public override byte[] SignWithRsa(string message, X509Certificate2 certificate, RSASignaturePadding signaturePadding)
            {
                Inputs.Add(message);
                if (signaturePadding == RSASignaturePadding.Pss) { throw new CryptographicException("Injected PSS incompatibility."); }
                return base.SignWithRsa(message, certificate, signaturePadding);
            }
        }

        private static X509Certificate2 CreateCertificate(ECDsa key)
        {
            return new CertificateRequest("CN=EC assertion test", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        private static void AssertEcAssertion(
            X509Certificate2 certificate, string assertion, string algorithm, int signatureLength, bool sendX5C)
        {
            var decoded = new JwtSecurityToken(assertion);
            Assert.AreEqual(algorithm, decoded.Header.Alg);
            Assert.AreEqual("JWT", decoded.Header.Typ);
            Assert.HasCount(sendX5C ? 4 : 3, decoded.Header);
            Assert.IsFalse(decoded.Header.ContainsKey("x5t"));
            using (SHA256 sha = SHA256.Create())
            {
                Assert.AreEqual(Base64UrlHelpers.Encode(sha.ComputeHash(certificate.RawData)), decoded.Header["x5t#S256"]);
            }

            Assert.AreEqual(sendX5C, decoded.Header.ContainsKey("x5c"));
            if (sendX5C)
            {
                Assert.AreEqual(Convert.ToBase64String(certificate.RawData), decoded.Header["x5c"]);
            }

            Assert.AreEqual(TestConstants.ClientId, decoded.Issuer);
            Assert.AreEqual(TestConstants.ClientId, decoded.Subject);
            Assert.IsTrue(decoded.Payload.ContainsKey("jti"));
            Assert.AreEqual(JsonWebToken.JwtToAadLifetimeInSeconds,
                Convert.ToInt64(decoded.Payload["exp"]) - Convert.ToInt64(decoded.Payload["nbf"]));
            string[] segments = assertion.Split('.');
            byte[] signature = Base64UrlHelpers.DecodeBytes(segments[2]);
            Assert.HasCount(signatureLength, signature, "JOSE requires fixed-width P1363 signatures, not DER.");
            HashAlgorithmName hash = algorithm == "ES256" || algorithm == "ES256K" ? HashAlgorithmName.SHA256 :
                algorithm == "ES384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA512;
            using (ECDsa publicKey = certificate.GetECDsaPublicKey())
            {
                byte[] input = Encoding.UTF8.GetBytes(segments[0] + "." + segments[1]);
                Assert.IsTrue(publicKey.VerifyData(input, signature, hash));
                input[0] ^= 1;
                Assert.IsFalse(publicKey.VerifyData(input, signature, hash));
            }
        }

        private static string SignPayload(JsonWebToken jwt)
        {
            using (RSA key = RSA.Create(2048))
            using (X509Certificate2 certificate = new CertificateRequest(
                "CN=Payload test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                return Base64UrlHelpers.Decode(jwt.Sign(certificate, false, false).Split('.')[1]);
            }
        }

        [TestMethod]
        public void DefaultClaimsAreEscapedAndCannotBeInjected()
        {
            // Arrange
            const string clientId = "client\",\"admin\":\"true\\";
            const string audience = "https://host/\"x\\y";
            var jwt = new JsonWebToken(new CommonCryptographyManager(), clientId, audience);

            // Act
            using (var doc = System.Text.Json.JsonDocument.Parse(SignPayload(jwt)))
            {
                // Assert
                System.Text.Json.JsonElement root = doc.RootElement;
                Assert.AreEqual(clientId, root.GetProperty("iss").GetString());
                Assert.AreEqual(clientId, root.GetProperty("sub").GetString());
                Assert.AreEqual(audience, root.GetProperty("aud").GetString());
                Assert.IsFalse(root.TryGetProperty("admin", out _));
            }
        }

        [TestMethod]
        public void DictionaryClaimsWithQuotesAndBackslashesAreEscaped()
        {
            // Arrange
            var jwt = new JsonWebToken(
                new CommonCryptographyManager(),
                TestConstants.ClientId,
                "aud",
                new Dictionary<string, string> { { "k\"ey\\", "v\"al\\" } },
                appendDefaultClaims: true);

            // Act
            using (var doc = System.Text.Json.JsonDocument.Parse(SignPayload(jwt)))
            {
                // Assert
                Assert.AreEqual("v\"al\\", doc.RootElement.GetProperty("k\"ey\\").GetString());
            }
        }

        [TestMethod]
        public void ExtraJsonClaimsAreEscapedAndAppendedAfterDefaults()
        {
            // Arrange
            var jwt = new JsonWebToken(
                new CommonCryptographyManager(),
                TestConstants.ClientId,
                "default-aud",
                """{"aud":"custom-aud","q":"a\"b\\c"}""",
                appendDefaultClaims: true);

            // Act
            string payload = SignPayload(jwt);

            // Assert
            using (var doc = System.Text.Json.JsonDocument.Parse(payload))
            {
                Assert.AreEqual("a\"b\\c", doc.RootElement.GetProperty("q").GetString());
                Assert.AreEqual(TestConstants.ClientId, doc.RootElement.GetProperty("iss").GetString());
            }

            Assert.Contains("\"aud\":\"default-aud\"", payload);
            Assert.Contains("\"aud\":\"custom-aud\"", payload);
        }
        [TestMethod]
        public void EmptyExtraJsonObjectWithDefaultsProducesValidPayload()
        {
            // Arrange
            var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud", "{}", appendDefaultClaims: true);

            // Act
            using (var doc = System.Text.Json.JsonDocument.Parse(SignPayload(jwt)))
            {
                // Assert
                Assert.AreEqual("aud", doc.RootElement.GetProperty("aud").GetString());
            }
        }

        [TestMethod]
        [DataRow("\"x\":\"y\",\"exp\":1", true)]
        [DataRow("{\"a\":\"b\"},{\"exp\":1}", true)]
        [DataRow("{\"a\":\"b\"", true)]
        [DataRow("[1,2]", true)]
        [DataRow("\"str\"", true)]
        [DataRow("{\"a\":\"b\",}", false)]
        [DataRow("not json", false)]
        public void MalformedOrNonObjectExtraJsonThrows(string claims, bool appendDefaultClaims)
        {
            // Arrange
            var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud", claims, appendDefaultClaims);

            // Act
            MsalClientException ex = Assert.ThrowsExactly<MsalClientException>(() => SignPayload(jwt));

            // Assert
            Assert.AreEqual(MsalError.JsonParseError, ex.ErrorCode);
        }

        private sealed class SigningTrackingCryptographyManager : CommonCryptographyManager
        {
            public int SigningAttempts { get; private set; }

            public override byte[] SignWithRsa(
                string message, X509Certificate2 certificate, RSASignaturePadding signaturePadding)
            {
                SigningAttempts++;
                return base.SignWithRsa(message, certificate, signaturePadding);
            }
        }

        private sealed class TestCryptographyManager : CommonCryptographyManager
        {
            public int SigningAttempts { get; private set; }

            public bool ThrowOnSigning { get; set; }

            internal override byte[] SignClientAssertionInput(
                string input, X509Certificate2 certificate, ClientAssertionSigningProfile signingProfile)
            {
                SigningAttempts++;
                if (ThrowOnSigning)
                {
                    throw new CryptographicException("Signing failed.");
                }

                return base.SignClientAssertionInput(input, certificate, signingProfile);
            }
        }
    }
}
