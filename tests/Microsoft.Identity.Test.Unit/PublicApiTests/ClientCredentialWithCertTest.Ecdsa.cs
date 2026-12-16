// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if !ANDROID && !iOS
using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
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
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
    [DeploymentItem("Resources/ecdsa-signature-fixtures.json")]
    public partial class ConfidentialClientWithCertTests
    {
        private static HashAlgorithmName EcHash(int bits) =>
            bits == 256 ? HashAlgorithmName.SHA256 : bits == 384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA512;

        private static HashAlgorithm CreateHasher(HashAlgorithmName hash) =>
            hash == HashAlgorithmName.SHA256 ? SHA256.Create() : hash == HashAlgorithmName.SHA384 ? SHA384.Create() : SHA512.Create();

        private static X509Certificate2 CreateEcdsaCertificate(int bits)
        {
            using var key = ECDsa.Create(ECCurve.CreateFromFriendlyName("nistP" + bits));
            var request = new CertificateRequest("CN=MSAL ECDSA test", key, EcHash(bits));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        private static JwtSecurityToken VerifyApplicationAssertion(string assertion, X509Certificate2 certificate, int bits, bool sendX5C, bool sha2 = true)
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(assertion);
            string[] parts = assertion.Split('.');
            byte[] data = Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]);
            byte[] signature = Base64UrlHelpers.DecodeBytes(parts[2]);
            Assert.AreEqual(bits == 0 ? (sha2 ? "PS256" : "RS256") : "ES" + (bits == 521 ? 512 : bits), jwt.Header.Alg);
            Assert.AreEqual("JWT", jwt.Header.Typ);
            sha2 = bits != 0 || sha2;
            using var thumbprintHasher = SHA256.Create();
            Assert.AreEqual(Base64UrlHelpers.Encode(sha2 ? thumbprintHasher.ComputeHash(certificate.RawData) : certificate.GetCertHash()),
                jwt.Header[sha2 ? "x5t#S256" : "x5t"]);
            Assert.IsFalse(jwt.Header.ContainsKey(sha2 ? "x5t" : "x5t#S256"));
            Assert.AreEqual(sendX5C, jwt.Header.ContainsKey("x5c"));
            if (sendX5C)
            {
                Assert.AreEqual(Convert.ToBase64String(certificate.RawData), jwt.Header["x5c"]);
            }
            if (bits == 0)
            {
                using var rsa = certificate.GetRSAPublicKey();
                Assert.IsTrue(rsa.VerifyData(data, signature, HashAlgorithmName.SHA256,
                    sha2 ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1));
            }
            else
            {
                Assert.HasCount(2 * ((bits + 7) / 8), signature);
                using var publicKey = certificate.GetECDsaPublicKey();
                using var hash = CreateHasher(EcHash(bits));
                Assert.IsTrue(publicKey.VerifyHash(hash.ComputeHash(data), signature));
                data[0] ^= 1;
                Assert.IsFalse(publicKey.VerifyHash(hash.ComputeHash(data), signature), "The complete header.payload must be authenticated.");
            }
            return jwt;
        }

        [TestMethod]
        [DataRow(256, false)]
        [DataRow(256, true)]
        [DataRow(384, false)]
        [DataRow(384, true)]
        [DataRow(521, false)]
        [DataRow(521, true)]
        public async Task Ecdsa_ExistingCertificateOverloadsAsync(int bits, bool sendX5C)
        {
            using var certificate = CreateEcdsaCertificate(bits);
            foreach (string overload in new[] { "default", "bool", "options", "callback" })
            {
                // Arrange
                using var harness = CreateTestHarness();
                int calls = 0;
                int completions = 0;
                var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithAuthority(TestConstants.AuthorityTenant).WithInstanceDiscovery(false)
                    .WithHttpManager(harness.HttpManager)
                    .OnCompletion((_, result) =>
                    {
                        completions++;
                        Assert.AreSame(certificate, result.ClientCertificate);
                        Assert.IsTrue(result.ClientCertificate.HasPrivateKey);
                        return Task.CompletedTask;
                    });
                switch (overload)
                {
                    case "default":
                        builder.WithCertificate(certificate);
                        break;
                    case "bool":
                        builder.WithCertificate(certificate, sendX5C);
                        break;
                    case "options":
                        builder.WithCertificate(certificate, new CertificateOptions { SendX5C = sendX5C });
                        break;
                    default:
                        builder.WithCertificate(_ => { calls++; return Task.FromResult(certificate); },
                            new CertificateOptions { SendX5C = sendX5C });
                        break;
                }
                var app = builder.BuildConcrete();
                var handler = CreateTokenResponseHttpHandler(true);
                handler.AdditionalRequestValidation = request =>
                {
                    var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
                    var jwt = VerifyApplicationAssertion(form["client_assertion"], certificate, bits, overload != "default" && sendX5C);
                    Assert.AreEqual(TestConstants.ClientId, jwt.Issuer);
                    Assert.AreEqual(TestConstants.ClientId, jwt.Subject);
                    Assert.AreEqual(request.RequestUri.AbsoluteUri, jwt.Audiences.Single());
                    Assert.AreEqual(JsonWebToken.JwtToAadLifetimeInSeconds, (jwt.ValidTo - jwt.ValidFrom).TotalSeconds);
                };
                harness.HttpManager.AddMockHandler(handler);

                // Act / Assert
                await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
                var cached = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(Client.TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(overload == "callback" ? 1 : 0, calls);
                Assert.AreEqual(1, completions, "Cache hits do not complete a network attempt.");
                Assert.IsTrue(certificate.HasPrivateKey, "MSAL must not dispose a caller-owned certificate.");
            }
        }

        [TestMethod]
        [DataRow("client")]
        [DataRow("obo")]
        [DataRow("code")]
        [DataRow("refresh")]
        [DataRow("silent")]
        public async Task Ecdsa_SharedCertificatePathAcrossGrantsAsync(string grant)
        {
            // Arrange
            using var certificate = CreateEcdsaCertificate(256);
            using var harness = CreateTestHarness();
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant).WithInstanceDiscovery(false)
                .WithRedirectUri(TestConstants.RedirectUri).WithHttpManager(harness.HttpManager)
                .WithCertificate(certificate, true).BuildConcrete();
            var handler = CreateTokenResponseHttpHandler(grant == "client");
            handler.AdditionalRequestValidation = request =>
            {
                var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
                VerifyApplicationAssertion(form["client_assertion"], certificate, 256, true);
                if (grant == "obo")
                {
                    Assert.AreEqual(TestConstants.DefaultAccessToken, form["assertion"]);
                }
            };
            harness.HttpManager.AddMockHandler(handler);

            // Act / Assert
            AuthenticationResult result;
            switch (grant)
            {
                case "obo":
                    result = await app.AcquireTokenOnBehalfOf(TestConstants.s_scope, new UserAssertion(TestConstants.DefaultAccessToken)).ExecuteAsync().ConfigureAwait(false);
                    break;
                case "code":
                    result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode).ExecuteAsync().ConfigureAwait(false);
                    break;
                case "refresh":
                    result = await ((IByRefreshToken)app).AcquireTokenByRefreshToken(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode).ExecuteAsync().ConfigureAwait(false);
                    break;
                case "silent":
                    result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode).ExecuteAsync().ConfigureAwait(false);
                    var refreshHandler = CreateTokenResponseHttpHandler(false);
                    refreshHandler.AdditionalRequestValidation = handler.AdditionalRequestValidation;
                    harness.HttpManager.AddMockHandler(refreshHandler);
                    result = await app.AcquireTokenSilent(TestConstants.s_scope, result.Account).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
                    break;
                default:
                    result = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
                    break;
            }
            Assert.IsNotNull(result.AccessToken);
        }

        [TestMethod]
        [DataRow(256)]
        [DataRow(384)]
        [DataRow(521)]
        public void Ecdsa_PfxCredentialUsesExistingSigningPath(int bits)
        {
            // Arrange
            using var generated = CreateEcdsaCertificate(bits);
            using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),
                string.Empty, X509KeyStorageFlags.EphemeralKeySet);
            var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, TestConstants.AuthorityTenant);

            // Act / Assert
            VerifyApplicationAssertion(jwt.Sign(certificate, false, true), certificate, bits, false);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Ecdsa_ClientClaimsAndBearerOverMtlsAsync(bool bearerOverMtls)
        {
            // Arrange
            using var certificate = CreateEcdsaCertificate(384);
            using var harness = CreateTestHarness();
            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant).WithInstanceDiscovery(false).WithHttpManager(harness.HttpManager);
            if (bearerOverMtls)
            {
                builder.WithCertificate(certificate, new CertificateOptions { SendCertificateOverMtls = true });
            }
            else
            {
#pragma warning disable CS0618
                builder.WithClientClaims(certificate, new Dictionary<string, string> { ["app_claim"] = "preserved" });
#pragma warning restore CS0618
            }
            var app = builder.BuildConcrete();
            var handler = CreateTokenResponseHttpHandler(true);
            if (bearerOverMtls)
            { handler.ExpectedMtlsBindingCertificate = certificate; }
            handler.AdditionalRequestValidation = request =>
            {
                var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
                var jwt = VerifyApplicationAssertion(form["client_assertion"], certificate, 384, bearerOverMtls);
                Assert.AreEqual("preserved", jwt.Payload[bearerOverMtls ? "request_claim" : "app_claim"]);
            };
            harness.HttpManager.AddMockHandler(handler);

            // Act / Assert
            var acquisition = app.AcquireTokenForClient(TestConstants.s_scope);
            if (bearerOverMtls)
            { acquisition.WithExtraClientAssertionClaims("{\"request_claim\":\"preserved\"}"); }
            var result = await acquisition.ExecuteAsync().ConfigureAwait(false);
            Assert.IsNotNull(result.AccessToken);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Ecdsa_IssuerAlgorithmDoesNotSelectAssertionAlgorithm(bool rsaSubject)
        {
            // Arrange
            using var rsa = RSA.Create(2048);
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = rsaSubject
                ? new CertificateRequest("CN=RSA subject", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : new CertificateRequest("CN=EC subject", ec, HashAlgorithmName.SHA256);
            using var issued = request.Create(new X500DistinguishedName("CN=Different issuer algorithm"),
                rsaSubject ? X509SignatureGenerator.CreateForECDsa(ec) : X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), new byte[] { 1, 2, 3 });
            using var certificate = rsaSubject ? issued.CopyWithPrivateKey(rsa) : issued.CopyWithPrivateKey(ec);
            var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, TestConstants.AuthorityTenant);

            // Act / Assert
            foreach (bool sha2 in new[] { false, true })
            {
                string assertion = jwt.Sign(certificate, true, sha2);
                VerifyApplicationAssertion(assertion, certificate, rsaSubject ? 0 : 256, true, sha2);
            }
        }

        [TestMethod]
        public void Ecdsa_RejectsUnsupportedCurveAndEcdhOnlyCertificate()
        {
            // Arrange
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=EC parameter tests", key, HashAlgorithmName.SHA256);
            // Reject brainpoolP256r1 metadata without requiring support for that curve in the native provider.
            var unsupportedPublicKey = new PublicKey(new Oid("1.2.840.10045.2.1"),
                new AsnEncodedData(new byte[] { 0x06, 0x09, 0x2B, 0x24, 0x03, 0x03, 0x02, 0x08, 0x01, 0x01, 0x07 }),
                request.PublicKey.EncodedKeyValue);
            var unsupportedRequest = new CertificateRequest(request.SubjectName, unsupportedPublicKey, HashAlgorithmName.SHA256);
            using var unsupported = unsupportedRequest.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), new byte[] { 1 });
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyAgreement, true));
            using var ecdhOnly = request.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), new byte[] { 2 });
            var rsaSpy = new RsaSigningSpy();
            var jwt = new JsonWebToken(rsaSpy, TestConstants.ClientId, TestConstants.AuthorityTenant);

            // Act / Assert
            var curveError = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(unsupported, false, true));
            Assert.AreEqual(MsalError.InvalidClientAssertion, curveError.ErrorCode);
            StringAssert.Contains(curveError.Message, "P-256, P-384, P-521 and secp256k1");
            var usageError = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(ecdhOnly, false, true));
            Assert.AreEqual(MsalError.InvalidClientAssertion, usageError.ErrorCode);
            StringAssert.Contains(usageError.Message, "ECDH-only");
            Assert.AreEqual(0, rsaSpy.Calls);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Ecdsa_RejectsImplicitAndExplicitCurveParameters(bool explicitParameters)
        {
            // Arrange
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=EC parameter test", key, HashAlgorithmName.SHA256);
            var parameters = new AsnWriter(AsnEncodingRules.DER);
            if (explicitParameters)
            {
                ECCurve curve = key.ExportExplicitParameters(false).Curve;
                parameters.PushSequence();
                parameters.WriteInteger(1);
                parameters.PushSequence();
                parameters.WriteObjectIdentifier("1.2.840.10045.1.1");
                parameters.WriteIntegerUnsigned(curve.Prime);
                parameters.PopSequence();
                parameters.PushSequence();
                parameters.WriteOctetString(curve.A);
                parameters.WriteOctetString(curve.B);
                parameters.PopSequence();
                parameters.WriteOctetString(new byte[] { 4 }.Concat(curve.G.X).Concat(curve.G.Y).ToArray());
                parameters.WriteIntegerUnsigned(curve.Order);
                parameters.WriteIntegerUnsigned(curve.Cofactor);
                parameters.PopSequence();
            }
            else
            {
                parameters.WriteNull();
            }
            var publicKey = new PublicKey(new Oid("1.2.840.10045.2.1"),
                new AsnEncodedData(parameters.Encode()), request.PublicKey.EncodedKeyValue);
            var parameterRequest = new CertificateRequest(request.SubjectName, publicKey, HashAlgorithmName.SHA256);
            using var certificate = parameterRequest.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), new byte[] { 3 });
            var jwt = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, TestConstants.AuthorityTenant);

            // Act / Assert
            var error = Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(certificate, false, true));
            Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
            Assert.IsInstanceOfType<AsnContentException>(error.InnerException);
        }

        [TestMethod]
        public async Task Ecdsa_PublicOnlyCallbackFailsBeforeTokenPostAsync()
        {
            // Arrange
            using var certificate = CreateEcdsaCertificate(256);
            using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
            using var harness = CreateTestHarness();
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant).WithInstanceDiscovery(false)
                .WithHttpManager(harness.HttpManager)
                .WithCertificate(_ => Task.FromResult(publicOnly), new CertificateOptions()).Build();

            // Act / Assert: no token handler is queued; attempting a POST would fail this test.
            var error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);
            Assert.AreEqual(MsalError.CertWithoutPrivateKey, error.ErrorCode);
            var rsaSpy = new RsaSigningSpy();
            var jwt = new JsonWebToken(rsaSpy, TestConstants.ClientId, TestConstants.AuthorityTenant);
            Assert.AreEqual(MsalError.CertWithoutPrivateKey,
                Assert.ThrowsExactly<MsalClientException>(() => jwt.Sign(publicOnly, false, true)).ErrorCode);
            Assert.AreEqual(0, rsaSpy.Calls);
        }

        [TestMethod]
        public async Task Ecdsa_ExternalClientAssertionIsUnchangedAsync()
        {
            // Arrange
            using var certificate = CreateEcdsaCertificate(521);
            using var harness = CreateTestHarness();
            string supplied = new JsonWebToken(new CommonCryptographyManager(), TestConstants.ClientId, TestConstants.AuthorityTenant)
                .Sign(certificate, false, true);
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityTenant).WithInstanceDiscovery(false)
                .WithHttpManager(harness.HttpManager)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(supplied)).Build();
            var handler = CreateTokenResponseHttpHandler(true);
            handler.AdditionalRequestValidation = request =>
            {
                var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
                Assert.AreEqual(supplied, form["client_assertion"]);
            };
            harness.HttpManager.AddMockHandler(handler);

            // Act / Assert
            await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        public void Ecdsa_NonExportableCngKeyAndCallerLifetime()
        {
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                Assert.Inconclusive("Non-exportable Windows CNG key coverage requires Windows.");
            }
            // Arrange
            string name = "msal-assertion-ec-" + Guid.NewGuid().ToString("N");
            using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Signing
            });
            try
            {
                using var ec = new ECDsaCng(key);
                var request = new CertificateRequest("CN=Non-exportable EC", ec, HashAlgorithmName.SHA256);
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                var rsaSpy = new RsaSigningSpy();
                var jwt = new JsonWebToken(rsaSpy, TestConstants.ClientId, TestConstants.AuthorityTenant);

                // Act / Assert
                VerifyApplicationAssertion(jwt.Sign(certificate, true, true), certificate, 256, true);
                VerifyApplicationAssertion(jwt.Sign(certificate, false, true), certificate, 256, false);
                using var stillUsable = certificate.GetECDsaPrivateKey();
                Assert.Throws<CryptographicException>(() => stillUsable.ExportParameters(true));
                Assert.AreEqual(0, rsaSpy.Calls);
                using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
                Assert.AreEqual(MsalError.CertWithoutPrivateKey,
                    Assert.ThrowsExactly<MsalClientException>(() =>
                        ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId).WithCertificate(publicOnly)).ErrorCode);
            }
            finally { key.Delete(); }
        }

        [TestMethod]
        public void Ecdsa_FixedWidthLeadingZeroesAndProviderFailures()
        {
            // Arrange: fixtures contain only public certificates and signatures, never private keys.
            using var fixtures = JsonDocument.Parse(File.ReadAllText(ResourceHelper.GetTestResourceRelativePath("ecdsa-signature-fixtures.json")));
            foreach (var fixture in fixtures.RootElement.EnumerateArray())
            {
                int bits = fixture.GetProperty("Bits").GetInt32();
                using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(fixture.GetProperty("Certificate").GetString()));
                byte[] expected = Convert.FromBase64String(fixture.GetProperty("Signature").GetString());
                string message = fixture.GetProperty("Message").GetString();
                Assert.IsTrue(expected[0] == 0 || expected[expected.Length / 2] == 0);
                int signatureSize = 2 * ((bits + 7) / 8);
                using var key = new FixedSignatureEcdsa(expected, bits);
                using var publicKey = certificate.GetECDsaPublicKey();

                // Act / Assert
                byte[] signature = CommonCryptographyManager.SignWithEcdsa(key, message, EcHash(bits), signatureSize);
                CollectionAssert.AreEqual(expected, signature);
                Assert.IsTrue(publicKey.VerifyData(Encoding.UTF8.GetBytes(message), signature, EcHash(bits)));
                Assert.IsFalse(publicKey.VerifyData(Encoding.UTF8.GetBytes(message + "changed"), signature, EcHash(bits)));
                foreach (var invalid in new[] { expected.Skip(1).ToArray(), null })
                {
                    using var invalidKey = new FixedSignatureEcdsa(invalid, bits);
                    Assert.ThrowsExactly<CryptographicException>(() =>
                        CommonCryptographyManager.SignWithEcdsa(invalidKey, message, EcHash(bits), signatureSize));
                }
            }
        }

        private sealed class RsaSigningSpy : CommonCryptographyManager
        {
            internal int Calls { get; private set; }
            public override byte[] SignWithRsa(string message, X509Certificate2 certificate, RSASignaturePadding padding)
            {
                Calls++;
                throw new CryptographicException("An ECDSA assertion must not use the RSA signer.");
            }
        }

        private sealed class FixedSignatureEcdsa : ECDsa
        {
            private readonly byte[] _signature;
            internal FixedSignatureEcdsa(byte[] signature, int bits) { _signature = signature; KeySizeValue = bits; }
            public override byte[] SignHash(byte[] hash) =>
                _signature is null ? throw new CryptographicException("Test provider signing failure.") : (byte[])_signature.Clone();
            public override bool VerifyHash(byte[] hash, byte[] signature) => throw new NotSupportedException();
            protected override byte[] HashData(byte[] data, int offset, int count, HashAlgorithmName hashAlgorithm)
            {
                using var hash = CreateHasher(hashAlgorithm);
                return hash.ComputeHash(data, offset, count);
            }
            protected override byte[] HashData(Stream data, HashAlgorithmName hashAlgorithm)
            {
                using var hash = CreateHasher(hashAlgorithm);
                return hash.ComputeHash(data);
            }
        }
    }
}
#endif
