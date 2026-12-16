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
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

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
        [TestCategory("MlDsaProvider")]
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
        [TestCategory("MlDsaProvider")]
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

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void SigningLoggerCannotChangeNativeSelection(bool loggerThrows)
        {
            // Arrange
            var events = new List<string>();
            var logger = Substitute.For<ILoggerAdapter>();
            logger.When(log => log.Log(LogLevel.Info, Arg.Any<string>(), Arg.Any<string>())).Do(call =>
            {
                events.Add(call.ArgAt<string>(2));
                if (loggerThrows)
                {
                    throw new PlatformNotSupportedException("A diagnostic must not change the signing result.");
                }
            });
            using (var key = new PolicyTestKey())
            {
                byte[] data = Encoding.ASCII.GetBytes("header.payload");

                // Act
                byte[] signature = MlDsaCertificateSigner.Sign(key, data, logger);

                // Assert
                Assert.HasCount(1, events);
                StringAssert.StartsWith(events[0], "ML-DSA signing backend=Native; outcome=success; nativeHResult=0x00000000;");
                Assert.HasCount(MLDsaAlgorithm.MLDsa44.SignatureSizeInBytes, signature);
                Assert.AreEqual(0, key.PrivateExports);
                Assert.AreEqual(1, key.SignAttempts);
            }
        }

        [TestMethod]
        [DataRow(unchecked((int)0x80090010))] // NTE_PERM
        [DataRow(unchecked((int)0x80090016))] // NTE_BAD_KEYSET
        [DataRow(unchecked((int)0x80090005))] // NTE_BAD_DATA
        public void OtherProviderErrorsNeverExportOrRetry(int error)
        {
            // Arrange
            string diagnostic = null;
            var logger = Substitute.For<ILoggerAdapter>();
            logger.When(log => log.Log(LogLevel.Info, Arg.Any<string>(), Arg.Any<string>())).Do(call =>
            {
                diagnostic = call.ArgAt<string>(2);
                throw new PlatformNotSupportedException("A diagnostic must not replace the provider failure.");
            });
            using (var key = new PolicyTestKey(new CryptographicException(error)))
            {
                // Act
                CryptographicException exception = Assert.ThrowsExactly<CryptographicException>(() =>
                    MlDsaCertificateSigner.Sign(key, new byte[] { 1 }, logger));

                // Assert
                Assert.AreEqual(error, exception.HResult);
                StringAssert.StartsWith(diagnostic, $"ML-DSA signing backend=Native; outcome=failure; nativeHResult=0x{error:X8};");
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(0, key.PrivateExports);
            }
        }

        [TestMethod]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44")]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65")]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87")]
        [TestCategory("MlDsaProvider")]
        public void ConcurrentNativeCallsUseIndependentHandles(string oid, string algorithm)
        {
            // Arrange
            RequireMlDsaSupport();
            using (var fixture = new MlDsaCertificateFixture(oid, algorithm))
            {
                byte[] data = Encoding.ASCII.GetBytes("header.payload");

                // Act / Assert
                Parallel.For(0, 16, _ =>
                {
                    using (MLDsa key = fixture.Certificate.GetMLDsaPrivateKey())
                    {
                        byte[] signature = MlDsaCertificateSigner.Sign(key, data);
                        Assert.IsTrue(key.VerifyData(data, signature));
                    }
                });
            }
        }

        [TestMethod]
        [DataRow("2.16.840.1.101.3.4.3.17")]
        [DataRow("2.16.840.1.101.3.4.3.18")]
        [DataRow("2.16.840.1.101.3.4.3.19")]
        public void MlDsaSubjectKeyParametersMustBeAbsent(string oid)
        {
            // Arrange
            using (X509Certificate2 certificate = CreatePublicCertificate(
                oid, new byte[1312], new byte[] { 5, 0 }))
            {
                // Act
                MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => ClientAssertionSigningProfile.Resolve(certificate, true));

                // Assert
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
            }
        }

        public static IEnumerable<object[]> MlDsaKeyUsageCases
        {
            get
            {
                foreach (var algorithm in new[]
                {
                    (Oid: "2.16.840.1.101.3.4.3.17", Name: "ML-DSA-44", Size: 1312),
                    (Oid: "2.16.840.1.101.3.4.3.18", Name: "ML-DSA-65", Size: 1952),
                    (Oid: "2.16.840.1.101.3.4.3.19", Name: "ML-DSA-87", Size: 2592)
                })
                {
                    foreach (X509KeyUsageFlags? usage in new X509KeyUsageFlags?[]
                    {
                        null,
                        X509KeyUsageFlags.DigitalSignature,
                        X509KeyUsageFlags.NonRepudiation,
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation,
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign,
                        X509KeyUsageFlags.NonRepudiation | X509KeyUsageFlags.CrlSign,
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation |
                            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                    })
                    {
                        yield return new object[] { algorithm.Oid, algorithm.Name, algorithm.Size, usage, true };
                    }
                    foreach (X509KeyUsageFlags usage in new[]
                    {
                        X509KeyUsageFlags.None,
                        X509KeyUsageFlags.KeyCertSign,
                        X509KeyUsageFlags.CrlSign,
                        X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                        X509KeyUsageFlags.KeyEncipherment,
                        X509KeyUsageFlags.DataEncipherment,
                        X509KeyUsageFlags.KeyAgreement,
                        X509KeyUsageFlags.EncipherOnly,
                        X509KeyUsageFlags.DecipherOnly,
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                        X509KeyUsageFlags.NonRepudiation | X509KeyUsageFlags.KeyAgreement
                    })
                    {
                        yield return new object[] { algorithm.Oid, algorithm.Name, algorithm.Size, usage, false };
                    }
                }
            }
        }

        [TestMethod]
        [DynamicData(nameof(MlDsaKeyUsageCases))]
        public void MlDsaKeyUsagePermitsAssertionSigning(
            string oid, string algorithm, int publicKeySize, X509KeyUsageFlags? usage, bool accepted)
        {
            // Arrange
            using (X509Certificate2 certificate = CreatePublicCertificate(oid, new byte[publicKeySize], usage: usage))
            {
                var crypto = new RecordingCryptographyManager();
                var jwt = new JsonWebToken(crypto, TestConstants.ClientId, "aud");
                if (accepted)
                {
                    // Act
                    jwt.Sign(certificate, false, true);

                    // Assert
                    Assert.AreEqual(algorithm, crypto.Algorithm);
                    Assert.AreEqual(1, crypto.SigningAttempts);
                    return;
                }

                // Act / Assert: no private key or native ML-DSA support is needed.
                var error = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
                Assert.AreEqual(0, crypto.SigningAttempts);
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow(X509KeyUsageFlags.KeyCertSign)]
        [DataRow(X509KeyUsageFlags.CrlSign)]
        [DataRow(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign)]
        public async Task CaOnlyUsageFailsBeforeSigningOrTokenHttpAsync(X509KeyUsageFlags usage)
        {
            RequireMlDsaSupport();
            foreach (var algorithm in new[]
            {
                (Oid: "2.16.840.1.101.3.4.3.17", Name: "ML-DSA-44"),
                (Oid: "2.16.840.1.101.3.4.3.18", Name: "ML-DSA-65"),
                (Oid: "2.16.840.1.101.3.4.3.19", Name: "ML-DSA-87")
            })
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture(algorithm.Oid, algorithm.Name, usage: usage))
            {
                // Arrange
                var crypto = new RecordingCryptographyManager();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager)
                    .WithInstanceDiscovery(false)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(crypto))
                    .WithCertificate(fixture.Certificate)
                    .Build();
                int posts = 0;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = _ => posts++
                });

                // Act
                MsalClientException error = await Assert.ThrowsExactlyAsync<MsalClientException>(
                    () => app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
                Assert.AreEqual(0, crypto.SigningAttempts);
                Assert.AreEqual(0, posts);
                Assert.AreEqual(1, harness.HttpManager.QueueSize);
                harness.HttpManager.ClearQueue();
            }
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        [TestCategory("MlDsaProvider")]
        public void NativeSigningWorksWithNonexportableCngKey()
        {
            // Arrange
            RequireMlDsaSupport();
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                if (fixture.Key is not MLDsaCng cng)
                {
                    Assert.Inconclusive("This test specifically exercises a nonexportable Windows CNG key.");
                    return;
                }
                byte[] data = new byte[] { 1, 2, 3 };

                // Act
                byte[] signature = MlDsaCertificateSigner.Sign(fixture.Key, data);

                // Assert
                using (CngKey key = cng.GetKey())
                {
                    Assert.AreEqual(CngExportPolicies.None, key.ExportPolicy);
                }
                Assert.IsTrue(fixture.Key.VerifyData(data, signature));
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", false)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", false)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", false)]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", true)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", true)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", true)]
        public async Task CertificateCallbackRotatesRequestProfileAsync(string oid, string algorithm, bool sendX5C)
        {
            // Arrange
            RequireMlDsaSupport();
            using (var harness = CreateTestHarness())
            using (var first = new MlDsaCertificateFixture(oid, algorithm))
            using (var replacement = new MlDsaCertificateFixture(oid, algorithm))
            using (ECDsa ecKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (X509Certificate2 ecCertificate = new CertificateRequest("CN=Callback rotation", ecKey, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var crypto = new CommonCryptographyManager();
                X509Certificate2 current = first.Certificate;
                int callbacks = 0;
                int posts = 0;
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithAuthority(TestConstants.AuthorityTenant)
                    .WithHttpManager(harness.HttpManager)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(crypto))
                    .WithCertificate(_ => { callbacks++; return Task.FromResult(current); }, new CertificateOptions())
                    .OnMsalServiceFailure((_, failure) =>
                    {
                        Assert.AreSame(first.Certificate, failure.ClientCertificate);
                        current = replacement.Certificate;
                        return Task.FromResult(true);
                    })
                    .Build();

                MockHttpMessageHandler Handler(X509Certificate2 certificate, MLDsa key)
                {
                    return new MockHttpMessageHandler
                    {
                        ExpectedMethod = System.Net.Http.HttpMethod.Post,
                        ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                        AdditionalRequestValidation = request =>
                        {
                            posts++;
                            var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
                            string assertion = form[OAuth2Parameter.ClientAssertion];
                            if (key is not null)
                            {
                                AssertMlDsaAssertion(certificate, key, assertion, algorithm, key.Algorithm.SignatureSizeInBytes, sendX5C);
                            }
                            else
                            {
                                string[] segments = assertion.Split('.');
                                var jwt = new JwtSecurityToken(assertion);
                                Assert.AreEqual("ES256", jwt.Header.Alg);
                                Assert.AreEqual(sendX5C, jwt.Header.ContainsKey("x5c"));
                                if (sendX5C)
                                { Assert.AreEqual(Convert.ToBase64String(certificate.RawData), jwt.Header["x5c"]); }
                                using (SHA256 sha = SHA256.Create())
                                { Assert.AreEqual(Base64UrlHelpers.Encode(sha.ComputeHash(certificate.RawData)), jwt.Header["x5t#S256"]); }
                                Assert.IsTrue(ecKey.VerifyData(Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]),
                                    Base64UrlHelpers.DecodeBytes(segments[2]), HashAlgorithmName.SHA256));
                            }
                        }
                    };
                }

                // Act / Assert: cache hits do not re-invoke the callback; refresh uses the replacement key.
                harness.HttpManager.AddMockHandler(Handler(first.Certificate, first.Key));
                await app.AcquireTokenForClient(TestConstants.s_scope).WithSendX5C(sendX5C).ExecuteAsync().ConfigureAwait(false);
                var cached = await app.AcquireTokenForClient(TestConstants.s_scope).WithSendX5C(sendX5C).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(1, callbacks);
                current = replacement.Certificate;
                harness.HttpManager.AddMockHandler(Handler(replacement.Certificate, replacement.Key));
                await app.AcquireTokenForClient(TestConstants.s_scope).WithSendX5C(sendX5C).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
                current = ecCertificate;
                harness.HttpManager.AddMockHandler(Handler(ecCertificate, null));
                await app.AcquireTokenForClient(TestConstants.s_scope).WithSendX5C(sendX5C).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);

                // A service retry resolves the callback again, including after an ECDSA -> ML-DSA transition.
                current = first.Certificate;
                var rejected = harness.HttpManager.AddFailureTokenEndpointResponse("invalid_client", TestConstants.AuthorityTenant);
                rejected.ExpectedUrl = null;
                rejected.AdditionalRequestValidation = Handler(first.Certificate, first.Key).AdditionalRequestValidation;
                harness.HttpManager.AddMockHandler(Handler(replacement.Certificate, replacement.Key));
                await app.AcquireTokenForClient(TestConstants.s_scope).WithSendX5C(sendX5C).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(5, callbacks);
                Assert.AreEqual(5, posts);
                Assert.IsTrue(first.Certificate.HasPrivateKey);
                Assert.IsTrue(replacement.Certificate.HasPrivateKey);
                Assert.IsTrue(first.Key.VerifyData(new byte[] { 1 }, first.Key.SignData(new byte[] { 1 })));
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        public async Task NativeSigningFailurePreventsTokenPostAsync()
        {
            // Arrange
            RequireMlDsaSupport();
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                int posts = 0;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = _ => posts++
                });
                var crypto = new KeyAccessFailureManager(new KeySigningFailureSigner());
                int callbacks = 0;
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(crypto))
                    .WithCertificate(_ => { callbacks++; return Task.FromResult(fixture.Certificate); }, new CertificateOptions()).Build();

                // Act / Assert: signing must fail before consuming the queued token handler.
                MsalClientException error = await Assert.ThrowsExactlyAsync<MsalClientException>(
                    () => app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);
                Assert.AreEqual(MsalError.CryptographicError, error.ErrorCode);
                Assert.AreEqual(1, callbacks);
                Assert.AreEqual(0, posts);
                Assert.AreEqual(1, harness.HttpManager.QueueSize);
                harness.HttpManager.ClearQueue();
            }
        }

        [TestMethod]
        public void NativeSigningDoesNotRequirePublicKeyExport()
        {
            // Arrange
            using (var key = new PolicyTestKey { RejectPublicExport = true })
            {
                // Act
                MlDsaCertificateSigner.Sign(key, new byte[] { 1 });
                // Assert
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(0, key.PrivateExports);
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow("NotSupported", MsalError.PlatformNotSupported)]
        [DataRow("PlatformNotSupported", MsalError.PlatformNotSupported)]
        [DataRow("NteNotSupported", MsalError.CryptographicError)]
        public async Task UnsupportedNativeSigningDoesNotExportOrPostAsync(string failureKind, string expectedCode)
        {
            // Arrange
            RequireMlDsaSupport();
            Exception cause = failureKind switch
            {
                "NotSupported" => new NotSupportedException(),
                "PlatformNotSupported" => new PlatformNotSupportedException(),
                _ => new CryptographicException(unchecked((int)0x80090029))
            };
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                var signer = new KeySigningFailureSigner(cause);
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager)
                    .WithInstanceDiscovery(false)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(
                        new KeyAccessFailureManager(signer)))
                    .WithCertificate(fixture.Certificate)
                    .Build();
                int posts = 0;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = _ => posts++
                });

                // Act
                var error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(expectedCode, error.ErrorCode);
                Assert.AreSame(cause, error.InnerException);
                Assert.AreEqual(1, signer.SigningAttempts);
                Assert.AreEqual(0, signer.PrivateExports);
                Assert.AreEqual(0, posts);
                Assert.AreEqual(1, harness.HttpManager.QueueSize);
                harness.HttpManager.ClearQueue();
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow(false)]
        [DataRow(true)]
        public async Task PublicNonPiiLoggingDoesNotMaskNativeSigningFailureAsync(bool throwingLogger)
        {
            // Arrange
            RequireMlDsaSupport();
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                var logs = new List<string>();
                var signingFailureSigner = new KeySigningFailureSigner();
                var crypto = new KeyAccessFailureManager(signingFailureSigner);
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager).WithInstanceDiscovery(false)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(crypto))
                    .WithCertificate(fixture.Certificate)
                    .WithLogging((_, message, pii) =>
                    {
                        Assert.IsFalse(pii);
                        logs.Add(message);
                        if (throwingLogger && message.Contains("ML-DSA signing backend="))
                        { throw new NotSupportedException("SENSITIVE_LOGGING_SENTINEL"); }
                    }, LogLevel.Info, enablePiiLogging: false).BuildConcrete();
                crypto.SigningLogger = app.ServiceBundle.ApplicationLogger;
                int posts = 0;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = _ => posts++
                });

                // Act
                MsalClientException error = await Assert.ThrowsExactlyAsync<MsalClientException>(
                    () => app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(MsalError.CryptographicError, error.ErrorCode);
                StringAssert.Contains(error.InnerException.Message, "SENSITIVE_NATIVE_SENTINEL");
                Assert.AreEqual(unchecked((int)0x80090010), error.InnerException.HResult);
                string text = string.Join("\n", logs);
                StringAssert.Contains(text, "ML-DSA signing backend=Native; outcome=failure;");
                StringAssert.Contains(text, "nativeHResult=0x80090010");
                Assert.DoesNotContain("SENSITIVE_", text);
                Assert.AreEqual(0, posts);
                Assert.AreEqual(1, signingFailureSigner.SigningAttempts);
                Assert.AreEqual(1, harness.HttpManager.QueueSize);
                harness.HttpManager.ClearQueue();
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        public void CertificateAlgorithmMismatchUsesInvalidClientAssertion()
        {
            // Arrange
            RequireMlDsaSupport();
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                // Act
                var error = Assert.ThrowsExactly<MsalClientException>(() =>
                    new MlDsaCertificateSigner().SignCertificate("header.payload", fixture.Certificate, "ML-DSA-65"));

                // Assert
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
                StringAssert.Contains(error.Message, "different ML-DSA algorithms");
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow(true, MsalError.PlatformNotSupported)]
        [DataRow(false, MsalError.InvalidClientAssertion)]
        public async Task KeyAcquisitionFailurePreservesItsErrorCodeAsync(bool unsupportedPlatform, string expectedCode)
        {
            RequireMlDsaSupport();
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                Exception cause = unsupportedPlatform ? new PlatformNotSupportedException() : new NotSupportedException();
                var signer = new KeyAccessFailureSigner(cause);
                var crypto = new KeyAccessFailureManager(signer);
                var logs = new List<string>();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager).WithInstanceDiscovery(false)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(crypto))
                    .WithCertificate(fixture.Certificate)
                    .WithLogging((_, message, _) => logs.Add(message), LogLevel.Info, enablePiiLogging: false)
                    .BuildConcrete();
                crypto.SigningLogger = app.ServiceBundle.ApplicationLogger;
                int posts = 0;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = System.Net.Http.HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = _ => posts++
                });

                var error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);
                Assert.AreEqual(expectedCode, error.ErrorCode);
                Assert.AreSame(cause, error.InnerException);
                Assert.AreEqual(1, signer.Attempts);
                Assert.AreEqual(0, posts);
                Assert.IsFalse(logs.Exists(message => message.Contains("ML-DSA signing backend=")),
                    "No key was acquired, so native signing diagnostics must not be emitted.");
                Assert.AreEqual(1, harness.HttpManager.QueueSize);
                harness.HttpManager.ClearQueue();
            }
        }

        private sealed class KeyAccessFailureManager : CommonCryptographyManager
        {
            private readonly MlDsaCertificateSigner _signer;
            internal ILoggerAdapter SigningLogger { get; set; }
            internal KeyAccessFailureManager(MlDsaCertificateSigner signer) { _signer = signer; }
            internal override byte[] SignClientAssertionInput(string input, X509Certificate2 certificate,
                ClientAssertionSigningProfile profile) =>
                _signer.SignCertificate(input, certificate, profile.Algorithm, SigningLogger);
        }

        private sealed class KeyAccessFailureSigner : MlDsaCertificateSigner
        {
            private readonly Exception _failure;
            internal int Attempts { get; private set; }
            internal KeyAccessFailureSigner(Exception failure) { _failure = failure; }
            internal override MLDsa GetPrivateKey(X509Certificate2 certificate)
            {
                Attempts++;
                throw _failure;
            }
        }

        private sealed class KeySigningFailureSigner : MlDsaCertificateSigner
        {
            private readonly Exception _failure;
            private PolicyTestKey _key;
            internal int SigningAttempts => _key?.SignAttempts ?? 0;
            internal int PrivateExports => _key?.PrivateExports ?? 0;

            internal KeySigningFailureSigner(Exception failure = null)
            {
                _failure = failure ?? new SensitiveSigningException();
            }

            internal override MLDsa GetPrivateKey(X509Certificate2 certificate)
            {
                _key = new PolicyTestKey(_failure);
                return _key;
            }
        }

        private sealed class SensitiveSigningException : CryptographicException
        {
            internal SensitiveSigningException() : base("SENSITIVE_NATIVE_SENTINEL")
            {
                HResult = unchecked((int)0x80090010);
            }
        }

        private sealed class PolicyTestKey : MLDsa
        {
            private readonly Exception _signingFailure;
            internal int SignAttempts { get; private set; }
            internal int PrivateExports { get; private set; }
            internal bool RejectPublicExport { get; set; }

            internal PolicyTestKey(Exception signingFailure = null) : base(MLDsaAlgorithm.MLDsa44)
            {
                _signingFailure = signingFailure;
            }

            protected override void SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination)
            {
                SignAttempts++;
                if (_signingFailure is not null)
                { throw _signingFailure; }
                destination.Clear();
            }
            protected override void ExportMLDsaPublicKeyCore(Span<byte> destination)
            {
                if (RejectPublicExport)
                { throw new NotSupportedException("The native signing path does not need public-key export."); }
                destination.Clear();
            }
            protected override void ExportMLDsaPrivateKeyCore(Span<byte> destination)
            {
                PrivateExports++;
                throw new InvalidOperationException("The native signing path must not export a key.");
            }
            protected override void ExportMLDsaPrivateSeedCore(Span<byte> destination)
            {
                PrivateExports++;
                throw new NotSupportedException();
            }
            protected override bool TryExportPkcs8PrivateKeyCore(Span<byte> destination, out int bytesWritten)
            {
                PrivateExports++;
                throw new NotSupportedException();
            }
            protected override bool VerifyDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
            protected override void SignPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, Span<byte> destination) => throw new NotSupportedException();
            protected override bool VerifyPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
            protected override void SignMuCore(ReadOnlySpan<byte> externalMu, Span<byte> destination) => throw new NotSupportedException();
            protected override bool VerifyMuCore(ReadOnlySpan<byte> externalMu, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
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

            public MlDsaCertificateFixture(string oid, string algorithm, bool exportable = false, X509KeyUsageFlags? usage = null)
            {
                try
                {
                    if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                    {
                        var parameters = new CngKeyCreationParameters
                        {
                            ExportPolicy = exportable
                                ? CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport
                                : CngExportPolicies.None
                        };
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
                    using (X509Certificate2 publicCertificate = CreatePublicCertificate(oid, Key.ExportMLDsaPublicKey(), usage: usage))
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
                if (Environment.GetEnvironmentVariable("MSAL_REQUIRE_NATIVE_MLDSA") == "1")
                {
                    Assert.Fail("This validation run requires an ML-DSA-capable native provider.");
                }
                Assert.Inconclusive("The runtime's native crypto provider does not support ML-DSA.");
            }
        }
#pragma warning restore SYSLIB5006

        private static X509Certificate2 LoadPublicCertificateFixture(string fileName)
        {
            return X509CertificateLoader.LoadCertificateFromFile(ResourceHelper.GetTestResourceRelativePath(Path.Combine("MlDsa", fileName)));
        }

        internal static X509Certificate2 CreatePublicCertificate(
            string oid, byte[] publicKey, byte[] parameters = null, X509KeyUsageFlags? usage = null)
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
                            if (parameters is not null)
                            {
                                tbs.WriteEncodedValue(parameters);
                            }
                        }
                        tbs.WriteBitString(publicKey);
                    }
                    if (usage.HasValue)
                    {
                        using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3, true)))
                        using (tbs.PushSequence())
                        using (tbs.PushSequence())
                        {
                            tbs.WriteObjectIdentifier("2.5.29.15");
                            tbs.WriteBoolean(true);
                            tbs.WriteOctetString(new X509KeyUsageExtension(usage.Value, true).RawData);
                        }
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
                return X509CertificateLoader.LoadCertificate(certificate.Encode());
            }
        }

        private sealed class RecordingCryptographyManager : CommonCryptographyManager
        {
            public string Algorithm { get; private set; }
            public IDictionary<string, object> Headers { get; private set; }
            public int SigningAttempts { get; private set; }
            public bool ThrowOnSigning { get; set; }

            internal override byte[] SignClientAssertionInput(
                string input, X509Certificate2 certificate, ClientAssertionSigningProfile signingProfile)
            {
                SigningAttempts++;
                Algorithm = signingProfile.Algorithm;
                Headers = new JwtSecurityToken(input + ".AA").Header;
                if (ThrowOnSigning)
                {
                    throw new CryptographicException("Simulated ML-DSA signing failure.");
                }
                return new byte[] { 1 };
            }
        }
    }
}
