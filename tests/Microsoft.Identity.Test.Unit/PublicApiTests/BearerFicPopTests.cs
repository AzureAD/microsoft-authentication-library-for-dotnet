// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if NET10_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.AuthScheme.PoP;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.Identity.Test.Unit.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
#pragma warning disable SYSLIB5006 // Experimental .NET ML-DSA API.
    [TestClass]
    public class BearerFicPopTests : TestBase
    {
        private static string Assertion(long exp) =>
            "e30." + Base64UrlHelpers.Encode($"{{\"exp\":{exp},\"sub\":\"test\"}}") + ".signature";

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
        [DataRow("ML-DSA-44")]
        [DataRow("ML-DSA-65")]
        [DataRow("ML-DSA-87")]
        public async Task ManagedProofUsesExactAssertionAndResourceCertificateAsync(string algorithm)
        {
            // Arrange
            if (algorithm.StartsWith("ML-DSA", StringComparison.Ordinal) && !MLDsa.IsSupported)
            {
                Assert.Inconclusive("The local provider does not support ML-DSA.");
            }

            using var http = new MockHttpManager();
            long expiry = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeSeconds();
            string assertion = Assertion(expiry);
            int calls = 0;
            var app = CreateApp(http, () => { calls++; return assertion; });
            var handler = http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(tokenType: "mtls_pop");
            var options = new PoPOptions { ManagedKeyAlgorithm = algorithm };

            // Act
            var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(options).ExecuteAsync().ConfigureAwait(false);
            var cached = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(options).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, calls);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreSame(result.BindingCertificate, cached.BindingCertificate);
            Assert.IsTrue(result.BindingCertificate.NotAfter.ToUniversalTime() > result.ExpiresOn.UtcDateTime);
            Assert.AreEqual(TestConstants.AuthorityTenant + "oauth2/v2.0/token", handler.ActualRequestMessage.RequestUri.GetLeftPart(UriPartial.Path));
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
            Assert.AreEqual(Base64UrlHelpers.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(assertion))),
                payload.RootElement.GetProperty("client_assertion_sha256").GetString());
            VerifySignature(result.BindingCertificate, algorithm, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                Base64UrlHelpers.DecodeBytes(parts[2]));
        }

        private static void VerifySignature(X509Certificate2 cert, string algorithm, byte[] input, byte[] signature)
        {
            if (algorithm == "RS256")
            {
                using var rsa = cert.GetRSAPublicKey();
                Assert.IsTrue(rsa.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
            else if (algorithm.StartsWith("ES", StringComparison.Ordinal))
            {
                using var ec = cert.GetECDsaPublicKey();
                Assert.IsTrue(ec.VerifyData(input, signature, new HashAlgorithmName("SHA" + algorithm[2..]),
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            }
            else
            {
                using var ml = cert.GetMLDsaPublicKey();
                Assert.AreEqual(algorithm, ml.Algorithm.Name);
                Assert.IsTrue(ml.VerifyData(input, signature));
            }
        }

        [TestMethod]
        public async Task CallerCertificateAndBearerEntriesAreIsolatedAsync()
        {
            // Arrange
            using var http = new MockHttpManager();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256);
            var now = DateTimeOffset.UtcNow;
            using var first = request.CreateSelfSigned(now, now.AddDays(2));
            using var second = request.CreateSelfSigned(now, now.AddDays(3));
            var app = CreateApp(http, () => Assertion(now.AddHours(1).ToUnixTimeSeconds()));
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "first", tokenType: "mtls_pop");
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "second", tokenType: "mtls_pop");
            http.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "bearer");

            // Act
            var a = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(new PoPOptions { BindingCertificate = first }).ExecuteAsync().ConfigureAwait(false);
            var b = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithMtlsProofOfPossession(new PoPOptions { BindingCertificate = second }).ExecuteAsync().ConfigureAwait(false);
            var bearer = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreSame(first, a.BindingCertificate);
            Assert.AreSame(second, b.BindingCertificate);
            Assert.AreEqual("second", b.AccessToken);
            Assert.AreEqual("bearer", bearer.AccessToken);
            Assert.IsNull(bearer.BindingCertificate);
        }

        [TestMethod]
        [DataRow("RS256")]
        [DataRow("ES256")]
        [DataRow("ML-DSA-65")]
        public void RawKeyCertificateIsStableUntilRotation(string algorithm)
        {
            // Arrange
            if (algorithm == "ML-DSA-65" && !MLDsa.IsSupported)
            {
                Assert.Inconclusive("The local provider does not support ML-DSA.");
            }

            using IDisposable key = algorithm switch
            {
                "RS256" => RSA.Create(2048),
                "ES256" => ECDsa.Create(ECCurve.NamedCurves.nistP256),
                _ => MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65)
            };
            PoPOptions Options() => key switch
            {
                RSA rsa => PoPOptions.FromKey(rsa),
                ECDsa ec => PoPOptions.FromKey(ec),
                MLDsa ml => PoPOptions.FromKey(ml),
                _ => throw new InvalidOperationException()
            };
            var provider = new FicBindingCertificates();
            var now = DateTimeOffset.UtcNow;

            // Act
            var initial = provider.Resolve(Options(), now);
            var reused = provider.Resolve(Options(), now.AddDays(5));
            var rotated = provider.Resolve(Options(), now.AddDays(6));

            // Assert
            Assert.AreEqual(TimeSpan.FromDays(7), initial.NotAfter.ToUniversalTime() - initial.NotBefore.ToUniversalTime());
            Assert.AreSame(initial, reused);
            CollectionAssert.AreEqual(initial.GetPublicKey(), rotated.GetPublicKey());
            CollectionAssert.AreNotEqual(initial.RawData, rotated.RawData);
            var proof = new BearerFicPopOperation(initial).CreateProof(
                Assertion(now.AddHours(1).ToUnixTimeSeconds()), new CommonCryptographyManager(), now).Split('.');
            using var payload = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(proof[1]));
            Assert.AreEqual(now.AddMinutes(10).ToUnixTimeSeconds(), payload.RootElement.GetProperty("exp").GetInt64());
            VerifySignature(initial, algorithm, Encoding.ASCII.GetBytes(proof[0] + "." + proof[1]), Base64UrlHelpers.DecodeBytes(proof[2]));
        }

        [TestMethod]
        public async Task ManagedRotationRetainsOutstandingResultsAsync()
        {
            // Arrange
            var provider = new FicBindingCertificates();
            var now = DateTimeOffset.UtcNow;
            var options = new PoPOptions { ManagedKeyAlgorithm = "ES256" };
            var first = provider.Resolve(options, now);

            // Act
            var renewed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => provider.Resolve(options, now.AddDays(6))))).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(renewed.All(cert => ReferenceEquals(renewed[0], cert)));
            CollectionAssert.AreNotEqual(first.GetPublicKey(), renewed[0].GetPublicKey());
            using var original = first.GetECDsaPrivateKey();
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
                .WithMtlsProofOfPossession(PoPOptions.FromKey(key))
                .WithAttributes("{\"test\":\"value\"}")
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("{\"test\":\"value\"}", handler.ActualRequestPostData["attributes"]);
            using var publicKey = result.BindingCertificate.GetECDsaPublicKey();
            CollectionAssert.AreEqual(key.ExportSubjectPublicKeyInfo(), publicKey.ExportSubjectPublicKeyInfo());
            Assert.IsTrue(publicKey.VerifyData("test"u8, key.SignData("test"u8, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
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
                .WithMtlsProofOfPossession(new PoPOptions { ManagedKeyAlgorithm = "ES256" })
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
                .WithMtlsProofOfPossession(new PoPOptions { ManagedKeyAlgorithm = "ES256" })
                .ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.InvalidClientAssertion, ex.ErrorCode);
            Assert.IsFalse(ex.ToString().Contains(assertion, StringComparison.Ordinal));
        }

        [TestMethod]
        public void CannotReplaceInvalidCallerMaterialWithManagedKey()
        {
            // Arrange
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256);
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now, now.AddDays(2));
            using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
            var provider = new FicBindingCertificates();
            var options = new PoPOptions { BindingCertificate = certificate };

            // Act & Assert
            Assert.Throws<MsalClientException>(() => provider.Resolve(options, now.AddDays(2)));
            Assert.Throws<MsalClientException>(() => provider.Resolve(options, now.AddHours(-1)));
            Assert.Throws<MsalClientException>(() => provider.Resolve(new PoPOptions { BindingCertificate = publicOnly }, now));
            Assert.Throws<ArgumentException>(() => provider.Resolve(new PoPOptions { ManagedKeyAlgorithm = "unknown" }, now));
            options.ManagedKeyAlgorithm = "ES256";
            Assert.Throws<ArgumentException>(() => provider.Resolve(options, now));
        }

        [TestMethod]
        [DataRow("Bearer", "3600", MsalError.TokenTypeMismatch)]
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
#pragma warning restore SYSLIB5006
}
#endif
