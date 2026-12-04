// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.KeySigning;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.KeySigning
{
    [TestClass]
    public class CertificateRegistrationTests
    {
        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        public async Task StaticCertificate_RejectsDifferentLeafBeforeSigning_AndReleases(bool rotate, bool sameKey)
        {
            // Arrange
            using (RSA first = TestCredentials.CreateRsa())
            using (RSA second = TestCredentials.CreateRsa())
            using (var certificate = TestCredentials.CreateCertificate(first))
            using (var other = TestCredentials.CreateCertificate(sameKey ? first : second))
            using (var transport = new ControlledTransport())
            {
                int resolutions = 0;
                int signatures = 0;
                int releases = 0;
                var app = transport.Builder().WithCertificate(certificate, signingProvider: _ =>
                {
                    bool useFirst = rotate && Interlocked.Increment(ref resolutions) == 1;
                    return Task.FromResult(new ClientAssertionSigningCredential("PS256",
                        (useFirst ? certificate : other).RawData, useFirst ? "v1" : "v2", (input, token) =>
                        {
                            Interlocked.Increment(ref signatures);
                            return Task.FromResult((useFirst ? first : sameKey ? first : second)
                                .SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                        }, () => Interlocked.Increment(ref releases)));
                }).Build();

                // Act
                if (rotate)
                {
                    await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);
                }
                MsalClientException error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                    app.AcquireTokenForClient(ControlledTransport.Scopes).WithForceRefresh(true).ExecuteAsync()).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(rotate ? 1 : 0, signatures);
                Assert.AreEqual(rotate ? 2 : 1, releases);
                Assert.HasCount(rotate ? 1 : 0, transport.Bodies);
                StringAssert.Contains(error.Message, "different certificate");
            }
        }

        [TestMethod]
        public async Task StaticCertificate_CapturesPublicDer_NotTheCertificateObjectLifetime()
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa())
            using (var issued = TestCredentials.CreateCertificate(key))
            using (var transport = new ControlledTransport())
            {
                var builder = transport.Builder();
                using (var publicOnly = TestCredentials.PublicOnly(issued))
                {
                    Assert.IsFalse(publicOnly.HasPrivateKey);
                    builder.WithCertificate(publicOnly, signingProvider:
                        KeySigningProviders.ForRsa(publicOnly, key, "PS256", "v1"));
                    byte[] copy = publicOnly.RawData;
                    copy[0] ^= 1;
                }

                // Act
                await builder.Build().AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                TestCredentials.VerifyHeader(transport.Assertions.Single(), issued, "PS256", false);
                Assert.IsTrue(key.VerifyData(TestCredentials.Input(transport.Assertions.Single()),
                    TestCredentials.Signature(transport.Assertions.Single()), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RejectedRegistration_DoesNotChangeExistingCredentialOrOptions(bool dynamic)
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa())
            using (var certificate = TestCredentials.CreateCertificate(key))
            using (var transport = new ControlledTransport())
            {
                var builder = transport.Builder().WithCertificate(certificate,
                    new CertificateOptions { SendX5C = true, AssociateTokensWithCertificate = true });
                Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> unused = _ =>
                    throw new AssertFailedException("Rejected providers must not be resolved.");
                var unsupported = new[]
                {
                    new CertificateOptions { AssociateTokensWithCertificate = true },
                    new CertificateOptions { SendCertificateOverMtls = true }
                };

                // Act
                foreach (var options in unsupported)
                {
                    Assert.ThrowsExactly<ArgumentException>(() => dynamic
                        ? builder.WithCertificate(certificateOptions: options, signingProvider: unused)
                        : builder.WithCertificate(certificate, signingProvider: unused, certificateOptions: options));
                }
                Assert.ThrowsExactly<ArgumentNullException>(() => builder.WithCertificate(certificate, signingProvider: null));
                Assert.ThrowsExactly<ArgumentNullException>(() => builder.WithCertificate(
                    certificateOptions: null, signingProvider: null));
                Assert.ThrowsExactly<ArgumentNullException>(() => builder.WithCertificate(
                    (X509Certificate2)null, signingProvider: unused));
                await builder.Build().AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert: the legacy scalar x5c and key prove the rejected calls did not alter registration.
                using (var header = System.Text.Json.JsonDocument.Parse(TestCredentials.Decode(transport.Assertions.Single().Split('.')[0])))
                {
                    Assert.AreEqual(System.Text.Json.JsonValueKind.String, header.RootElement.GetProperty("x5c").ValueKind);
                }
                Assert.IsTrue(key.VerifyData(TestCredentials.Input(transport.Assertions.Single()),
                    TestCredentials.Signature(transport.Assertions.Single()), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Replacement_ClearsOldPinAndOptions(bool finishWithStatic)
        {
            // Arrange
            using (RSA first = TestCredentials.CreateRsa())
            using (RSA second = TestCredentials.CreateRsa())
            using (var cert1 = TestCredentials.CreateCertificate(first))
            using (var cert2 = TestCredentials.CreateCertificate(second))
            using (var transport = new ControlledTransport())
            {
                var oldProvider = KeySigningProviders.ForRsa(cert1, first, "PS256", "v1");
                var provider = KeySigningProviders.ForRsa(cert2, second, "PS256", "v2");
                var builder = transport.Builder().WithCertificate(cert1,
                    new CertificateOptions { SendX5C = true, AssociateTokensWithCertificate = true });
                if (finishWithStatic)
                {
                    builder.WithCertificate(certificateOptions: new CertificateOptions { SendX5C = true }, signingProvider: oldProvider)
                        .WithCertificate(cert2, signingProvider: provider);
                }
                else
                {
                    builder.WithCertificate(cert1, signingProvider: oldProvider, certificateOptions: new CertificateOptions { SendX5C = true })
                        .WithCertificate(certificateOptions: null, signingProvider: provider);
                }

                // Act
                var app = builder.Build();
                byte[] savedCache = null;
                app.AppTokenCache.SetAfterAccess(args =>
                {
                    if (args.HasStateChanged)
                    {
                        savedCache = args.TokenCache.SerializeMsalV3();
                    }
                });
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.IsNotNull(savedCache);
                using (var cache = System.Text.Json.JsonDocument.Parse(savedCache))
                {
                    var token = cache.RootElement.GetProperty("AccessToken").EnumerateObject().Single().Value;
                    Assert.DoesNotContain("\"cert_sn\"", token.GetRawText(), StringComparison.Ordinal);
                }
                await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);
                Assert.HasCount(1, transport.Bodies);
                TestCredentials.VerifyHeader(transport.Assertions.Single(), cert2, "PS256", false);
                Assert.IsTrue(second.VerifyData(TestCredentials.Input(transport.Assertions.Single()),
                    TestCredentials.Signature(transport.Assertions.Single()), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            }
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public void SigningAndApplicationTokenProviders_CannotBeCombined(bool dynamic, bool tokenProviderFirst)
        {
            // Arrange
            using (RSA key = TestCredentials.CreateRsa())
            using (var certificate = TestCredentials.CreateCertificate(key))
            using (var transport = new ControlledTransport())
            {
                var builder = transport.Builder();
                var provider = KeySigningProviders.ForRsa(certificate, key, "PS256", "v");
                if (tokenProviderFirst)
                { builder.WithAppTokenProvider(_ => throw new AssertFailedException()); }

                // Act
                if (dynamic)
                { builder.WithCertificate(certificateOptions: null, signingProvider: provider); }
                else
                { builder.WithCertificate(certificate, signingProvider: provider); }
                if (!tokenProviderFirst)
                { builder.WithAppTokenProvider(_ => throw new AssertFailedException()); }

                // Assert
                Assert.ThrowsExactly<MsalClientException>(() => builder.Build());
            }
        }
    }
}
