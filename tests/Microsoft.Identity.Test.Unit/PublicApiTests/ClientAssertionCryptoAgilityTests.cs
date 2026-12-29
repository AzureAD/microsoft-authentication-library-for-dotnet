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
            string curveOid, string algorithm, int signatureLength, bool sendX5C, bool useSha2AndPss)
        {
            // Arrange
            using (ECDsa key = ECDsa.Create(ECCurve.CreateFromValue(curveOid)))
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
        public async Task AcquireTokenForClientSendsEcAssertionAsync(string curveOid, string algorithm, int signatureLength)
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (ECDsa key = ECDsa.Create(ECCurve.CreateFromValue(curveOid)))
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
        public void EcSigningFailureDoesNotFallBackToRsa()
        {
            // Arrange
            using (ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (X509Certificate2 certificate = CreateCertificate(key))
            {
                var crypto = new TestCryptographyManager { ThrowOnSigning = true };
                var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");

                // Act
                Assert.ThrowsExactly<CryptographicException>(() => jwt.Sign(certificate, false, true));

                // Assert
                Assert.AreEqual(1, crypto.SigningAttempts);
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
                    new AsnEncodedData(new byte[] { 0x06, 0x05, 0x2B, 0x81, 0x04, 0x00, 0x0A }),
                    supportedCertificate.PublicKey.EncodedKeyValue);
                var request = new CertificateRequest(new X500DistinguishedName("CN=Unsupported curve"), publicKey, HashAlgorithmName.SHA256);
                using (X509Certificate2 certificate = request.Create(
                    new X500DistinguishedName("CN=Issuer"),
                    X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(1),
                    new byte[] { 1 }))
                {
                    var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud");

                    // Act
                    MsalClientException exception = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));

                    // Assert
                    Assert.AreEqual(MsalError.InvalidClientAssertion, exception.ErrorCode);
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
            using (var certificate = new X509Certificate2(original.RawData))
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
            HashAlgorithmName hash = algorithm == "ES256" ? HashAlgorithmName.SHA256 :
                algorithm == "ES384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA512;
            using (ECDsa publicKey = certificate.GetECDsaPublicKey())
            {
                Assert.IsTrue(publicKey.VerifyData(Encoding.UTF8.GetBytes(segments[0] + "." + segments[1]), signature, hash));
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
