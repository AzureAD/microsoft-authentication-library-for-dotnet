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
                Action<string, int> previousObserver = MlDsaSigningDiagnostics.Observer;
                MlDsaSigningDiagnostics.Observer = (stage, error) => events.Add(stage);
                try
                {
                    // Act
                    byte[] signature = MlDsaCertificateSigner.Sign(key, fixture.Certificate.GetPublicKey(), data);

                    // Assert
                    CollectionAssert.AreEqual(new[] { "NativeSigning", "NativeCapabilityFailure", "SymCryptExportPolicy",
                        "SymCryptLoading", "SymCryptImport", "SymCryptSigning", "SymCrypt" }, events);
                    Assert.AreEqual(1, key.SignAttempts);
                    Assert.AreEqual(1, key.PrivateExports);
                    Assert.IsTrue(associatedKey.VerifyData(data, signature));
                    WriteSignatureEvidence(fixture.Certificate, data, signature, algorithm + (ncryptError ? "-ncrypt" : "-pnse"));
                }
                finally
                {
                    MlDsaSigningDiagnostics.Observer = previousObserver;
                }
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void SigningObserverCannotChangeNativeSelection(bool observerThrows)
        {
            // Arrange
            var events = new List<string>();
            Action<string, int> previousObserver = MlDsaSigningDiagnostics.Observer;
            MlDsaSigningDiagnostics.Observer = (stage, error) =>
            {
                events.Add(stage);
                if (observerThrows)
                {
                    throw new PlatformNotSupportedException("A diagnostic must not trigger fallback.");
                }
            };
            try
            {
                using (var key = new PolicyTestKey())
                {
                    byte[] data = Encoding.ASCII.GetBytes("header.payload");

                    // Act
                    byte[] signature = MlDsaCertificateSigner.Sign(key, key.ExportMLDsaPublicKey(), data);

                    // Assert
                    CollectionAssert.AreEqual(new[] { "NativeSigning", "Native" }, events);
                    Assert.HasCount(MLDsaAlgorithm.MLDsa44.SignatureSizeInBytes, signature);
                    Assert.AreEqual(0, key.PrivateExports);
                    Assert.AreEqual(1, key.SignAttempts);
                }
            }
            finally
            {
                MlDsaSigningDiagnostics.Observer = previousObserver;
            }
        }

        [TestMethod]
        [DataRow(unchecked((int)0x80090010))] // NTE_PERM
        [DataRow(unchecked((int)0x80090016))] // NTE_BAD_KEYSET
        [DataRow(unchecked((int)0x80090005))] // NTE_BAD_DATA
        public void OtherProviderErrorsNeverExportOrRetry(int error)
        {
            // Arrange
            using (var key = new PolicyTestKey(new CryptographicException(error)))
            {
                // Act
                CryptographicException exception = Assert.ThrowsExactly<CryptographicException>(() =>
                    MlDsaCertificateSigner.Sign(key, key.ExportMLDsaPublicKey(), new byte[] { 1 }));

                // Assert
                Assert.AreEqual(error, exception.HResult);
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(0, key.PrivateExports);
            }
        }

        [TestMethod]
        [TestCategory("SymCrypt")]
        [TestCategory("MlDsaProvider")]
        public void FallbackExportFailurePreservesBothCauses()
        {
            // Arrange
            RequireSymCryptSupport();
            var nativeFailure = new PlatformNotSupportedException("Injected capability failure.");
            var exportFailure = new CryptographicException(unchecked((int)0x80090010));
            using (var key = new PolicyTestKey(nativeFailure, exportFailure))
            {
                // Act
                CryptographicException error = Assert.ThrowsExactly<CryptographicException>(() =>
                    MlDsaCertificateSigner.Sign(key, key.ExportMLDsaPublicKey(), new byte[] { 1 }));

                // Assert
                var causes = (AggregateException)error.InnerException;
                Assert.AreSame(nativeFailure, causes.InnerExceptions[0]);
                Assert.AreSame(exportFailure, causes.InnerExceptions[1]);
                Assert.AreEqual(1, key.SignAttempts);
                Assert.AreEqual(1, key.PrivateExports);
                Assert.DoesNotContain("PRIVATE KEY", error.ToString());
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
                Assert.ThrowsExactly<CryptographicException>(() => SymCryptMlDsa.Sign(key, publicKey, data));
                Assert.ThrowsExactly<CryptographicException>(() => MlDsaCertificateSigner.Sign(key, publicKey, data));
                key.Dispose();
                Assert.Throws<ObjectDisposedException>(() => SymCryptMlDsa.Sign(key, publicKey, data));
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
                Assert.ThrowsExactly<CryptographicException>(() => SymCryptMlDsa.Sign(
                    fixture.Key, fixture.Certificate.GetPublicKey(), data));
                using (CngKey key = cng.GetKey())
                {
                    Assert.AreEqual(CngExportPolicies.None, key.ExportPolicy);
                }
                Assert.IsTrue(fixture.Key.VerifyData(data, MlDsaCertificateSigner.Sign(fixture.Key, fixture.Certificate.GetPublicKey(), data)));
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

            internal PolicyTestKey(Exception signingFailure = null, Exception exportFailure = null) : base(MLDsaAlgorithm.MLDsa44)
            {
                _signingFailure = signingFailure;
                _exportFailure = exportFailure;
            }

            protected override void SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination)
            {
                SignAttempts++;
                if (_signingFailure is not null) { throw _signingFailure; }
                destination.Clear();
            }
            protected override void ExportMLDsaPublicKeyCore(Span<byte> destination) => destination.Clear();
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
            internal int SignAttempts { get; private set; }
            internal int PrivateExports { get; private set; }

            internal CapabilityTestKey(MLDsa key, Exception signingFailure) : base(key.Algorithm)
            {
                _key = key;
                _signingFailure = signingFailure;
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
