// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
    [DeploymentItem("Resources/MlDsa", "MlDsa")]
    public class ClientAssertionMlDsaTests : TestBase
    {
        [TestMethod]
        [DataRow("ML-DSA-44-rsa-issued.cer", "ML-DSA-44")]
        [DataRow("ML-DSA-44-mldsa-issued.cer", "ML-DSA-44")]
        [DataRow("ML-DSA-44-self-signed.cer", "ML-DSA-44")]
        [DataRow("ML-DSA-65-rsa-issued.cer", "ML-DSA-65")]
        [DataRow("ML-DSA-65-mldsa-issued.cer", "ML-DSA-65")]
        [DataRow("ML-DSA-65-self-signed.cer", "ML-DSA-65")]
        [DataRow("ML-DSA-87-rsa-issued.cer", "ML-DSA-87")]
        [DataRow("ML-DSA-87-mldsa-issued.cer", "ML-DSA-87")]
        [DataRow("ML-DSA-87-self-signed.cer", "ML-DSA-87")]
        [DataRow("RSA-3072-rsa-issued.cer", "RSA")]
        [DataRow("RSA-3072-mldsa-issued.cer", "RSA")]
        [DataRow("ECDSA-P256-rsa-issued.cer", "ES256")]
        [DataRow("ECDSA-P256-mldsa-issued.cer", "ES256")]
        public void PublicCertificateFixturesUseSubjectKeyAndThumbprint(string fileName, string algorithm)
        {
            // Arrange
            using (X509Certificate2 certificate = LoadPublicCertificateFixture(fileName))
            {
                Assert.IsFalse(certificate.HasPrivateKey);
                foreach (bool useSha2AndPss in new[] { false, true })
                {
                    foreach (bool sendX5C in new[] { false, true })
                    {
                        var crypto = new RecordingCryptographyManager();
                        var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");
                        bool useSha256Thumbprint = algorithm != "RSA" || useSha2AndPss;
                        string expectedAlgorithm = algorithm == "RSA" ? (useSha2AndPss ? "PS256" : "RS256") : algorithm;

                        // Act
                        jwt.Sign(certificate, sendX5C, useSha2AndPss);

                        // Assert
                        Assert.AreEqual(expectedAlgorithm, crypto.Algorithm);
                        Assert.AreEqual(1, crypto.SigningAttempts);
                        Assert.AreEqual("JWT", crypto.Headers["typ"]);
                        Assert.IsFalse(crypto.Headers.ContainsKey(useSha256Thumbprint ? "x5t" : "x5t#S256"));
                        using (SHA256 sha256 = SHA256.Create())
                        {
                            byte[] thumbprint = useSha256Thumbprint ? sha256.ComputeHash(certificate.RawData) : certificate.GetCertHash();
                            Assert.AreEqual(Base64UrlHelpers.Encode(thumbprint), crypto.Headers[useSha256Thumbprint ? "x5t#S256" : "x5t"]);
                        }
                        Assert.AreEqual(sendX5C, crypto.Headers.ContainsKey("x5c"));
                        if (sendX5C)
                        {
                            Assert.AreEqual(Convert.ToBase64String(certificate.RawData), crypto.Headers["x5c"]);
                        }
                    }
                }
            }
        }

        [TestMethod]
        [DataRow("2.16.840.1.101.3.4.3.17")]
        [DataRow("2.16.840.1.101.3.4.3.18")]
        [DataRow("2.16.840.1.101.3.4.3.19")]
        public void MlDsaSigningFailureDoesNotFallBackToRsa(string oid)
        {
            // Arrange
            using (X509Certificate2 certificate = CreatePublicCertificate(oid, new byte[1312]))
            {
                var crypto = new RecordingCryptographyManager { ThrowOnSigning = true };
                var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");

                // Act
                Assert.ThrowsExactly<CryptographicException>(() => jwt.Sign(certificate, false, true));

                // Assert
                Assert.AreEqual(1, crypto.SigningAttempts);
            }
        }

        [TestMethod]
        [DataRow("ML-DSA-44-rsa-issued.cer")]
        [DataRow("ML-DSA-44-mldsa-issued.cer")]
        [DataRow("ML-DSA-44-self-signed.cer")]
        [DataRow("ML-DSA-65-rsa-issued.cer")]
        [DataRow("ML-DSA-65-mldsa-issued.cer")]
        [DataRow("ML-DSA-65-self-signed.cer")]
        [DataRow("ML-DSA-87-rsa-issued.cer")]
        [DataRow("ML-DSA-87-mldsa-issued.cer")]
        [DataRow("ML-DSA-87-self-signed.cer")]
        public void MlDsaCertificateWithoutPrivateKeyIsRejected(string fileName)
        {
            // Arrange
            using (X509Certificate2 certificate = LoadPublicCertificateFixture(fileName))
            {
                var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud");

                // Act
                MsalClientException exception = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));

                // Assert
                Assert.AreEqual(MsalError.CertWithoutPrivateKey, exception.ErrorCode);
            }
        }

#pragma warning disable SYSLIB5006 // Exercise the experimental BCL backport without exposing it through MSAL APIs.
        [TestMethod]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", 2420, false)]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", 2420, true)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", 3309, false)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", 3309, true)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", 4627, false)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", 4627, true)]
        public void MlDsaAssertionsUsePureSignatures(string oid, string algorithm, int signatureLength, bool sendX5C)
        {
            // Arrange
            RequireMlDsaSupport();
            const string payload = """{"sub":"client","custom":"\u0061","aud":"first","aud":"second"}""";
            using (var fixture = new MlDsaCertificateFixture(oid, algorithm))
            {
                MLDsa key = fixture.Key;
                X509Certificate2 certificate = fixture.Certificate;
                var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, "aud", payload);

                // Act
                string assertion = jwt.Sign(certificate, sendX5C, true);

                // Assert
                AssertMlDsaAssertion(certificate, key, assertion, algorithm, signatureLength, sendX5C);
                Assert.AreEqual(payload, Base64UrlHelpers.Decode(assertion.Split('.')[1]));
                byte[] input = Encoding.ASCII.GetBytes(assertion.Substring(0, assertion.LastIndexOf('.')));
                byte[] signature = Base64UrlHelpers.DecodeBytes(assertion.Split('.')[2]);
                Assert.IsFalse(key.VerifyData(input, signature, new byte[] { 1 }));
                input[0] ^= 1;
                Assert.IsFalse(key.VerifyData(input, signature));
                if (key is MLDsaCng)
                {
                    Assert.Throws<CryptographicException>(() => key.ExportPkcs8PrivateKey());
                }
            }
        }

        [TestMethod]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", 2420)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", 3309)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", 4627)]
        public async Task AcquireTokenForClientSendsMlDsaAssertionAsync(string oid, string algorithm, int signatureLength)
        {
            // Arrange
            RequireMlDsaSupport();
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture(oid, algorithm))
            {
                MLDsa key = fixture.Key;
                X509Certificate2 certificate = fixture.Certificate;
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager)
                    .WithCertificate(certificate)
                    .Build();
                bool assertionValidated = false;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = request =>
                    {
                        string body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        IDictionary<string, string> form = CoreHelpers.ParseKeyValueList(body, '&', true, null);
                        Assert.AreEqual(OAuth2AssertionType.JwtBearer, form[OAuth2Parameter.ClientAssertionType]);
                        AssertMlDsaAssertion(certificate, key, form[OAuth2Parameter.ClientAssertion], algorithm, signatureLength, true);
                        assertionValidated = true;
                    }
                });

                // Act
                AuthenticationResult result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithSendX5C(true)
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.IsTrue(assertionValidated);
                Assert.IsNotNull(result.AccessToken);
            }
        }

        private static void AssertMlDsaAssertion(
            X509Certificate2 certificate, MLDsa key, string assertion, string algorithm, int signatureLength, bool sendX5C)
        {
            string[] segments = assertion.Split('.');
            byte[] signature = Base64UrlHelpers.DecodeBytes(segments[2]);
            using (MLDsa verifier = MLDsa.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo()))
            {
                Assert.IsTrue(verifier.VerifyData(Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]), signature));
            }
            Assert.HasCount(signatureLength, signature);
            var token = new JwtSecurityToken(assertion);
            Assert.AreEqual(algorithm, token.Header.Alg);
            Assert.AreEqual("JWT", token.Header.Typ);
            Assert.IsFalse(token.Header.ContainsKey("x5t"));
            Assert.IsFalse(token.Header.ContainsKey("kid"));
            Assert.AreEqual(sendX5C, token.Header.ContainsKey("x5c"));
            if (sendX5C)
            {
                Assert.AreEqual(Convert.ToBase64String(certificate.RawData), token.Header["x5c"]);
            }
            using (SHA256 sha256 = SHA256.Create())
            {
                Assert.AreEqual(Base64UrlHelpers.Encode(sha256.ComputeHash(certificate.RawData)), token.Header["x5t#S256"]);
            }
        }

        private sealed class MlDsaCertificateFixture : IDisposable
        {
            private readonly CngKey _persistedKey;

            public MlDsaCertificateFixture(string oid, string algorithm)
            {
                try
                {
                    if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                    {
                        var parameters = new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None };
                        parameters.Parameters.Add(new CngProperty(
                            "ParameterSetName", Encoding.Unicode.GetBytes(algorithm.Substring("ML-DSA-".Length) + "\0"), CngPropertyOptions.None));
                        _persistedKey = CngKey.Create(new CngAlgorithm("ML-DSA"), "MSAL-MLDSA-Test-" + Guid.NewGuid().ToString("N"), parameters);
                        Key = new MLDsaCng(_persistedKey);
                    }
                    else
                    {
                        Key = MLDsa.GenerateKey(algorithm switch
                        {
                            "ML-DSA-44" => MLDsaAlgorithm.MLDsa44,
                            "ML-DSA-65" => MLDsaAlgorithm.MLDsa65,
                            "ML-DSA-87" => MLDsaAlgorithm.MLDsa87,
                            _ => throw new ArgumentException("Unknown test algorithm.", nameof(algorithm))
                        });
                    }
                    using (X509Certificate2 publicCertificate = CreatePublicCertificate(oid, Key.ExportMLDsaPublicKey()))
                    {
                        Certificate = publicCertificate.CopyWithPrivateKey(Key);
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public MLDsa Key { get; }
            public X509Certificate2 Certificate { get; }

            public void Dispose()
            {
                Certificate?.Dispose();
                Key?.Dispose();
                if (_persistedKey is not null)
                {
                    try
                    {
                        _persistedKey.Delete();
                    }
                    finally
                    {
                        _persistedKey.Dispose();
                    }
                }
            }
        }

        private static void RequireMlDsaSupport()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.Inconclusive("The runtime's native crypto provider does not support ML-DSA.");
            }
        }
#pragma warning restore SYSLIB5006

        private static X509Certificate2 LoadPublicCertificateFixture(string fileName)
        {
            return new X509Certificate2(ResourceHelper.GetTestResourceRelativePath(Path.Combine("MlDsa", fileName)));
        }

        private static X509Certificate2 CreatePublicCertificate(string oid, byte[] publicKey)
        {
            using (RSA issuerKey = RSA.Create(2048))
            {
                var signatureAlgorithm = new AsnWriter(AsnEncodingRules.DER);
                using (signatureAlgorithm.PushSequence())
                {
                    signatureAlgorithm.WriteObjectIdentifier("1.2.840.113549.1.1.11");
                    signatureAlgorithm.WriteNull();
                }

                // Older CertificateRequest APIs cannot emit absent ML-DSA algorithm parameters.
                var tbs = new AsnWriter(AsnEncodingRules.DER);
                using (tbs.PushSequence())
                {
                    using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                    {
                        tbs.WriteInteger(2);
                    }
                    tbs.WriteInteger(1);
                    tbs.WriteEncodedValue(signatureAlgorithm.Encode());
                    tbs.WriteEncodedValue(new X500DistinguishedName("CN=RSA issuer").RawData);
                    using (tbs.PushSequence())
                    {
                        tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(-1));
                        tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(1));
                    }
                    tbs.WriteEncodedValue(new X500DistinguishedName("CN=ML-DSA test").RawData);
                    using (tbs.PushSequence())
                    {
                        using (tbs.PushSequence())
                        {
                            tbs.WriteObjectIdentifier(oid);
                        }
                        tbs.WriteBitString(publicKey);
                    }
                }

                byte[] encodedTbs = tbs.Encode();
                var certificate = new AsnWriter(AsnEncodingRules.DER);
                using (certificate.PushSequence())
                {
                    certificate.WriteEncodedValue(encodedTbs);
                    certificate.WriteEncodedValue(signatureAlgorithm.Encode());
                    certificate.WriteBitString(issuerKey.SignData(encodedTbs, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                }
                return new X509Certificate2(certificate.Encode());
            }
        }

        private sealed class RecordingCryptographyManager : CommonCryptographyManager
        {
            public string Algorithm { get; private set; }
            public IDictionary<string, object> Headers { get; private set; }
            public int SigningAttempts { get; private set; }
            public bool ThrowOnSigning { get; set; }

            public override string CreateClientAssertion(
                string payload, X509Certificate2 certificate, ClientAssertionSigningProfile signingProfile, IDictionary<string, object> headerClaims)
            {
                SigningAttempts++;
                Algorithm = signingProfile.Algorithm;
                Headers = headerClaims;
                if (ThrowOnSigning)
                {
                    throw new CryptographicException("Simulated ML-DSA signing failure.");
                }
                return "assertion";
            }
        }
    }
}
