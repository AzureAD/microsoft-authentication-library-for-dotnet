// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.KeySigning;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace Microsoft.Identity.Test.KeySigning
{
    [TestClass]
    public class SigningProviderTests
    {
        public TestContext TestContext { get; set; }

        [TestMethod]
        [DataRow(2048, "PS256", false)]
        [DataRow(3072, "PS256", true)]
        [DataRow(4096, "RS256", true)]
        [DataRow(2048, "RS256", false)]
        public async Task Rsa_PublicOnlyCertificate_ProducesRealMsalAssertion(int bits, string algorithm, bool sendX5C)
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa(bits))
            using (var issued = TestCredentials.CreateCertificate(key))
            using (var certificate = TestCredentials.PublicOnly(issued))
            using (var transport = new ControlledTransport())
            {
                Assert.IsFalse(certificate.HasPrivateKey);
                var provider = KeySigningProviders.ForRsa(certificate, key, algorithm, "version-1");
                var app = transport.Builder().WithCertificate(certificate, signingProvider: provider,
                    certificateOptions: new CertificateOptions { SendX5C = sendX5C }).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                string assertion = transport.Assertions.Single();
                TestCredentials.VerifyHeader(assertion, certificate, algorithm, sendX5C);
                RSASignaturePadding padding = algorithm == "PS256" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
                using (RSA publicKey = certificate.GetRSAPublicKey())
                {
                    Assert.IsTrue(publicKey.VerifyData(TestCredentials.Input(assertion), TestCredentials.Signature(assertion),
                        HashAlgorithmName.SHA256, padding));
                }
                Assert.AreEqual("urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    ControlledTransport.ParseForm(transport.Bodies.Single())["client_assertion_type"]);
                TestContext.WriteLine("SIZE {0} key={1} x5c={2}: assertion={3} bytes; HTTP form={4} bytes",
                    algorithm, bits, sendX5C, Encoding.ASCII.GetByteCount(assertion), Encoding.UTF8.GetByteCount(transport.Bodies.Single()));
            }
        }

        [TestMethod]
        [DataRow("ES256")]
        [DataRow("ES384")]
        [DataRow("ES512")]
        public async Task Ecdsa_ReturnsJoseSignature_WithoutCoreAlgorithmDispatch(string algorithm)
        {
            // Arrange
            ECCurve curve = algorithm == "ES256" ? ECCurve.NamedCurves.nistP256 :
                algorithm == "ES384" ? ECCurve.NamedCurves.nistP384 : ECCurve.NamedCurves.nistP521;
            HashAlgorithmName hash = algorithm == "ES256" ? HashAlgorithmName.SHA256 :
                algorithm == "ES384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA512;
            using (ECDsa key = ECDsa.Create(curve))
            using (var certificate = TestCredentials.CreateCertificate(key))
            using (var transport = new ControlledTransport())
            {
                var app = transport.Builder().WithCertificate(certificate,
                    signingProvider: KeySigningProviders.ForEcdsa(certificate, key, algorithm, "ec-version")).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                string assertion = transport.Assertions.Single();
                TestCredentials.VerifyHeader(assertion, certificate, algorithm, false);
                Assert.IsTrue(key.VerifyData(TestCredentials.Input(assertion), TestCredentials.Signature(assertion), hash));
                Assert.HasCount(algorithm == "ES256" ? 64 : algorithm == "ES384" ? 96 : 132, TestCredentials.Signature(assertion));
            }
        }

        [TestMethod]
        [DataRow("ML-DSA-44", false)]
        [DataRow("ML-DSA-44", true)]
        [DataRow("ML-DSA-65", false)]
        [DataRow("ML-DSA-65", true)]
        [DataRow("ML-DSA-87", false)]
        [DataRow("ML-DSA-87", true)]
        public async Task MlDsa_CompleteJws_VerifiesWithIndependentOpenSsl(string algorithm, bool sendX5C)
        {
            // Arrange
            using (var certificate = TestCredentials.CreateMlDsaCertificate(algorithm))
            using (var transport = new ControlledTransport())
            {
                var app = transport.Builder().WithCertificate(certificate,
                    signingProvider: DotNetMlDsaSigningProviders.ForCertificate(certificate, algorithm, "pqc-version"),
                    certificateOptions: new CertificateOptions { SendX5C = sendX5C }).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                string assertion = transport.Assertions.Single();
                TestCredentials.VerifyHeader(assertion, certificate, algorithm, sendX5C);
                Assert.IsTrue(TestCredentials.VerifyMlDsa(certificate, TestCredentials.Input(assertion), TestCredentials.Signature(assertion)));
                TestCredentials.VerifyWithOpenSsl(certificate, assertion);
                TestContext.WriteLine("SIZE {0} x5c={1}: certificate={2}; signature={3}; assertion={4}; HTTP form={5} bytes",
                    algorithm, sendX5C, certificate.RawData.Length, TestCredentials.Signature(assertion).Length,
                    Encoding.ASCII.GetByteCount(assertion), Encoding.UTF8.GetByteCount(transport.Bodies.Single()));
            }
        }

        [TestMethod]
        public async Task LegacyWireShape_AndPrivateKeyValidation_AreUnchanged()
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa())
            using (var certificate = TestCredentials.CreateCertificate(key))
            using (var publicOnly = TestCredentials.PublicOnly(certificate))
            using (var transport = new ControlledTransport())
            {
                Assert.ThrowsExactly<MsalClientException>(() => transport.Builder().WithCertificate(publicOnly));
                var app = transport.Builder().WithCertificate(certificate, true).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                using (JsonDocument header = JsonDocument.Parse(TestCredentials.Decode(transport.Assertions.Single().Split('.')[0])))
                {
                    Assert.AreEqual("PS256", header.RootElement.GetProperty("alg").GetString());
                    Assert.AreEqual(JsonValueKind.String, header.RootElement.GetProperty("x5c").ValueKind);
                }
            }
        }

        [TestMethod]
        [DataRow("none")]
        [DataRow("NONE")]
        [DataRow("HS256")]
        [DataRow("HS512")]
        [DataRow("")]
        [DataRow("ML-DSA-65\n")]
        public void UnsafeAlgorithmIdentifiers_AreRejected(string algorithm)
        {
            // Arrange, act, assert: fault-injection signing operation must never be reached.
            Assert.ThrowsExactly<ArgumentException>(() => new ClientAssertionSigningCredential(algorithm, new byte[] { 1 },
                "version", (_, __) => throw new AssertFailedException("Signing must not occur.")));
        }

        [TestMethod]
        public void KeyMismatch_AndWrongAlgorithmProfile_FailBeforeRegistration()
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa())
            using (RSA wrongKey = TestCredentials.CreateRsa())
            using (var certificate = TestCredentials.CreateCertificate(key))
            {
                // Act, assert
                Assert.ThrowsExactly<CryptographicException>(() => KeySigningProviders.ForRsa(certificate, wrongKey, "PS256", "v"));
                Assert.ThrowsExactly<ArgumentException>(() => KeySigningProviders.ForRsa(certificate, key, "ps256", "v"));
                Assert.ThrowsExactly<ArgumentException>(() => KeySigningProviders.ForRsa(certificate, key, "ML-DSA-65", "v"));
            }
        }

        [TestMethod]
        public async Task NonExportableRsaKey_WorksWithPublicOnlyCertificate()
        {
#if NET10_0_OR_GREATER
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("This key-custody test requires Windows CNG.");
                return;
            }
#endif
            // Arrange
            var parameters = new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Signing
            };
            parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
            using (CngKey handle = CngKey.Create(CngAlgorithm.Rsa, null, parameters))
            using (RSA key = new RSACng(handle))
            using (var certificate = new CertificateRequest("CN=Local nonexportable test only", key,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Create(
                    new X500DistinguishedName("CN=Local nonexportable test only"),
                    X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1),
                    DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), new byte[] { 1 }))
            using (var transport = new ControlledTransport())
            {
                Assert.IsFalse(certificate.HasPrivateKey);
                Assert.ThrowsExactly<CryptographicException>(() => key.ExportParameters(true));
                var app = transport.Builder().WithCertificate(certificate,
                    signingProvider: KeySigningProviders.ForRsa(certificate, key, "PS256", "nonexportable-v1")).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.IsTrue(key.VerifyData(TestCredentials.Input(transport.Assertions.Single()),
                    TestCredentials.Signature(transport.Assertions.Single()), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                Assert.ThrowsExactly<CryptographicException>(() => key.ExportParameters(true));
            }
        }

        [TestMethod]
        public async Task MlDsa_PublicOnlyCertificateWithoutKey_AndWrongParameters_FailClearly()
        {
            // Arrange
            using (var certificate = TestCredentials.CreateMlDsaCertificate("ML-DSA-65"))
            using (var publicOnly = TestCredentials.PublicOnly(certificate))
            using (var transport = new ControlledTransport())
            {
                Assert.ThrowsExactly<CryptographicException>(() =>
                    DotNetMlDsaSigningProviders.ForCertificate(certificate, "ML-DSA-44", "v"));
                var app = transport.Builder().WithCertificate(publicOnly,
                    signingProvider: DotNetMlDsaSigningProviders.ForCertificate(publicOnly, "ML-DSA-65", "v")).Build();

                // Act
                await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public async Task OrdinaryBearerCache_DoesNotResolveOrPartitionByRotatedSigner()
        {
            // Arrange
            using (RSA key1 = TestCredentials.CreateRsa())
            using (RSA key2 = TestCredentials.CreateRsa())
            using (var cert1 = TestCredentials.CreateCertificate(key1))
            using (var cert2 = TestCredentials.CreateCertificate(key2))
            using (var transport = new ControlledTransport())
            {
                var current = KeySigningProviders.ForRsa(cert1, key1, "PS256", "v1");
                int resolutions = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: options =>
                {
                    Interlocked.Increment(ref resolutions);
                    return current(options);
                }).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);
                current = KeySigningProviders.ForRsa(cert2, key2, "PS256", "v2");
                AuthenticationResult cached = await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(1, resolutions);
                Assert.HasCount(1, transport.Assertions);
                await app.AcquireTokenForClient(ControlledTransport.Scopes).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(2, resolutions);
                TestCredentials.VerifyHeader(transport.Assertions.Last(), cert2, "PS256", false);
                Assert.IsTrue(key2.VerifyData(TestCredentials.Input(transport.Assertions.Last()),
                    TestCredentials.Signature(transport.Assertions.Last()), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            }
        }

        [TestMethod]
        public async Task ServiceRetry_ResolvesNewBoundVersion_AndPreservesCompletionCallbacks()
        {
            // Arrange
            using (RSA key1 = TestCredentials.CreateRsa())
            using (RSA key2 = TestCredentials.CreateRsa())
            using (var cert1 = TestCredentials.CreateCertificate(key1))
            using (var cert2 = TestCredentials.CreateCertificate(key2))
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var first = TestCredentials.TrackedRsaProvider(cert1, key1, "v1", () => Interlocked.Increment(ref releases));
                var second = TestCredentials.TrackedRsaProvider(cert2, key2, "v2", () => Interlocked.Increment(ref releases));
                int resolutions = 0;
                int failures = 0;
                int completions = 0;
                transport.Response = index => index == 1
                    ? ControlledTransport.Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_client\",\"error_description\":\"synthetic rotation trigger\"}")
                    : ControlledTransport.Json(HttpStatusCode.OK, "{\"access_token\":\"synthetic-retry-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: options =>
                {
                    Assert.AreEqual(ControlledTransport.Endpoint, options.TokenEndpoint);
                    return Interlocked.Increment(ref resolutions) == 1 ? first(options) : second(options);
                }).OnMsalServiceFailure((_, __) => Task.FromResult(Interlocked.Increment(ref failures) == 1))
                .OnCompletion((_, __) => { Interlocked.Increment(ref completions); return Task.CompletedTask; }).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(2, resolutions);
                Assert.AreEqual(1, failures);
                Assert.AreEqual(1, completions);
                Assert.AreEqual(2, releases);
                string[] assertions = transport.Assertions.ToArray();
                TestCredentials.VerifyHeader(assertions[0], cert1, "PS256", false);
                TestCredentials.VerifyHeader(assertions[1], cert2, "PS256", false);
                Assert.IsTrue(key1.VerifyData(TestCredentials.Input(assertions[0]), TestCredentials.Signature(assertions[0]), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                Assert.IsTrue(key2.VerifyData(TestCredentials.Input(assertions[1]), TestCredentials.Signature(assertions[1]), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            }
        }

        [TestMethod]
        public async Task ConcurrentRotation_ProducesConsistentKeyAndCertificatePerAttempt()
        {
            // Arrange
            using (RSA key1 = TestCredentials.CreateRsa())
            using (RSA key2 = TestCredentials.CreateRsa())
            using (var cert1 = TestCredentials.CreateCertificate(key1))
            using (var cert2 = TestCredentials.CreateCertificate(key2))
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var first = TestCredentials.TrackedRsaProvider(cert1, key1, "v1", () => Interlocked.Increment(ref releases));
                var second = TestCredentials.TrackedRsaProvider(cert2, key2, "v2", () => Interlocked.Increment(ref releases));
                int resolutions = 0;
                var app = transport.Builder().WithCacheSynchronization(false).WithCertificate(certificateOptions: null, signingProvider: async options =>
                {
                    var selected = Interlocked.Increment(ref resolutions) % 2 == 0 ? first : second;
                    await Task.Yield();
                    return await selected(options).ConfigureAwait(false);
                }).Build();

                // Act
                await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => app.AcquireTokenForClient(ControlledTransport.Scopes)
                    .WithForceRefresh(true).ExecuteAsync())).ConfigureAwait(false);

                // Assert
                Assert.HasCount(12, transport.Assertions);
                Assert.AreEqual(12, releases);
                foreach (string assertion in transport.Assertions)
                {
                    byte[] input = TestCredentials.Input(assertion);
                    byte[] signature = TestCredentials.Signature(assertion);
                    bool firstKey = key1.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
                    TestCredentials.VerifyHeader(assertion, firstKey ? cert1 : cert2, "PS256", false);
                    Assert.IsTrue(firstKey || key2.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                }
            }
        }

        [TestMethod]
        [DataRow(-1)]
        [DataRow(0)]
        [DataRow(65537)]
        public async Task InvalidSignatureOutput_IsRejected_AndLeaseReleased(int length)
        {
            // Arrange
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => Task.FromResult(
                    new ClientAssertionSigningCredential("PS256", new byte[] { 1 }, "v",
                        (__, ___) => Task.FromResult(length < 0 ? null : new byte[length]), () => releases++))).Build();

                // Act
                await Assert.ThrowsExactlyAsync<MsalClientException>(() => app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(1, releases);
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public async Task ProviderInputMutation_IsRejected_AndLeaseReleased()
        {
            // Arrange
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => Task.FromResult(
                    new ClientAssertionSigningCredential("PS256", new byte[] { 1 }, "v",
                        (input, __) => { input[0] ^= 1; return Task.FromResult(new byte[] { 1 }); }, () => releases++))).Build();

                // Act
                await Assert.ThrowsExactlyAsync<MsalClientException>(() => app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(1, releases);
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public async Task NullSnapshot_AndProviderAuthorizationFailure_AreClientFailuresWithoutServiceRetry()
        {
            // Arrange
            using (var transport = new ControlledTransport())
            {
                int retries = 0;
                var builder = transport.Builder().OnMsalServiceFailure((_, __) => { retries++; return Task.FromResult(true); });
                var missing = builder.WithCertificate(certificateOptions: null, signingProvider: _ => Task.FromResult<ClientAssertionSigningCredential>(null)).Build();

                // Act
                await Assert.ThrowsExactlyAsync<MsalClientException>(() => missing.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync()).ConfigureAwait(false);
                var unauthorized = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => throw new MsalServiceException(
                    "provider_authorization", "sensitive-handle-must-not-escape")).OnMsalServiceFailure((_, __) =>
                    { retries++; return Task.FromResult(true); }).Build();
                MsalClientException error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    unauthorized.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(0, retries);
                Assert.DoesNotContain("sensitive-handle", error.ToString());
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public async Task Cancellation_DoesNotReleaseAnInFlightUninterruptibleSigner()
        {
            // Arrange
            using (var cancellation = new CancellationTokenSource())
            using (var transport = new ControlledTransport())
            {
                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var finish = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => Task.FromResult(
                    new ClientAssertionSigningCredential("PS256", new byte[] { 1 }, "v",
                        (__, ___) => { started.SetResult(true); return finish.Task; }, () => Interlocked.Increment(ref releases)))).Build();

                // Act
                Task<AuthenticationResult> acquisition = app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync(cancellation.Token);
                await started.Task.ConfigureAwait(false);
                cancellation.Cancel();

                // Assert
                Assert.AreEqual(0, releases);
                finish.SetResult(new byte[] { 1 });
                await Assert.ThrowsAsync<OperationCanceledException>(() => acquisition).ConfigureAwait(false);
                Assert.AreEqual(1, releases);
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public async Task CancellationAfterResolution_ReleasesLeaseWithoutSigning()
        {
            // Arrange
            using (var cancellation = new CancellationTokenSource())
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ =>
                {
                    var lease = new ClientAssertionSigningCredential("PS256", new byte[] { 1 }, "v",
                        (__, ___) => throw new AssertFailedException("Signing must not occur."), () => releases++);
                    cancellation.Cancel();
                    return Task.FromResult(lease);
                }).Build();

                // Act
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync(cancellation.Token)).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(1, releases);
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        [DataRow("{\"aud\":\"different\"}")]
        [DataRow("{\"sub\":\"different\"}")]
        [DataRow("{\"custom\":1,\"custom\":2}")]
        [DataRow("[]")]
        public async Task DuplicateOrReservedExtraClaims_AreRejected(string claims)
        {
            // Arrange
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => Task.FromResult(
                    new ClientAssertionSigningCredential("PS256", new byte[] { 1 }, "v",
                        (__, ___) => throw new AssertFailedException("Signing must not occur."), () => releases++))).Build();

                // Act
                await Assert.ThrowsExactlyAsync<MsalClientException>(() => app.AcquireTokenForClient(ControlledTransport.Scopes)
                    .WithExtraClientAssertionClaims(claims).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(1, releases);
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public async Task CompleteAssertionBound_IncludesSignature_NotOnlyHeaderAndPayload()
        {
            // Arrange
            using (var transport = new ControlledTransport())
            {
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => Task.FromResult(
                    new ClientAssertionSigningCredential("PS256", new byte[] { 1 }, "v",
                        (__, ___) => Task.FromResult(new byte[65536]), () => releases++))).Build();

                // Act
                await Assert.ThrowsExactlyAsync<MsalClientException>(() => app.AcquireTokenForClient(ControlledTransport.Scopes)
                    .WithExtraClientAssertionClaims("{\"extra\":\"" + new string('x', 160000) + "\"}").ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(1, releases);
                Assert.IsEmpty(transport.Assertions);
            }
        }

        [TestMethod]
        public void UnsupportedAssociationAndMtlsOptions_FailAtomically()
        {
            // Arrange
            using (var transport = new ControlledTransport())
            {
                Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> provider = _ => throw new AssertFailedException();

                // Act, assert
                Assert.ThrowsExactly<ArgumentException>(() => transport.Builder().WithCertificate(
                    certificateOptions: new CertificateOptions { AssociateTokensWithCertificate = true }, signingProvider: provider));
                Assert.ThrowsExactly<ArgumentException>(() => transport.Builder().WithCertificate(
                    certificateOptions: new CertificateOptions { SendCertificateOverMtls = true }, signingProvider: provider));
            }
        }

        [TestMethod]
        public async Task CredentialRegistration_LastSetterWins_WithoutStaleCertificateAssociation()
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa())
            using (var certificate = TestCredentials.CreateCertificate(key))
            using (var transport = new ControlledTransport())
            {
                var app = transport.Builder().WithClientSecret("synthetic-secret")
                    .WithCertificate(certificate, new CertificateOptions { AssociateTokensWithCertificate = true })
                    .WithCertificate(certificate, signingProvider: KeySigningProviders.ForRsa(certificate, key, "PS256", "v")).Build();

                // Act
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);
                var external = transport.Builder().WithCertificate(certificateOptions: null, signingProvider: _ => throw new AssertFailedException())
                    .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult("synthetic-external-assertion")).Build();
                await external.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreNotEqual("synthetic-external-assertion", transport.Assertions.First());
                Assert.AreEqual("synthetic-external-assertion", transport.Assertions.Last());
                Assert.IsFalse(ControlledTransport.ParseForm(transport.Bodies.First()).ContainsKey("client_secret"));
            }
        }
    }
}
