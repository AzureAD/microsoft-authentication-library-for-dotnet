// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.Identity.Test.Unit.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Microsoft.Identity.Test.Unit
{
    [TestClass]
    public class BearerFicPopTests : TestBase
    {
        private static string Assertion(long exp) =>
            "e30." + Base64UrlHelpers.Encode($"{{\"exp\":{exp},\"sub\":\"test\"}}") + ".signature";

        private readonly List<CngKey> _persistedKeys = new();

        public override void TestCleanup()
        {
            foreach (var key in _persistedKeys)
            {
                key.Delete();
            }

            _persistedKeys.Clear();
            base.TestCleanup();
        }

        // Schannel requires persisted CNG keys on Windows, so caller keys are persisted there.
        private AsymmetricAlgorithm CreateKey(string algorithm)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return algorithm switch
                {
                    "RS256" => RSA.Create(2048),
                    "ES256" => ECDsa.Create(ECCurve.NamedCurves.nistP256),
                    "ES384" => ECDsa.Create(ECCurve.NamedCurves.nistP384),
                    "ES512" => ECDsa.Create(ECCurve.NamedCurves.nistP521),
                    _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
                };
            }

            CngAlgorithm cngAlgorithm = algorithm switch
            {
                "RS256" => CngAlgorithm.Rsa,
                "ES256" => CngAlgorithm.ECDsaP256,
                "ES384" => CngAlgorithm.ECDsaP384,
                "ES512" => CngAlgorithm.ECDsaP521,
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
            };
            var creation = new CngKeyCreationParameters { Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider };
            if (cngAlgorithm == CngAlgorithm.Rsa)
            {
                creation.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.Persist));
            }

            var key = CngKey.Create(cngAlgorithm, "MSAL-TEST-" + Guid.NewGuid().ToString("N"), creation);
            _persistedKeys.Add(key);
            return cngAlgorithm == CngAlgorithm.Rsa ? new RSACng(key) : new ECDsaCng(key);
        }

        private static IConfidentialClientApplication CreateApp(MockHttpManager http, Func<string> getAssertion, List<string> logs = null)
        {
            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant)
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpManager(http)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(getAssertion()));

            if (logs is not null)
            {
                builder.WithLogging((_, message, _) => { lock (logs) { logs.Add(message); } }, LogLevel.Info, enablePiiLogging: false);
            }

            return builder.Build();
        }

        [TestMethod]
        [DataRow("RS256")]
        [DataRow("ES256")]
        [DataRow("ES384")]
        [DataRow("ES512")]
        public async Task ProofUsesExactAssertionAndCallerKeyAsync(string algorithm)
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = CreateKey(algorithm);
            long expiry = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds();
            string assertion = Assertion(expiry);
            var app = CreateApp(http, () => assertion);
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            var bindingKey = new MtlsPopKey(key);
            long minProofExpiry = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(bindingKey).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.BindingCertificate.NotAfter.ToUniversalTime() > result.ExpiresOn.UtcDateTime);
            Assert.AreEqual(TestConstants.AuthorityTenant + "oauth2/v2.0/token", handler.ActualRequestMessage.RequestUri.GetLeftPart(UriPartial.Path));
            Assert.IsEmpty(handler.ClientCertificates);
            var form = handler.ActualRequestPostData;
            Assert.AreEqual("mtls_pop", form["token_type"]);
            Assert.AreEqual("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
            Assert.AreEqual(assertion, form["client_assertion"]);
            Assert.IsFalse(form.ContainsKey("req_cnf"));
            string[] parts = form["req_cnf_proof"].Split('.');
            using var header = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(parts[0]));
            using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(parts[1]));
            Assert.AreEqual("JWT", header.RootElement.GetProperty("typ").GetString());
            Assert.AreEqual(algorithm, header.RootElement.GetProperty("alg").GetString());
            var chain = header.RootElement.GetProperty("x5c");
            Assert.AreEqual(1, chain.GetArrayLength());
            CollectionAssert.AreEqual(result.BindingCertificate.RawData, chain[0].GetBytesFromBase64());
            Assert.IsGreaterThanOrEqualTo(minProofExpiry, payload.RootElement.GetProperty("exp").GetInt64());
            using var sha256 = SHA256.Create();
            Assert.AreEqual(Base64UrlHelpers.Encode(sha256.ComputeHash(Encoding.UTF8.GetBytes(assertion))),
                payload.RootElement.GetProperty("client_assertion_sha256").GetString());
            VerifySignature(key, algorithm, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                Base64UrlHelpers.DecodeBytes(parts[2]));
        }

        private static void VerifySignature(AsymmetricAlgorithm key, string algorithm, byte[] input, byte[] signature)
        {
            if (key is RSA rsa)
            {
                Assert.IsTrue(rsa.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
            else
            {
                var ec = (ECDsa)key;
                Assert.IsTrue(ec.VerifyData(input, signature, new HashAlgorithmName("SHA" + algorithm.Substring(2))));
            }
        }

        [TestMethod]
        [DataRow("RS256")]
        [DataRow("ES256")]
        public async Task DifferentBindingKeyBypassesCachedTokenAsync(string algorithm)
        {
            // Arrange
            using var http = new MockHttpManager();
            using var keyA = CreateKey(algorithm);
            using var keyB = CreateKey(algorithm);
            string assertion = Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            int calls = 0;
            var app = CreateApp(http, () => { calls++; return assertion; });
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "token-A", tokenType: "mtls_pop");
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "token-B", tokenType: "mtls_pop");

            Task<AuthenticationResult> AcquireAsync(AsymmetricAlgorithm key) =>
                app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithMtlsProofOfPossession(new MtlsPopKey(key)).ExecuteAsync();

            // Act
            var firstA = await AcquireAsync(keyA).ConfigureAwait(false);
            var cachedA = await AcquireAsync(keyA).ConfigureAwait(false);
            var firstB = await AcquireAsync(keyB).ConfigureAwait(false);
            var cachedB = await AcquireAsync(keyB).ConfigureAwait(false);
            var backToA = await AcquireAsync(keyA).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, calls);
            Assert.AreEqual(TokenSource.IdentityProvider, firstA.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, cachedA.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.IdentityProvider, firstB.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, cachedB.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, backToA.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("token-A", firstA.AccessToken);
            Assert.AreEqual("token-A", cachedA.AccessToken);
            Assert.AreEqual("token-B", firstB.AccessToken);
            Assert.AreEqual("token-B", cachedB.AccessToken);
            Assert.AreEqual("token-A", backToA.AccessToken);
            CollectionAssert.AreNotEqual(firstA.BindingCertificate.GetPublicKey(), firstB.BindingCertificate.GetPublicKey());
            Assert.AreSame(firstA.BindingCertificate, cachedA.BindingCertificate);
            Assert.AreSame(firstA.BindingCertificate, backToA.BindingCertificate);
            Assert.AreSame(firstB.BindingCertificate, cachedB.BindingCertificate);
        }

        [TestMethod]
        public async Task ManagedBindingAndBearerEntriesAreIsolatedAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "bound", tokenType: "mtls_pop");
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "bearer");
            var request = app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession();

            // Act
            var bound = await request.ExecuteAsync().ConfigureAwait(false);
            var bearer = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
            var cached = await request.ExecuteAsync().ConfigureAwait(false);
            var freshRequest = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreSame(bound.BindingCertificate, cached.BindingCertificate);
            Assert.AreSame(bound.BindingCertificate, freshRequest.BindingCertificate);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, freshRequest.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("bound", cached.AccessToken);
            Assert.AreEqual("bearer", bearer.AccessToken);
            Assert.IsNull(bearer.BindingCertificate);
        }

        [TestMethod]
        [DataRow("RS256")]
        [DataRow("ES256")]
        public void RawKeyCertificateIsStableUntilRotation(string algorithm)
        {
            // Arrange
            using var key = CreateKey(algorithm);
            var bindingKey = new MtlsPopKey(key);
            var certificates = new BearerFicBindingKeys(new BearerFicBindingKeys.ManagedBindingKey());
            var now = DateTimeOffset.UtcNow;

            // Act
            var initial = certificates.Resolve(bindingKey, now);
            var reused = certificates.Resolve(bindingKey, now.AddDays(4));
            var rotated = certificates.Resolve(bindingKey, now.AddDays(6));

            // Assert
            // NotBefore is backdated for resource clock skew; NotAfter (and renewal) is not.
            Assert.AreEqual(now.AddDays(7).ToUnixTimeSeconds(), new DateTimeOffset(initial.NotAfter.ToUniversalTime()).ToUnixTimeSeconds());
            Assert.AreEqual(now.AddMinutes(-5).ToUnixTimeSeconds(), new DateTimeOffset(initial.NotBefore.ToUniversalTime()).ToUnixTimeSeconds());
            Assert.AreSame(initial, reused);
            CollectionAssert.AreEqual(initial.GetPublicKey(), rotated.GetPublicKey());
            CollectionAssert.AreNotEqual(initial.RawData, rotated.RawData);
            var proof = BearerFicProof.Create(
                Assertion(now.AddHours(1).ToUnixTimeSeconds()), initial, new CommonCryptographyManager(), now).Split('.');
            using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(proof[1]));
            Assert.AreEqual(now.AddMinutes(10).ToUnixTimeSeconds(), payload.RootElement.GetProperty("exp").GetInt64());
            VerifySignature(key, algorithm, Encoding.ASCII.GetBytes(proof[0] + "." + proof[1]), Base64UrlHelpers.DecodeBytes(proof[2]));
        }

        [TestMethod]
        public async Task ManagedRotationRetainsOutstandingResultsAsync()
        {
            // Arrange
            var certificates = new BearerFicBindingKeys(new BearerFicBindingKeys.ManagedBindingKey());
            var now = DateTimeOffset.UtcNow;
            var first = certificates.Resolve(null, now);

            // Act
            var renewed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => certificates.Resolve(null, now.AddDays(6))))).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(renewed.All(cert => ReferenceEquals(renewed[0], cert)));
            CollectionAssert.AreNotEqual(first.GetPublicKey(), renewed[0].GetPublicKey());
            using var original = first.GetRSAPrivateKey();
            Assert.IsNotNull(original);
        }

        [TestMethod]
        public async Task RawKeyBindingComposesWithAdditionalBodyParametersAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = CreateKey("ES256");
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(new MtlsPopKey(key))
                .WithAttributes("{\"test\":\"value\"}")
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("{\"test\":\"value\"}", handler.ActualRequestPostData["attributes"]);
            using var publicKey = result.BindingCertificate.GetECDsaPublicKey();
            byte[] data = Encoding.ASCII.GetBytes("test");
            Assert.IsTrue(publicKey.VerifyData(data, ((ECDsa)key).SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
        }

        [TestMethod]
        public async Task TokenRequestHandlersSeeTheCompleteRequestIncludingProofAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            string assertion = Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            var app = CreateApp(http, () => assertion);
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            string proofSeenByHandler = null;

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession()
                .OnBeforeTokenRequest(data =>
                {
                    proofSeenByHandler = data.BodyParameters["req_cnf_proof"];
                    return Task.CompletedTask;
                })
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            var post = handler.ActualRequestPostData;
            Assert.AreEqual(proofSeenByHandler, post["req_cnf_proof"]);
            string[] proof = post["req_cnf_proof"].Split('.');
            using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(proof[1]));
            using var sha256 = SHA256.Create();
            Assert.AreEqual(Base64UrlHelpers.Encode(sha256.ComputeHash(Encoding.UTF8.GetBytes(assertion))),
                payload.RootElement.GetProperty("client_assertion_sha256").GetString());
            using var key = result.BindingCertificate.GetRSAPublicKey();
            VerifySignature(key, "RS256", Encoding.ASCII.GetBytes(proof[0] + "." + proof[1]), Base64UrlHelpers.DecodeBytes(proof[2]));
        }

        [TestMethod]
        public async Task HandlerThatReplacesAssertionOwnsTheProofAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            string assertion = Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            string replaced = Assertion(DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds());
            var app = CreateApp(http, () => assertion);
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");

            // Act
            await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession()
                .OnBeforeTokenRequest(data =>
                {
                    data.BodyParameters["client_assertion"] = replaced;
                    return Task.CompletedTask;
                })
                .ExecuteAsync().ConfigureAwait(false);

            // Assert: MSAL sends the handler's form as-is and does not re-sign the proof.
            var post = handler.ActualRequestPostData;
            Assert.AreEqual(replaced, post["client_assertion"]);
            using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(post["req_cnf_proof"].Split('.')[1]));
            using var sha256 = SHA256.Create();
            Assert.AreEqual(Base64UrlHelpers.Encode(sha256.ComputeHash(Encoding.UTF8.GetBytes(assertion))),
                payload.RootElement.GetProperty("client_assertion_sha256").GetString());
        }

        [TestMethod]
        [DataRow("req_cnf")]
        [DataRow("req_cnf_proof")]
        public async Task RejectsConflictingConfirmationBeforePostAsync(string parameter)
        {
            // Arrange
            using var http = new MockHttpManager();
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));

            // Act
            var ex = await Assert.ThrowsAsync<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession()
                .WithExtraBodyParameters(new Dictionary<string, string> { [parameter] = "conflict" })
                .ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidCredentialMaterial, ex.ErrorCode);
        }

        [TestMethod]
        public void InvalidBindingKeyDoesNotFallBackToManagedKey()
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = ECDiffieHellman.Create();
            var request = CreateApp(http, () => "unused").AcquireTokenForClient(TestConstants.s_scope);

            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => request.WithMtlsProofOfPossession(null));
            Assert.Throws<ArgumentNullException>(() => new MtlsPopKey(null));
            Assert.Throws<NotSupportedException>(() => new MtlsPopKey(key));
        }

        [TestMethod]
        public void CallerKeyRequiresExperimentalFeatures()
        {
            // Arrange
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult("unused"))
                .Build();

            // Act
            var ex = Assert.Throws<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(new MtlsPopKey(key)));

            // Assert
            Assert.AreEqual(MsalError.ExperimentalFeature, ex.ErrorCode);
        }

        [TestMethod]
        public async Task TypedAssertionWithoutCertificateDoesNotOptIntoIndependentBindingAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            int calls = 0;
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant)
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpManager(http)
                .WithClientAssertion((_, _) =>
                {
                    calls++;
                    return Task.FromResult(new ClientSignedAssertion { Assertion = Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()) });
                })
                .Build();

            // Act
            var withKey = Assert.Throws<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(new MtlsPopKey(key)));
            var withoutKey = await Assert.ThrowsAsync<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession().ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidCredentialMaterial, withKey.ErrorCode);
            StringAssert.Contains(withKey.Message, "WithClientAssertion");
            Assert.AreEqual(MsalError.MtlsCertificateNotProvided, withoutKey.ErrorCode);
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public async Task IndependentBindingRejectsCompetingTokenTypesAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            var app = CreateApp(http, () => "unused");

            // Act
            var ex = await Assert.ThrowsAsync<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession()
                .WithProofOfPosessionKeyId("other-key")
                .ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidCredentialMaterial, ex.ErrorCode);
            StringAssert.Contains(ex.Message, "WithMtlsProofOfPossession");
        }

        [TestMethod]
        [DataRow("Bearer", "3600", MsalError.TokenTypeMismatch)]
        public async Task InvalidResponseIsNotCachedAsync(string type, string expiresIn, string error)
        {
            // Arrange
            using var http = new MockHttpManager();
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: type, expiresIn: expiresIn);
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");

            // Act
            var ex = await Assert.ThrowsAsync<MsalClientException>(() =>
                app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession().ExecuteAsync()).ConfigureAwait(false);
            var next = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(error, ex.ErrorCode);
            Assert.AreEqual(TokenSource.IdentityProvider, next.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("RS256")]
        [DataRow("ES256")]
        public async Task IndependentBindingRejectsAppTokenProviderAsync(string algorithm)
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = algorithm is null ? null : CreateKey(algorithm);
            int providerCalls = 0;
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant)
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpManager(http)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds())))
                .WithAppTokenProvider(_ =>
                {
                    providerCalls++;
                    return Task.FromResult(new AppTokenProviderResult { AccessToken = "unbound", ExpiresInSeconds = 3600 });
                })
                .Build();
            var request = app.AcquireTokenForClient(TestConstants.s_scope);
            request = key is null ? request.WithMtlsProofOfPossession() : request.WithMtlsProofOfPossession(new MtlsPopKey(key));

            // Act
            var ex = await Assert.ThrowsAsync<MsalClientException>(() => request.ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidCredentialMaterial, ex.ErrorCode);
            Assert.AreEqual(MsalErrorMessage.MtlsPopBindingNotSupportedWithAppTokenProvider, ex.Message);
            Assert.AreEqual(0, providerCalls);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RequestTenantOverridesNonTenantedAppAuthorityAsync(bool callerKey)
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = callerKey ? CreateKey("RS256") : null;
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority("https://login.microsoftonline.com/common")
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpManager(http)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds())))
                .Build();
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");

            AcquireTokenForClientParameterBuilder Request()
            {
                var builder = app.AcquireTokenForClient(TestConstants.s_scope);
                return callerKey ? builder.WithMtlsProofOfPossession(new MtlsPopKey(key)) : builder.WithMtlsProofOfPossession();
            }

            // Act
            var result = await Request().WithTenantId(TestConstants.TenantId).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("mtls_pop", result.TokenType);
            Assert.AreEqual($"https://login.microsoftonline.com/{TestConstants.TenantId}/oauth2/v2.0/token",
                handler.ActualRequestMessage.RequestUri.GetLeftPart(UriPartial.Path));
        }

        [TestMethod]
        public async Task SerializedCacheKeepsTokensForEachBindingKeyAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            using var keyA = CreateKey("RS256");
            using var keyB = CreateKey("RS256");
            int calls = 0;
            byte[] blob = null;
            var app = CreateApp(http, () => { calls++; return Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()); });
            app.AppTokenCache.SetBeforeAccess(args => args.TokenCache.DeserializeMsalV3(blob, shouldClearExistingCache: true));
            app.AppTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    blob = args.TokenCache.SerializeMsalV3();
                }
            });
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "token-A", tokenType: "mtls_pop");
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "token-B", tokenType: "mtls_pop");

            Task<AuthenticationResult> AcquireAsync(AsymmetricAlgorithm key) =>
                app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithMtlsProofOfPossession(new MtlsPopKey(key)).ExecuteAsync();

            // Act
            var firstA = await AcquireAsync(keyA).ConfigureAwait(false);
            var firstB = await AcquireAsync(keyB).ConfigureAwait(false);
            var backToA = await AcquireAsync(keyA).ConfigureAwait(false);
            var backToB = await AcquireAsync(keyB).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, firstA.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.IdentityProvider, firstB.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, backToA.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("token-A", backToA.AccessToken);
            Assert.AreEqual(TokenSource.Cache, backToB.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("token-B", backToB.AccessToken);
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        [DataRow("jws")]
        [DataRow("expired-jws")]
        [DataRow("header.key.iv.ciphertext.tag")]
        [DataRow("opaque-assertion")]
        public async Task ProofLifetimeIsTenMinutesForAnyAssertionFormatAsync(string assertion)
        {
            // Arrange
            assertion = assertion switch
            {
                "jws" => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()),
                "expired-jws" => Assertion(1),
                _ => assertion
            };
            using var http = new MockHttpManager();
            var app = CreateApp(http, () => assertion);
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            long before = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();

            // Act
            await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);

            // Assert
            long after = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
            Assert.AreEqual(assertion, handler.ActualRequestPostData["client_assertion"]);
            string[] proof = handler.ActualRequestPostData["req_cnf_proof"].Split('.');
            using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(proof[1]));
            long exp = payload.RootElement.GetProperty("exp").GetInt64();
            Assert.IsTrue(exp >= before && exp <= after, $"Unexpected proof exp {exp}.");
        }

        [TestMethod]
        public void CertificateJustBeforeRenewalStillFitsADayLongToken()
        {
            // Arrange
            var keys = new BearerFicBindingKeys(new BearerFicBindingKeys.ManagedBindingKey());
            var now = DateTimeOffset.UtcNow;
            var initial = keys.Resolve(null, now);
            var lastDayBeforeRenewal = now.AddDays(5).AddMinutes(-1);

            // Act
            var reused = keys.Resolve(null, lastDayBeforeRenewal);
            var binding = new Microsoft.Identity.Client.AuthScheme.PoP.MtlsPopAuthenticationOperation(reused);

            // Assert: a 24-hour token issued after an hour of latency still fits the certificate.
            Assert.AreSame(initial, reused);
            Assert.IsTrue(binding.CanBind(lastDayBeforeRenewal.AddHours(25)));
        }

        [TestMethod]
        [DataRow("604680")] // Seven days minus two minutes falls inside the safety margin.
        [DataRow("604800")]
        public async Task TokenOutlivingCertificateIsReturnedButNotServedFromCacheAsync(string expiresIn)
        {
            // Arrange
            using var http = new MockHttpManager();
            var logs = new List<string>();
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()), logs);
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop", expiresIn: expiresIn);
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");

            // Act
            var first = await app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession()
                .ExecuteAsync().ConfigureAwait(false);
            var second = await app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession()
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.IdentityProvider, second.AuthenticationResultMetadata.TokenSource);
            string log = logs.Single(l => l.Contains("token endpoint outlives its binding certificate"));
            StringAssert.Contains(log, "certificate expires on");
            StringAssert.Contains(log, "required buffer");
        }

        [TestMethod]
        public async Task CachedTokenOutlivingCertificateIsBypassedAndLoggedAsync()
        {
            // Arrange: a cache written elsewhere holds a token for the current key that outlives the certificate.
            using var http = new MockHttpManager();
            var logs = new List<string>();
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()), logs);
            byte[] blob = null;
            app.AppTokenCache.SetBeforeAccess(args => { if (blob is not null) { args.TokenCache.DeserializeMsalV3(blob); } });
            app.AppTokenCache.SetAfterAccess(args => { if (args.HasStateChanged) { blob = args.TokenCache.SerializeMsalV3(); } });
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            await app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);

            string farFuture = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds().ToString();
            blob = Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(
                Encoding.UTF8.GetString(blob), "\"(expires_on|extended_expires_on)\":\"\\d+\"", m => $"\"{m.Groups[1].Value}\":\"{farFuture}\""));
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            logs.Clear();

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope).WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            string log = logs.Single(l => l.Contains("Cached token outlives its binding certificate"));
            StringAssert.Contains(log, "certificate expires on");
        }

        [TestMethod]
        public void CertificateRenewalIsLogged()
        {
            // Arrange
            var logger = Substitute.For<ILoggerAdapter>();
            logger.IsLoggingEnabled(Arg.Any<LogLevel>()).Returns(true);
            var keys = new BearerFicBindingKeys(new BearerFicBindingKeys.ManagedBindingKey());
            var bindingKey = new MtlsPopKey(CreateKey("RS256"));
            var now = DateTimeOffset.UtcNow;

            // Act
            keys.Resolve(bindingKey, now, logger);
            keys.Resolve(bindingKey, now.AddDays(4), logger);
            keys.Resolve(bindingKey, now.AddDays(6), logger);

            // Assert: one log on creation, none on reuse, one on renewal.
            logger.Received(1).Log(LogLevel.Info, string.Empty, Arg.Is<string>(m => m.Contains("Created binding certificate")));
            logger.Received(1).Log(LogLevel.Info, string.Empty, Arg.Is<string>(m =>
                m.Contains("Renewed binding certificate") && m.Contains("Cached tokens bound to the previous certificate will not be used")));
        }

        [TestMethod]
        public async Task ManagedKeyIsSharedAcrossApplicationsAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            string assertion = Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());

            // Act
            var first = await CreateApp(http, () => assertion).AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);
            var second = await CreateApp(http, () => assertion).AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession().ExecuteAsync().ConfigureAwait(false);

            // Assert: a new application does not create (and later leak) another persisted key.
            Assert.AreEqual(TokenSource.IdentityProvider, second.AuthenticationResultMetadata.TokenSource);
            Assert.AreSame(first.BindingCertificate, second.BindingCertificate);
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        public async Task EphemeralCallerKeyFailsBeforePostOnWindowsAsync()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Inconclusive("Schannel ephemeral-key restriction is Windows only.");
            }

            // Arrange
            using var http = new MockHttpManager();
            using var key = RSA.Create(2048);
            var app = CreateApp(http, () => Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()));

            // Act
            var ex = await Assert.ThrowsAsync<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(new MtlsPopKey(key))
                .ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidCredentialMaterial, ex.ErrorCode);
            Assert.AreEqual(MsalErrorMessage.MtlsPopEphemeralWindowsKey, ex.Message);
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        public void ManagedRotationDeletesKeyRetiredAtPreviousRotation()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Inconclusive("Persisted managed keys are Windows only.");
            }

            // Arrange
            var keys = new BearerFicBindingKeys(new BearerFicBindingKeys.ManagedBindingKey());
            var now = DateTimeOffset.UtcNow;
            var first = keys.Resolve(null, now);

            // Act
            var second = keys.Resolve(null, now.AddDays(6));
            using (var stillUsable = first.GetRSAPrivateKey())
            {
                Assert.IsNotNull(stillUsable);
            }

            var third = keys.Resolve(null, now.AddDays(12));

            // Assert
            Assert.AreNotSame(second, third);
            Assert.Throws<CryptographicException>(() =>
            {
                using var deleted = first.GetRSAPrivateKey();
                deleted.SignData(new byte[] { 1 }, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            });
            using var current = second.GetRSAPrivateKey();
            Assert.IsNotNull(current.SignData(new byte[] { 1 }, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("RS256")]
        [DataRow("ES256")]
        public async Task BindingCertificateAuthenticatesTlsClientAsync(string algorithm)
        {
            // Arrange
            using var key = algorithm is null ? null : CreateKey(algorithm);
            var bindingCertificate = new BearerFicBindingKeys(new BearerFicBindingKeys.ManagedBindingKey()).Resolve(key is null ? null : new MtlsPopKey(key), DateTimeOffset.UtcNow);

            // Act
            byte[] received = await TlsHandshakeAsync(bindingCertificate).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(received, "The TLS stack did not send the binding certificate.");
            CollectionAssert.AreEqual(bindingCertificate.RawData, received);
        }

        private async Task<byte[]> TlsHandshakeAsync(X509Certificate2 clientCertificate)
        {
            using var serverKey = (RSA)CreateKey("RS256");
            var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var serverCertificate = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));

            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                var serverTask = Task.Run(async () =>
                {
                    using var serverClient = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    using var server = new System.Net.Security.SslStream(serverClient.GetStream(), false, (_, _, _, _) => true);
                    await server.AuthenticateAsServerAsync(serverCertificate, clientCertificateRequired: true,
                        System.Security.Authentication.SslProtocols.Tls12, checkCertificateRevocation: false).ConfigureAwait(false);
                    return server.RemoteCertificate?.GetRawCertData();
                });

                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port).ConfigureAwait(false);
                using var client = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, _, _, _) => true, (_, _, _, _, _) => clientCertificate);
                await client.AuthenticateAsClientAsync("localhost", new X509CertificateCollection { clientCertificate },
                    System.Security.Authentication.SslProtocols.Tls12, checkCertificateRevocation: false).ConfigureAwait(false);
                return await serverTask.ConfigureAwait(false);
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
