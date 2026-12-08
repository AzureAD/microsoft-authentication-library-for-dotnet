// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Reflection;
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
        [TestCategory("SymCrypt")]
        [TestCategory("MlDsaProvider")]
        [DataRow("ML-DSA-44")]
        [DataRow("ML-DSA-65")]
        [DataRow("ML-DSA-87")]
        public void SymCryptCrossVerifiesSeedAndExpandedKeys(string algorithm)
        {
            // Arrange
            RequireSymCryptSupport();
            MLDsaAlgorithm parameters = GetAlgorithm(algorithm);
            byte[] data = Encoding.ASCII.GetBytes("eyJhbGciOiJNTC1EU0EifQ.eyJzdWIiOiJjbGllbnQifQ");
            using (MLDsa generated = MLDsa.GenerateKey(parameters))
            {
                byte[] expanded = generated.ExportMLDsaPrivateKey();
                try
                {
                    using (MLDsa seedless = MLDsa.ImportMLDsaPrivateKey(parameters, expanded))
                    {
                        foreach (MLDsa key in new[] { generated, seedless })
                        {
                            byte[] publicKey = key.ExportMLDsaPublicKey();

                            // Act
                            byte[] signature = SymCryptMlDsa.Sign(key, publicKey, data);

                            // Assert
                            Assert.HasCount(parameters.SignatureSizeInBytes, signature);
                            Assert.IsTrue(key.VerifyData(data, signature));
                            Assert.IsFalse(key.VerifyData(data, signature, new byte[] { 1 }));
                            signature[0] ^= 1;
                            Assert.IsFalse(key.VerifyData(data, signature));
                        }
                        Assert.Throws<CryptographicException>(() => seedless.ExportMLDsaPrivateSeed());
                    }
                }
                finally
                {
                    Array.Clear(expanded, 0, expanded.Length);
                }
            }
        }

        [TestMethod]
        [TestCategory("SymCrypt")]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", false)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", false)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", false)]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", true)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", true)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", true)]
        [TestCategory("MlDsaProvider")]
        public void CapabilityFailureFallsBackUsingTheSameCertificateKey(string oid, string algorithm, bool ncryptError)
        {
            // Arrange: only the capability failure is injected; export, signing and verification are real.
            RequireSymCryptSupport();
            using (var fixture = new MlDsaCertificateFixture(oid, algorithm, exportable: true))
            using (MLDsa associatedKey = fixture.Certificate.GetMLDsaPrivateKey())
            using (var key = new CapabilityTestKey(associatedKey, ncryptError
                ? new CryptographicException(unchecked((int)0x80090029))
                : new PlatformNotSupportedException("Injected signing capability gap.")))
            {
                byte[] data = Encoding.ASCII.GetBytes("eyJ0eXAiOiJKV1QifQ.eyJzdWIiOiJjbGllbnQifQ");
                var events = new List<string>();
                var logger = Substitute.For<ILoggerAdapter>();
                logger.When(log => log.Log(LogLevel.Info, Arg.Any<string>(), Arg.Any<string>())).Do(call =>
                {
                    events.Add(call.ArgAt<string>(2));
                    if (ncryptError)
                    { throw new PlatformNotSupportedException("Injected logging failure."); }
                });

                // Act
                byte[] signature = MlDsaCertificateSigner.Sign(key, fixture.Certificate.GetPublicKey(), data, logger);

                // Assert
                Assert.HasCount(1, events);
                StringAssert.Contains(events[0], "backend=SymCrypt; outcome=success");
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(1, key.PrivateExports);
                Assert.IsTrue(associatedKey.VerifyData(data, signature));
                WriteSignatureEvidence(fixture.Certificate, data, signature, algorithm + (ncryptError ? "-ncrypt" : "-pnse"));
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
                    throw new PlatformNotSupportedException("A diagnostic must not trigger fallback.");
                }
            });
            using (var key = new PolicyTestKey())
            {
                byte[] data = Encoding.ASCII.GetBytes("header.payload");

                // Act
                byte[] signature = MlDsaCertificateSigner.Sign(key, key.ExportMLDsaPublicKey(), data, logger);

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
                    MlDsaCertificateSigner.Sign(key, key.ExportMLDsaPublicKey(), new byte[] { 1 }, logger));

                // Assert
                Assert.AreEqual(error, exception.HResult);
                StringAssert.StartsWith(diagnostic, $"ML-DSA signing backend=Native; outcome=failure; nativeHResult=0x{error:X8};");
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(0, key.PrivateExports);
            }
        }

        [TestMethod]
        [TestCategory("SymCrypt")]
        [TestCategory("MlDsaProvider")]
        [DataRow(false)]
        [DataRow(true)]
        public void FallbackExportFailurePreservesBothCauses(bool unsupportedExport)
        {
            // Arrange
            RequireSymCryptSupport();
            var nativeFailure = new PlatformNotSupportedException("Injected capability failure.");
            Exception exportFailure = unsupportedExport ? new NotSupportedException("SENSITIVE_PROVIDER_MESSAGE") :
                new CryptographicException("SENSITIVE_PROVIDER_MESSAGE");
            string diagnostic = null;
            var logger = Substitute.For<ILoggerAdapter>();
            logger.When(log => log.Log(LogLevel.Info, Arg.Any<string>(), Arg.Any<string>())).Do(call =>
            {
                diagnostic = call.ArgAt<string>(2);
                throw new Exception("A diagnostic must not replace either signing failure.");
            });
            using (var key = new PolicyTestKey(nativeFailure, exportFailure))
            {
                // Act
                CryptographicException error = Assert.ThrowsExactly<CryptographicException>(() =>
                    MlDsaCertificateSigner.Sign(key, key.ExportMLDsaPublicKey(), new byte[] { 1 }, logger));

                // Assert
                var causes = (AggregateException)error.InnerException;
                Assert.AreSame(nativeFailure, causes.InnerExceptions[0]);
                StringAssert.StartsWith(diagnostic, $"ML-DSA signing backend=SymCrypt; outcome=failure; nativeHResult=0x{nativeFailure.HResult:X8};");
                StringAssert.Contains(diagnostic, "fallback=mldsa_symcrypt_export;");
                Assert.DoesNotContain("SENSITIVE_PROVIDER_MESSAGE", diagnostic);
                Assert.AreSame(exportFailure, causes.InnerExceptions[1].InnerException);
                Assert.AreEqual("mldsa_symcrypt_export", ((MsalClientException)causes.InnerExceptions[1]).ErrorCode);
                StringAssert.Contains(error.Message, "private-key export");
                Assert.DoesNotContain("SENSITIVE_PROVIDER_MESSAGE", error.Message);
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(1, key.PrivateExports);
            }
        }

        [TestMethod]
        [TestCategory("SymCrypt")]
        [TestCategory("MlDsaProvider")]
        public void SymCryptRejectsMismatchedAndDisposedKeys()
        {
            // Arrange
            RequireSymCryptSupport();
            using (MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44))
            using (MLDsa different = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44))
            {
                byte[] data = new byte[] { 1, 2, 3 };
                byte[] publicKey = different.ExportMLDsaPublicKey();

                // Act / Assert
                MsalClientException mismatch = Assert.ThrowsExactly<MsalClientException>(() => SymCryptMlDsa.Sign(key, publicKey, data));
                Assert.AreEqual("mldsa_symcrypt_key_import", mismatch.ErrorCode);
                key.Dispose();
                MsalClientException disposed = Assert.ThrowsExactly<MsalClientException>(() => SymCryptMlDsa.Sign(key, publicKey, data));
                Assert.IsInstanceOfType<ObjectDisposedException>(disposed.InnerException);
            }
        }

        [TestMethod]
        [TestCategory("SymCrypt")]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44")]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65")]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87")]
        [TestCategory("MlDsaProvider")]
        public void ConcurrentSymCryptCallsUseIndependentHandles(string oid, string algorithm)
        {
            // Arrange
            RequireSymCryptSupport();
            using (var fixture = new MlDsaCertificateFixture(oid, algorithm, exportable: true))
            {
                byte[] data = Encoding.ASCII.GetBytes("header.payload");
                byte[] publicKey = fixture.Certificate.GetPublicKey();

                // Act / Assert
                Parallel.For(0, 16, _ =>
                {
                    using (MLDsa key = fixture.Certificate.GetMLDsaPrivateKey())
                    {
                        byte[] signature = SymCryptMlDsa.Sign(key, publicKey, data);
                        Assert.IsTrue(key.VerifyData(data, signature));
                    }
                });
            }
        }

        [TestMethod]
        public void MlDsaSubjectKeyParametersMustBeAbsent()
        {
            // Arrange
            using (X509Certificate2 certificate = CreatePublicCertificate(
                "2.16.840.1.101.3.4.3.17", new byte[1312], new byte[] { 5, 0 }))
            {
                // Act
                MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => ClientAssertionSigningProfile.Resolve(certificate, true));

                // Assert
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
            }
        }

        [TestMethod]
        [DataRow(X509KeyUsageFlags.None)]
        [DataRow(X509KeyUsageFlags.KeyAgreement)]
        [DataRow(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment)]
        public void MlDsaKeyUsageMustBeSignatureOnly(X509KeyUsageFlags usage)
        {
            // Arrange
            using (X509Certificate2 certificate = CreatePublicCertificate(
                "2.16.840.1.101.3.4.3.17", new byte[1312], usage: usage))
            {
                // Act
                MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => ClientAssertionSigningProfile.Resolve(certificate, true));

                // Assert
                Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
            }
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        [TestCategory("MlDsaProvider")]
        public void SymCryptNeverChangesNonexportableCngPolicy()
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

                // Act / Assert
                Assert.ThrowsExactly<MsalClientException>(() => SymCryptMlDsa.Sign(
                    fixture.Key, fixture.Certificate.GetPublicKey(), data));
                using (CngKey key = cng.GetKey())
                {
                    Assert.AreEqual(CngExportPolicies.None, key.ExportPolicy);
                }
                Assert.IsTrue(fixture.Key.VerifyData(data, MlDsaCertificateSigner.Sign(fixture.Key, fixture.Certificate.GetPublicKey(), data)));
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", false, false)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", false, false)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", false, false)]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", true, false)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", true, false)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", true, false)]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", false, true)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", false, true)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", false, true)]
        [DataRow("2.16.840.1.101.3.4.3.17", "ML-DSA-44", true, true)]
        [DataRow("2.16.840.1.101.3.4.3.18", "ML-DSA-65", true, true)]
        [DataRow("2.16.840.1.101.3.4.3.19", "ML-DSA-87", true, true)]
        public async Task CertificateCallbackRotatesRequestProfileAsync(string oid, string algorithm, bool sendX5C, bool injectedCapabilityFailure)
        {
            // Arrange: inject only signing failure, never callback resolution, metadata or JWT construction.
            if (injectedCapabilityFailure)
            { RequireSymCryptSupport(); }
            else
            { RequireMlDsaSupport(); }
            using (var harness = CreateTestHarness())
            using (var first = new MlDsaCertificateFixture(oid, algorithm, exportable: injectedCapabilityFailure))
            using (var replacement = new MlDsaCertificateFixture(oid, algorithm, exportable: injectedCapabilityFailure))
            using (ECDsa ecKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (X509Certificate2 ecCertificate = new CertificateRequest("CN=Callback rotation", ecKey, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var crypto = new CallbackTestCryptographyManager(injectedCapabilityFailure ? unchecked((int)0x80090029) : (int?)null);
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
                Assert.AreEqual(injectedCapabilityFailure ? 4 : 0, crypto.PrivateExports);
                Assert.IsTrue(first.Certificate.HasPrivateKey);
                Assert.IsTrue(replacement.Certificate.HasPrivateKey);
                Assert.IsTrue(first.Key.VerifyData(new byte[] { 1 }, first.Key.SignData(new byte[] { 1 })));
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CallbackInjectedSigningFailurePreventsTokenPostAsync(bool fallbackExportDenied)
        {
            // Arrange
            RequireSymCryptSupport();
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var crypto = new CallbackTestCryptographyManager(fallbackExportDenied ?
                    unchecked((int)0x80090029) : unchecked((int)0x80090010), fallbackExportDenied);
                int callbacks = 0;
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(harness.HttpManager)
                    .WithPlatformProxy(new ConfidentialClientWithCertTests.TestCryptographyPlatformProxy(crypto))
                    .WithCertificate(_ => { callbacks++; return Task.FromResult(fixture.Certificate); }, new CertificateOptions()).Build();

                // Act / Assert: no token handler is queued; any POST fails the mock instead of satisfying this assertion.
                await Assert.ThrowsAsync<CryptographicException>(() => app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);
                Assert.AreEqual(1, callbacks);
                Assert.AreEqual(fallbackExportDenied ? 1 : 0, crypto.PrivateExports);
            }
        }

        [TestMethod]
        public void NativeSigningDoesNotRequirePublicKeyExport()
        {
            // Arrange
            using (var key = new PolicyTestKey { RejectPublicExport = true })
            {
                // Act
                MlDsaCertificateSigner.Sign(key, new byte[MLDsaAlgorithm.MLDsa44.PublicKeySizeInBytes], new byte[] { 1 });
                // Assert
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(0, key.PrivateExports);
            }
        }

        [TestMethod]
        [DataRow(false, false, "x64", "mldsa_symcrypt_platform")]
        [DataRow(true, false, "x86", "mldsa_symcrypt_architecture")]
        public void UnsupportedSymCryptTargetsHaveActionableErrors(bool windows, bool linux, string architecture, string code)
        {
            MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => SymCryptMlDsa.GetRuntimeIdentifier(windows, linux, architecture));
            Assert.AreEqual(code, error.ErrorCode);
        }

        [TestMethod]
        [DataRow("abi")]
        [DataRow("key_import")]
        [DataRow("signing")]
        public void SymCryptNativeErrorsIdentifyTheirStage(string stage)
        {
            // Deterministic native error injection uses the same result-checking boundary as real native calls.
            MsalClientException error = Assert.ThrowsExactly<MsalClientException>(() => SymCryptMlDsa.Check(0x8001, stage));
            Assert.AreEqual("mldsa_symcrypt_" + stage, error.ErrorCode);
            StringAssert.Contains(error.Message, "00008001");
            StringAssert.Contains(SymCryptMlDsa.DescribeFailure(error), "00008001");
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [DataRow("mldsa_symcrypt_asset_missing", false)]
        [DataRow("mldsa_symcrypt_asset_missing", true)]
        [DataRow("mldsa_symcrypt_export", false)]
        [DataRow("mldsa_symcrypt_export", true)]
        public async Task PublicNonPiiLoggingRetainsBothSigningFailuresAsync(string code, bool throwingLogger)
        {
            // Arrange: inject the native capability and adapter failure, retaining real assertion orchestration.
            RequireMlDsaSupport();
            using (var harness = CreateTestHarness())
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44"))
            {
                var logs = new List<string>();
                var crypto = new DiagnosticTestCryptographyManager(code);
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
                CryptographicException error = await Assert.ThrowsExactlyAsync<CryptographicException>(
                    () => app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                var causes = (AggregateException)error.InnerException;
                Assert.HasCount(2, causes.InnerExceptions);
                Assert.AreEqual(code, ((MsalClientException)causes.InnerExceptions[1]).ErrorCode);
                string text = string.Join("\n", logs);
                StringAssert.Contains(text, "nativeHResult=0x80090029");
                StringAssert.Contains(text, "fallback=" + code);
                StringAssert.Contains(text, "fallbackHResult=0x80090010");
                Assert.DoesNotContain("SENSITIVE_", text);
                Assert.AreEqual(0, posts);
                Assert.AreEqual(1, crypto.NativeAttempts);
                Assert.AreEqual(1, crypto.FallbackAttempts);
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
                    "No key was acquired: neither native signing nor the fallback/export path may be entered.");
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

        [TestMethod]
        [DataRow(true, @"C:\host", true)]
        [DataRow(true, "C:/host", true)]
        [DataRow(true, @"\\server\share", true)]
        [DataRow(true, "C:relative", false)]
        [DataRow(true, @"\current-drive", false)]
        [DataRow(true, "relative", false)]
        [DataRow(false, "/tmp/extracted", true)]
        [DataRow(false, "relative", false)]
        public void NativeProbePathsMustNotDependOnCurrentDirectory(bool windows, string path, bool expected)
        {
            Assert.AreEqual(expected, SymCryptMlDsa.IsFullyQualifiedNativePath(path, windows));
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

#if NET8_0_OR_GREATER
        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [TestCategory("SymCrypt")]
        public void MeasureSameManagerSigningWithoutNetwork()
        {
            // Arrange: the direct adapter mode measures a hypothetical cache opportunity, not a product cache.
            RequireSymCryptSupport();
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44", exportable: true))
            {
                var manager = new MeasuredCryptographyManager();
                var measurements = new List<object>();
                foreach (string mode in new[] { "native", "injected-capability-failure", "direct-adapter-not-a-cache" })
                {
                    manager.Mode = mode;
                    for (int i = 0; i < 10; i++) { manager.CreateClientAssertion("{}", fixture.Certificate, false, true); }
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 500; i++) { manager.CreateClientAssertion("{}", fixture.Certificate, false, true); }
                    clock.Stop();
                    long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    measurements.Add(new { mode, iterations = 500, microsecondsPerSign = clock.Elapsed.TotalMilliseconds * 1000 / 500,
                        bytesPerSign = bytes / 500, tokenNetworkMilliseconds = 0 });
                }

                // Assert: every unrecognized binding retries the actual native operation; no cross-call preference.
                Assert.AreEqual(510, manager.NativeFailures);
                TestContext.WriteLine(System.Text.Json.JsonSerializer.Serialize(measurements));
            }
        }

        private sealed class MeasuredCryptographyManager : CommonCryptographyManager
        {
            internal string Mode { get; set; }
            private int _nativeFailures;
            internal int NativeFailures => _nativeFailures;
            internal override byte[] SignClientAssertionInput(string input, X509Certificate2 certificate, ClientAssertionSigningProfile profile)
            {
                if (Mode == "native") { return base.SignClientAssertionInput(input, certificate, profile); }
                using (MLDsa native = certificate.GetMLDsaPrivateKey())
                {
                    byte[] data = Encoding.UTF8.GetBytes(input);
                    if (Mode == "direct-adapter-not-a-cache") { return SymCryptMlDsa.Sign(native, certificate.GetPublicKey(), data); }
                    using (var key = new CapabilityTestKey(native, new PlatformNotSupportedException("Test-only probe.")))
                    {
                        try { return MlDsaCertificateSigner.Sign(key, certificate.GetPublicKey(), data); }
                        finally { System.Threading.Interlocked.Add(ref _nativeFailures, key.SignAttempts); }
                    }
                }
            }
        }

        [TestMethod]
        [TestCategory("MlDsaProvider")]
        [TestCategory("SymCrypt")]
        public void UnrecognizedBindingsReprobeConcurrentlyAndAcrossManagers()
        {
            // Arrange: wrappers simulate an opaque provider; they are not production binding identifiers.
            RequireSymCryptSupport();
            using (var fixture = new MlDsaCertificateFixture("2.16.840.1.101.3.4.3.17", "ML-DSA-44", exportable: true))
            {
                var first = new MeasuredCryptographyManager { Mode = "injected-capability-failure" };
                var second = new MeasuredCryptographyManager { Mode = "injected-capability-failure" };

                // Act / Assert: no cache factory side effect or cross-application decision is shared.
                Parallel.For(0, 8, i =>
                {
                    string assertion = first.CreateClientAssertion("{}", fixture.Certificate, false, true);
                    string[] parts = assertion.Split('.');
                    using (MLDsa verifier = fixture.Certificate.GetMLDsaPublicKey())
                    {
                        Assert.IsTrue(verifier.VerifyData(Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]),
                            Base64UrlHelpers.DecodeBytes(parts[2])));
                    }
                });
                Assert.AreEqual(8, first.NativeFailures);
                Assert.AreEqual(0, second.NativeFailures);
                second.CreateClientAssertion("{}", fixture.Certificate, false, true);
                Assert.AreEqual(1, second.NativeFailures);
                first.Mode = "native";
                first.CreateClientAssertion("{}", fixture.Certificate, false, true);
                Assert.AreEqual(8, first.NativeFailures);
                first.Mode = "injected-capability-failure";
                first.CreateClientAssertion("{}", fixture.Certificate, false, true);
                Assert.AreEqual(9, first.NativeFailures);
            }
        }
#endif

        private sealed class DiagnosticTestCryptographyManager : CommonCryptographyManager
        {
            private readonly string _code;
            internal ILoggerAdapter SigningLogger { get; set; }
            internal int NativeAttempts { get; private set; }
            internal int FallbackAttempts { get; private set; }
            internal DiagnosticTestCryptographyManager(string code) { _code = code; }
            internal override byte[] SignClientAssertionInput(string input, X509Certificate2 certificate, ClientAssertionSigningProfile profile)
            {
                using (var key = new PolicyTestKey(new SensitiveCapabilityException()))
                {
                    try
                    {
                        return MlDsaCertificateSigner.SignWithFallback(key, certificate.GetPublicKey(), Encoding.UTF8.GetBytes(input),
                            SigningLogger, (_, __, ___) =>
                            {
                                FallbackAttempts++;
                                throw new MsalClientException(_code, "SENSITIVE_ADAPTER_SENTINEL",
                                    new CryptographicException(unchecked((int)0x80090010)));
                            });
                    }
                    finally { NativeAttempts += key.SignAttempts; }
                }
            }
        }

        private sealed class SensitiveCapabilityException : CryptographicException
        {
            internal SensitiveCapabilityException() : base("SENSITIVE_NATIVE_SENTINEL")
            {
                HResult = unchecked((int)0x80090029);
            }
        }

        [TestMethod]
        [DataRow("unsupported", true)]
        [DataRow("platform", true)]
        [DataRow("capability", true)]
        [DataRow("permission", false)]
        [DataRow("input", false)]
        [DataRow("cancelled", false)]
        [DataRow("disposed", false)]
        public void OnlyNativeSigningCapabilityFailuresReachTheAdapter(string failure, bool eligible)
        {
            // Arrange
            Exception nativeFailure = failure switch
            {
                "unsupported" => new NotSupportedException(),
                "platform" => new PlatformNotSupportedException(),
                "capability" => new CryptographicException(unchecked((int)0x80090029)),
                "permission" => new CryptographicException(unchecked((int)0x80090010)),
                "input" => new ArgumentException(),
                "cancelled" => new OperationCanceledException(),
                _ => new ObjectDisposedException("key")
            };
            using (var key = new PolicyTestKey(nativeFailure))
            {
                int fallbackCalls = 0;
                Func<byte[]> sign = () => MlDsaCertificateSigner.SignWithFallback(key, new byte[0], new byte[] { 1 }, null,
                    (_, __, ___) => { fallbackCalls++; return new byte[] { 2 }; });

                // Act / Assert
                if (eligible)
                { CollectionAssert.AreEqual(new byte[] { 2 }, sign()); }
                else
                { Assert.AreSame(nativeFailure, Assert.Throws<Exception>(() => sign())); }
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(0, key.PrivateExports);
                Assert.AreEqual(eligible ? 1 : 0, fallbackCalls);
            }
        }

        private sealed class CallbackTestCryptographyManager : CommonCryptographyManager
        {
            private readonly int? _failure;
            private readonly bool _denyExport;
            internal int PrivateExports { get; private set; }
            internal CallbackTestCryptographyManager(int? failure, bool denyExport = false)
            { _failure = failure; _denyExport = denyExport; }
            internal override byte[] SignClientAssertionInput(string input, X509Certificate2 certificate,
                ClientAssertionSigningProfile profile)
            {
                if (_failure.HasValue && profile.Algorithm.StartsWith("ML-DSA-", StringComparison.Ordinal))
                {
                    using (MLDsa native = certificate.GetMLDsaPrivateKey())
                    using (var injected = new CapabilityTestKey(native, new CryptographicException(_failure.Value),
                        _denyExport ? new CryptographicException("Injected provider export denial.") : null))
                    {
                        try
                        { return MlDsaCertificateSigner.Sign(injected, certificate.GetPublicKey(), Encoding.UTF8.GetBytes(input)); }
                        finally { PrivateExports += injected.PrivateExports; }
                    }
                }
                return base.SignClientAssertionInput(input, certificate, profile);
            }
        }

        private static MLDsaAlgorithm GetAlgorithm(string algorithm) => algorithm switch
        {
            "ML-DSA-44" => MLDsaAlgorithm.MLDsa44,
            "ML-DSA-65" => MLDsaAlgorithm.MLDsa65,
            "ML-DSA-87" => MLDsaAlgorithm.MLDsa87,
            _ => throw new ArgumentException("Unknown test algorithm.", nameof(algorithm))
        };

        private static void RequireSymCryptSupport()
        {
            RequireMlDsaSupport();
            bool windows = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);
            string architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            string fileName = windows ? "symcrypt.dll" : "libsymcrypt.so";
            string path = Path.Combine(AppContext.BaseDirectory, "runtimes", (windows ? "win-" : "linux-") + architecture, "native", fileName);
            if (!File.Exists(path) && !File.Exists(Path.Combine(AppContext.BaseDirectory, fileName)))
            {
                if (Environment.GetEnvironmentVariable("MSAL_REQUIRE_SYMCRYPT") == "1")
                {
                    Assert.Fail("Required SymCrypt assets are missing. Use the checksum-pinned acquisition script.");
                }
                Assert.Inconclusive("Opt-in SymCrypt validation assets are not present.");
            }
        }

        private static void WriteSignatureEvidence(X509Certificate2 certificate, byte[] data, byte[] signature, string name)
        {
            string directory = Environment.GetEnvironmentVariable("MSAL_MLDSA_SIGNATURE_EVIDENCE_DIRECTORY");
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                string prefix = Path.Combine(directory, name);
                File.WriteAllBytes(prefix + ".cer", certificate.RawData);
                File.WriteAllBytes(prefix + ".input", data);
                File.WriteAllBytes(prefix + ".signature", signature);
            }
        }

        private sealed class PolicyTestKey : MLDsa
        {
            private readonly Exception _signingFailure;
            private readonly Exception _exportFailure;
            internal int SignAttempts { get; private set; }
            internal int PrivateExports { get; private set; }
            internal bool RejectPublicExport { get; set; }

            internal PolicyTestKey(Exception signingFailure = null, Exception exportFailure = null) : base(MLDsaAlgorithm.MLDsa44)
            {
                _signingFailure = signingFailure;
                _exportFailure = exportFailure;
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
                throw _exportFailure ?? new InvalidOperationException("Policy tests must not export a key.");
            }
            protected override void ExportMLDsaPrivateSeedCore(Span<byte> destination) => throw new NotSupportedException();
            protected override bool TryExportPkcs8PrivateKeyCore(Span<byte> destination, out int bytesWritten) => throw new NotSupportedException();
            protected override bool VerifyDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
            protected override void SignPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, Span<byte> destination) => throw new NotSupportedException();
            protected override bool VerifyPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
            protected override void SignMuCore(ReadOnlySpan<byte> externalMu, Span<byte> destination) => throw new NotSupportedException();
            protected override bool VerifyMuCore(ReadOnlySpan<byte> externalMu, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
        }

        private sealed class CapabilityTestKey : MLDsa
        {
            private readonly MLDsa _key;
            private readonly Exception _signingFailure;
            private readonly Exception _exportFailure;
            internal int SignAttempts { get; private set; }
            internal int PrivateExports { get; private set; }

            internal CapabilityTestKey(MLDsa key, Exception signingFailure, Exception exportFailure = null) : base(key.Algorithm)
            {
                _key = key;
                _signingFailure = signingFailure;
                _exportFailure = exportFailure;
            }

            protected override void SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination)
            {
                SignAttempts++;
                throw _signingFailure;
            }

            protected override void ExportMLDsaPublicKeyCore(Span<byte> destination) => _key.ExportMLDsaPublicKey(destination);
            protected override void ExportMLDsaPrivateKeyCore(Span<byte> destination)
            {
                PrivateExports++;
                if (_exportFailure is not null)
                { throw _exportFailure; }
                _key.ExportMLDsaPrivateKey(destination);
            }
            protected override void ExportMLDsaPrivateSeedCore(Span<byte> destination) => throw new InvalidOperationException("Seed export must not be requested.");
            protected override bool TryExportPkcs8PrivateKeyCore(Span<byte> destination, out int bytesWritten) => throw new NotSupportedException();
            protected override bool VerifyDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
            protected override void SignPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, Span<byte> destination) => throw new InvalidOperationException("Prehash must not be requested.");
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

            public MlDsaCertificateFixture(string oid, string algorithm, bool exportable = false)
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
            return new X509Certificate2(ResourceHelper.GetTestResourceRelativePath(Path.Combine("MlDsa", fileName)));
        }

        private static X509Certificate2 CreatePublicCertificate(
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
                return new X509Certificate2(certificate.Encode());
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
