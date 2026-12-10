// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
#pragma warning disable SYSLIB5006
    [TestClass]
    [TestCategory("MlDsaProvider")]
    public class ClientAssertionCompositeTests : TestBase
    {
        [TestInitialize]
        public void RequireCompositeSupport()
        {
            if (!CompositeMLDsa.IsSupported)
            {
                if (Environment.GetEnvironmentVariable("MSAL_REQUIRE_NATIVE_MLDSA") == "1")
                {
                    Assert.Fail("This lane requires a composite-capable BCL/native provider.");
                }
                Assert.Inconclusive("The runtime/provider does not support composite ML-DSA.");
            }
        }

        [TestMethod]
        [DataRow(44, false, false, false)]
        [DataRow(44, true, true, false)]
        [DataRow(65, false, true, false)]
        [DataRow(65, true, false, false)]
        [DataRow(65, false, false, true)]
        [DataRow(65, true, true, true)]
        [DataRow(87, false, false, true)]
        [DataRow(87, true, true, true)]
        public async Task BuiltInCompositeAssertionSupportsImportedKeysAndCacheAsync(int strength, bool sendX5C, bool import, bool p384)
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (CompositeMLDsa generated = CompositeMLDsa.GenerateKey(Algorithm(strength, p384)))
            using (CompositeMLDsa native = import ? Import(generated) : CompositeMLDsa.GenerateKey(Algorithm(strength, p384)))
            using (var key = new NonExportableKey(native))
            using (X509Certificate2 certificate = Certificate(key))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var completions = new List<ExecutionResult>();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithAuthority(TestConstants.AuthorityUtidTenant)
                    .WithExperimentalFeatures()
                    .WithCertificate(certificate, key, sendX5C)
                    .WithHttpManager(harness.HttpManager)
                    .OnCompletion((_, result) =>
                    {
                        completions.Add(result);
                        return Task.CompletedTask;
                    })
                    .Build();
                int posts = 0;
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
                    AdditionalRequestValidation = request =>
                    {
                        posts++;
                        var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
                        Assert.AreEqual(OAuth2AssertionType.JwtBearer, form[OAuth2Parameter.ClientAssertionType]);
                        string assertion = form[OAuth2Parameter.ClientAssertion];
                        var jwt = new JwtSecurityToken(assertion);
                        Assert.AreEqual("ML-DSA-" + strength + (p384 ? "-ES384" : "-ES256"), jwt.Header.Alg);
                        Assert.AreEqual(sendX5C, jwt.Header.ContainsKey("x5c"));
                        if (sendX5C)
                        {
                            Assert.AreEqual(Convert.ToBase64String(certificate.RawData), jwt.Header["x5c"]);
                        }
                        using (SHA256 sha = SHA256.Create())
                        {
                            Assert.AreEqual(Base64UrlHelpers.Encode(sha.ComputeHash(certificate.RawData)), jwt.Header["x5t#S256"]);
                        }
                        Assert.IsFalse(jwt.Header.ContainsKey("x5t"));
                        Assert.AreEqual(TestConstants.ClientId, jwt.Payload.Iss);
                        Assert.AreEqual(TestConstants.ClientId, jwt.Payload.Sub);
                        Assert.AreEqual("kept", jwt.Payload["custom"]);
                        Assert.IsTrue(jwt.Payload.ContainsKey("exp"));
                        Assert.IsTrue(jwt.Payload.ContainsKey("jti"));
                        byte[] input = Encoding.ASCII.GetBytes(assertion.Substring(0, assertion.LastIndexOf('.')));
                        byte[] signature = Base64UrlHelpers.DecodeBytes(assertion.Split('.')[2]);
                        Assert.IsTrue(native.VerifyData(input, signature));
                        signature[0] ^= 1;
                        Assert.IsFalse(native.VerifyData(input, signature));
                    }
                });

                // Act
                AuthenticationResult acquired = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraClientAssertionClaims("""{"custom":"kept"}""").ExecuteAsync().ConfigureAwait(false);
                AuthenticationResult cached = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraClientAssertionClaims("""{"custom":"kept"}""").ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(certificate.ComputeSha256Thumbprint(), acquired.CertificateThumbprint256);
                Assert.IsNull(cached.CertificateThumbprint256);
                Assert.IsNull(acquired.BindingCertificate);
                Assert.HasCount(1, completions, "A cache hit must not invoke the network completion callback.");
                Assert.AreSame(certificate, completions[0].ClientCertificate);
                Assert.AreSame(acquired, completions[0].Result);
                Assert.IsTrue(completions[0].Successful);
                Assert.AreEqual(1, posts);
                Assert.AreEqual(1, key.SigningCalls);
                Assert.IsFalse(key.Disposed);
                Assert.IsFalse(certificate.HasPrivateKey);
                Assert.IsTrue(key.VerifyData(new byte[] { 1 }, key.SignData(new byte[] { 1 })));
            }
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void MatchingChecksBothPublicKeyComponents(bool replaceMlDsa)
        {
            // Arrange
            using (CompositeMLDsa key = CompositeMLDsa.GenerateKey(Algorithm(44)))
            using (CompositeMLDsa other = CompositeMLDsa.GenerateKey(Algorithm(44)))
            {
                byte[] publicKey = key.ExportCompositeMLDsaPublicKey();
                byte[] replacement = other.ExportCompositeMLDsaPublicKey();
                int offset = replaceMlDsa ? 0 : 1312;
                int length = replaceMlDsa ? 1312 : publicKey.Length - 1312;
                Array.Copy(replacement, offset, publicKey, offset, length);
                using (X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate("1.3.6.1.5.5.7.6.40", publicKey))
                {
                    // Act
                    var error = Assert.ThrowsExactly<MsalClientException>(() =>
                        ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                            .WithExperimentalFeatures().WithCertificate(certificate, key, false));

                    // Assert
                    Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
                }
            }
        }

        [TestMethod]
        public void BuilderGuardsNullOptInAndAlgorithmMismatch()
        {
            // Arrange
            using (CompositeMLDsa key = CompositeMLDsa.GenerateKey(Algorithm(44)))
            using (CompositeMLDsa other = CompositeMLDsa.GenerateKey(Algorithm(65)))
            using (X509Certificate2 certificate = Certificate(key))
            {
                var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId);

                // Act / Assert
                Assert.AreEqual(MsalError.ExperimentalFeature, Assert.ThrowsExactly<MsalClientException>(
                    () => builder.WithCertificate(certificate, key, false)).ErrorCode);
                builder.WithExperimentalFeatures();
                Assert.ThrowsExactly<ArgumentNullException>(() => builder.WithCertificate(null, key, false));
                Assert.ThrowsExactly<ArgumentNullException>(() => builder.WithCertificate(certificate, null, false));
                Assert.AreEqual(MsalError.InvalidClientAssertion, Assert.ThrowsExactly<MsalClientException>(
                    () => builder.WithCertificate(certificate, other, false)).ErrorCode);
                builder.WithCertificate(certificate, key, false).WithExperimentalFeatures(false);
                Assert.AreEqual(MsalError.ExperimentalFeature, Assert.ThrowsExactly<MsalClientException>(
                    () => builder.Build()).ErrorCode);
            }
        }

        [TestMethod]
        public async Task CompositeCredentialRejectsMtlsBeforeNetworkAsync()
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (CompositeMLDsa key = CompositeMLDsa.GenerateKey(Algorithm(44)))
            using (X509Certificate2 certificate = Certificate(key))
            {
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithExperimentalFeatures().WithCertificate(certificate, key, false)
                    .WithHttpManager(harness.HttpManager).Build();

                // Act
                var error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession().ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(MsalError.MtlsCertificateNotProvided, error.ErrorCode);
            }
        }

        [TestMethod]
        public async Task NativeFailurePreventsPostAndPreservesInnerExceptionAsync()
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (CompositeMLDsa native = CompositeMLDsa.GenerateKey(Algorithm(44)))
            using (var key = new NonExportableKey(native) { Failure = new CryptographicException("Injected failure") })
            using (X509Certificate2 certificate = Certificate(key))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithExperimentalFeatures().WithCertificate(certificate, key, false)
                    .WithHttpManager(harness.HttpManager).Build();

                // Act
                var error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreSame(key.Failure, error.InnerException);
                Assert.AreEqual(1, key.SigningCalls);
                Assert.IsFalse(key.Disposed);
            }
        }

        [TestMethod]
        public async Task PublicOnlyCompositeKeyCannotSendTokenRequestAsync()
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (CompositeMLDsa key = CompositeMLDsa.GenerateKey(Algorithm(44)))
            using (CompositeMLDsa publicOnly = CompositeMLDsa.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo()))
            using (X509Certificate2 certificate = Certificate(key))
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithExperimentalFeatures().WithCertificate(certificate, publicOnly, false)
                    .WithHttpManager(harness.HttpManager).Build();

                // Act
                var error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(MsalError.CryptographicError, error.ErrorCode);
                Assert.IsInstanceOfType<CryptographicException>(error.InnerException);
            }
        }

        [TestMethod]
        public async Task ServiceFailureCallbacksReceiveCompositeCertificateAsync()
        {
            // Arrange
            using (var harness = CreateTestHarness())
            using (CompositeMLDsa key = CompositeMLDsa.GenerateKey(Algorithm(65, p384: true)))
            using (X509Certificate2 certificate = Certificate(key))
            {
                var failures = new List<ExecutionResult>();
                var completions = new List<ExecutionResult>();
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithAuthority(TestConstants.AuthorityUtidTenant).WithInstanceDiscovery(false)
                    .WithExperimentalFeatures().WithCertificate(certificate, key, false)
                    .WithHttpManager(harness.HttpManager)
                    .OnMsalServiceFailure((_, result) =>
                    {
                        failures.Add(result);
                        return Task.FromResult(false);
                    })
                    .OnCompletion((_, result) =>
                    {
                        completions.Add(result);
                        return Task.CompletedTask;
                    })
                    .Build();
                harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Post,
                    ResponseMessage = new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":"invalid_client","error_description":"Test rejection"}""")
                    }
                });

                // Act
                var error = await Assert.ThrowsExactlyAsync<MsalServiceException>(() =>
                    app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

                // Assert outside the callbacks: MSAL intentionally catches callback exceptions.
                Assert.AreEqual("invalid_client", error.ErrorCode);
                Assert.HasCount(1, failures);
                Assert.HasCount(1, completions);
                foreach (ExecutionResult callback in new[] { failures[0], completions[0] })
                {
                    Assert.AreSame(certificate, callback.ClientCertificate);
                    Assert.AreSame(error, callback.Exception);
                    Assert.IsFalse(callback.Successful);
                    Assert.IsNull(callback.Result);
                }
            }
        }

        private static CompositeMLDsaAlgorithm Algorithm(int strength, bool p384 = false) => strength switch
        {
            44 => CompositeMLDsaAlgorithm.MLDsa44WithECDsaP256,
            65 when p384 => CompositeMLDsaAlgorithm.MLDsa65WithECDsaP384,
            65 => CompositeMLDsaAlgorithm.MLDsa65WithECDsaP256,
            _ => CompositeMLDsaAlgorithm.MLDsa87WithECDsaP384
        };

        private static X509Certificate2 Certificate(CompositeMLDsa key)
        {
            var spki = new AsnReader(key.ExportSubjectPublicKeyInfo(), AsnEncodingRules.DER).ReadSequence();
            return ClientAssertionMlDsaTests.CreatePublicCertificate(
                spki.ReadSequence().ReadObjectIdentifier(),
                key.ExportCompositeMLDsaPublicKey());
        }

        private static CompositeMLDsa Import(CompositeMLDsa key)
        {
            byte[] pkcs8 = key.ExportPkcs8PrivateKey();
            try
            {
                return CompositeMLDsa.ImportPkcs8PrivateKey(pkcs8);
            }
            finally
            {
                Array.Clear(pkcs8, 0, pkcs8.Length);
            }
        }

        private sealed class NonExportableKey : CompositeMLDsa
        {
            private readonly CompositeMLDsa _inner;
            internal int SigningCalls { get; private set; }
            internal bool Disposed { get; private set; }
            internal CryptographicException Failure { get; set; }

            internal NonExportableKey(CompositeMLDsa inner) : base(inner.Algorithm) => _inner = inner;

            protected override int SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination)
            {
                SigningCalls++;
                if (Failure is not null)
                {
                    throw Failure;
                }
                return _inner.SignData(data, destination, context);
            }

            protected override bool VerifyDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) =>
                _inner.VerifyData(data, signature, context);

            protected override int ExportCompositeMLDsaPublicKeyCore(Span<byte> destination) =>
                _inner.ExportCompositeMLDsaPublicKey(destination);

            protected override int ExportCompositeMLDsaPrivateKeyCore(Span<byte> destination) =>
                throw new AssertFailedException("MSAL must not export the composite private key.");

            protected override bool TryExportPkcs8PrivateKeyCore(Span<byte> destination, out int bytesWritten) =>
                throw new AssertFailedException("MSAL must not export PKCS#8 private material.");

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }
    }
#pragma warning restore SYSLIB5006
}
