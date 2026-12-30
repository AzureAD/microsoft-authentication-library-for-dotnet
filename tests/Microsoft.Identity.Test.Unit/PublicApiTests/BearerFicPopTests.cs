// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.Identity.Test.Unit.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
    [TestClass]
    public class BearerFicPopTests : TestBase
    {
        private static string Assertion(long exp) =>
            "e30." + Base64UrlHelpers.Encode($"{{\"exp\":{exp},\"sub\":\"test\"}}") + ".signature";

        private static AsymmetricAlgorithm CreateKey(string algorithm) => algorithm switch
        {
            "RS256" => RSA.Create(2048),
            "ES256" => ECDsa.Create(ECCurve.NamedCurves.nistP256),
            "ES384" => ECDsa.Create(ECCurve.NamedCurves.nistP384),
            "ES512" => ECDsa.Create(ECCurve.NamedCurves.nistP521),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
        };

        private static IConfidentialClientApplication CreateApp(MockHttpManager http, Func<string> getAssertion) =>
            ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant)
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpManager(http)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(getAssertion()))
                .Build();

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

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(bindingKey).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreSame(key, bindingKey.AsymmetricKey);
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
            Assert.AreEqual(expiry, payload.RootElement.GetProperty("exp").GetInt64());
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
            var certificates = new FicBindingCertificates();
            var now = DateTimeOffset.UtcNow;

            // Act
            var initial = certificates.Resolve(bindingKey, now);
            var reused = certificates.Resolve(bindingKey, now.AddDays(5));
            var rotated = certificates.Resolve(bindingKey, now.AddDays(6));

            // Assert
            Assert.AreEqual(TimeSpan.FromDays(7), initial.NotAfter.ToUniversalTime() - initial.NotBefore.ToUniversalTime());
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
            var certificates = new FicBindingCertificates();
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
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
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
            Assert.IsTrue(publicKey.VerifyData(data, key.SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
        }

        [TestMethod]
        public async Task PKeyAuthReplaySignsEachFinalFormWithoutResolvingTheAssertionAgainAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            int calls = 0;
            string assertion = Assertion(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            string replayAssertion = Assertion(DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds());
            var app = CreateApp(http, () => { calls++; return assertion; });
            var first = http.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedMethod = HttpMethod.Post,
                ResponseMessage = MockHelpers.CreatePKeyAuthChallengeResponse()
            });
            var replay = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession()
                .OnBeforeTokenRequest(data =>
                {
                    Assert.IsFalse(data.BodyParameters.ContainsKey("req_cnf_proof"));
                    if (data.Headers.ContainsKey("Authorization"))
                    {
                        data.BodyParameters["client_assertion"] = replayAssertion;
                    }

                    return Task.CompletedTask;
                })
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, calls);
            Assert.AreEqual(TestConstants.PKeyAuthResponse, replay.ActualRequestHeaders.Authorization.ToString());
            Assert.AreEqual(assertion, first.ActualRequestPostData["client_assertion"]);
            Assert.AreEqual(replayAssertion, replay.ActualRequestPostData["client_assertion"]);
            foreach (var post in new[] { first.ActualRequestPostData, replay.ActualRequestPostData })
            {
                string[] proof = post["req_cnf_proof"].Split('.');
                using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(proof[1]));
                using var sha256 = SHA256.Create();
                Assert.AreEqual(Base64UrlHelpers.Encode(sha256.ComputeHash(Encoding.UTF8.GetBytes(post["client_assertion"]))),
                    payload.RootElement.GetProperty("client_assertion_sha256").GetString());
                using var key = result.BindingCertificate.GetRSAPublicKey();
                VerifySignature(key, "RS256", Encoding.ASCII.GetBytes(proof[0] + "." + proof[1]), Base64UrlHelpers.DecodeBytes(proof[2]));
            }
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
        [DataRow("not-a-jwt")]
        [DataRow("e30.e30.signature")]
        [DataRow("e30.invalid-value.signature")]
        [DataRow("e30.eyJleHAiOjF9.signature")]
        public async Task InvalidOrExpiredAssertionFailsBeforePostAsync(string assertion)
        {
            // Arrange
            using var http = new MockHttpManager();
            var app = CreateApp(http, () => assertion);

            // Act
            var ex = await Assert.ThrowsAsync<MsalClientException>(() => app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession()
                .ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidClientAssertion, ex.ErrorCode);
            Assert.DoesNotContain(assertion, ex.ToString());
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
        [DataRow("mtls_pop", "604680", MsalError.InvalidCertificate)] // Seven days minus two minutes falls inside the safety margin.
        [DataRow("mtls_pop", "604800", MsalError.InvalidCertificate)]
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
    }
}
