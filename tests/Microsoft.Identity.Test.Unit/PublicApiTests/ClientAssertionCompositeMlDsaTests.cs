// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
#pragma warning disable SYSLIB5006 // Test native composite keys without exposing them through MSAL's API.
    [TestClass]
    [TestCategory("MlDsaProvider")]
    [TestCategory("WindowsOnly")]
    public class ClientAssertionCompositeMlDsaTests : TestBase
    {
        [TestInitialize]
        public void RequireCompositeSupport()
        {
            if (!CompositeMLDsa.IsSupported || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (Environment.GetEnvironmentVariable("MSAL_REQUIRE_NATIVE_MLDSA") == "1")
                {
                    Assert.Fail("This validation requires Windows with composite CNG support.");
                }
                Assert.Inconclusive("Composite certificate signing requires a supported platform certificate provider.");
            }
        }

        [TestMethod]
        [DataRow(44, 256, false, false)]
        [DataRow(44, 256, true, true)]
        [DataRow(65, 256, false, true)]
        [DataRow(65, 256, true, false)]
        [DataRow(65, 384, false, false)]
        [DataRow(65, 384, true, false)]
        [DataRow(65, 384, false, true)]
        [DataRow(65, 384, true, true)]
        [DataRow(87, 384, false, false)]
        [DataRow(87, 384, true, true)]
        public async Task WithCertificateSignsWithNonExportableKeyAndCachesAsync(
            int strength, int curveBits, bool sendX5C, bool dynamicCertificate)
        {
            // Arrange
            using var harness = CreateTestHarness();
            using var fixture = new CompositeCertificateFixture(strength,
                persisted: strength == 44 && !dynamicCertificate, curveBits: curveBits);
            using X509Certificate2 certificate = fixture.CreateCertificate();
            using CompositeMLDsa verifier = CompositeMLDsa.ImportSubjectPublicKeyInfo(fixture.Key.ExportSubjectPublicKeyInfo());
            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityUtidTenant).WithInstanceDiscovery(false)
                .WithHttpManager(harness.HttpManager);
            int certificateCalls = 0;
            if (dynamicCertificate)
            {
                builder.WithCertificate(_ =>
                {
                    certificateCalls++;
                    return Task.FromResult(certificate);
                }, new CertificateOptions { SendX5C = sendX5C });
            }
            else if (sendX5C)
            {
                builder.WithCertificate(certificate, true);
            }
            else
            {
                builder.WithCertificate(certificate);
            }
            var app = builder.Build();
            int posts = 0;
            harness.HttpManager.AddMockHandler(TokenResponseHandler(request =>
            {
                posts++;
                VerifyAssertion(request, certificate, verifier, strength, sendX5C, curveBits);
            }));

            // Act
            AuthenticationResult acquired = await app.AcquireTokenForClient(TestConstants.s_scope)
                .ExecuteAsync().ConfigureAwait(false);
            AuthenticationResult cached = await app.AcquireTokenForClient(TestConstants.s_scope)
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, acquired.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(certificate.ComputeSha256Thumbprint(), acquired.CertificateThumbprint256);
            Assert.AreEqual(1, posts);
            Assert.AreEqual(dynamicCertificate ? 1 : 0, certificateCalls);
            Assert.IsTrue(certificate.HasPrivateKey);
            Assert.ThrowsExactly<CryptographicException>(() => fixture.ExportNativePrivateKey());

            // Signing again must not use a disposed borrowed key or close the caller's key.
            harness.HttpManager.AddMockHandler(TokenResponseHandler(request =>
                VerifyAssertion(request, certificate, verifier, strength, sendX5C, curveBits)));
            await app.AcquireTokenForClient(TestConstants.s_scope).WithForceRefresh(true)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.IsTrue(certificate.HasPrivateKey);
        }

        [TestMethod]
        [DataRow(44, 256)]
        [DataRow(65, 384)]
        public async Task DynamicCertificateRotatesBothCertificateAndKeyAsync(int firstStrength, int secondCurveBits)
        {
            // Arrange
            using var harness = CreateTestHarness();
            using var first = new CompositeCertificateFixture(firstStrength);
            using var second = new CompositeCertificateFixture(65, curveBits: secondCurveBits);
            using X509Certificate2 firstCertificate = first.CreateCertificate();
            using X509Certificate2 secondCertificate = second.CreateCertificate();
            X509Certificate2 current = firstCertificate;
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityUtidTenant).WithInstanceDiscovery(false)
                .WithHttpManager(harness.HttpManager)
                .WithCertificate(_ => Task.FromResult(current), new CertificateOptions()).Build();
            harness.HttpManager.AddMockHandler(TokenResponseHandler(request =>
                VerifyAssertion(request, firstCertificate, first.Key, firstStrength, false)));

            // Act / Assert
            await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
            current = secondCertificate;
            harness.HttpManager.AddMockHandler(TokenResponseHandler(request =>
                VerifyAssertion(request, secondCertificate, second.Key, 65, false, secondCurveBits)));
            AuthenticationResult result = await app.AcquireTokenForClient(TestConstants.s_scope)
                .WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(secondCertificate.ComputeSha256Thumbprint(), result.CertificateThumbprint256);
        }

        [TestMethod]
        public async Task RejectedCompositeAssertionDoesNotFallBackOrPopulateCacheAsync()
        {
            // Arrange
            using var harness = CreateTestHarness();
            using var fixture = new CompositeCertificateFixture(65, curveBits: 384);
            using X509Certificate2 certificate = fixture.CreateCertificate();
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityUtidTenant).WithInstanceDiscovery(false)
                .WithHttpManager(harness.HttpManager).WithCertificate(certificate).Build();
            void Verify(HttpRequestMessage request) =>
                VerifyAssertion(request, certificate, fixture.Key, 65, false, 384);
            harness.HttpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedMethod = HttpMethod.Post,
                ResponseMessage = MockHelpers.CreateInvalidClientResponseMessage(),
                AdditionalRequestValidation = Verify
            });
            harness.HttpManager.AddMockHandler(TokenResponseHandler(Verify));

            // Act
            var error = await Assert.ThrowsAsync<MsalServiceException>(() =>
                app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("invalid_client", error.ErrorCode);
            Assert.AreEqual(1, harness.HttpManager.QueueSize);
            var retry = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.IdentityProvider, retry.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(certificate.ComputeSha256Thumbprint(), retry.CertificateThumbprint256);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task EveryPublicKeyComponentMustMatchBeforeHttpAsync(bool replaceMlDsaComponent)
        {
            // Arrange
            using var fixture = new CompositeCertificateFixture(44);
            using var other = new CompositeCertificateFixture(44);
            byte[] publicKey = fixture.Key.ExportCompositeMLDsaPublicKey();
            byte[] replacement = other.Key.ExportCompositeMLDsaPublicKey();
            const int MlDsa44PublicKeyLength = 1312;
            int offset = replaceMlDsaComponent ? 0 : MlDsa44PublicKeyLength;
            int length = replaceMlDsaComponent ? MlDsa44PublicKeyLength : publicKey.Length - MlDsa44PublicKeyLength;
            Array.Copy(replacement, offset, publicKey, offset, length);
            using X509Certificate2 certificate = fixture.CreateCertificate(publicKey);

            // Act / Assert
            await AssertInvalidBeforeHttpAsync(certificate).ConfigureAwait(false);
        }

        [TestMethod]
        [DataRow(true, X509KeyUsageFlags.DigitalSignature)]
        [DataRow(false, X509KeyUsageFlags.KeyAgreement)]
        [DataRow(false, X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement)]
        public async Task InvalidParametersOrKeyUsageFailBeforeHttpAsync(bool nullParameters, X509KeyUsageFlags usage)
        {
            // Arrange
            using var fixture = new CompositeCertificateFixture(44);
            using X509Certificate2 certificate = fixture.CreateCertificate(
                parameters: nullParameters ? new byte[] { 5, 0 } : null, usage: usage);

            // Act / Assert
            await AssertInvalidBeforeHttpAsync(certificate).ConfigureAwait(false);
        }

        private async Task AssertInvalidBeforeHttpAsync(X509Certificate2 certificate)
        {
            using var harness = CreateTestHarness();
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityUtidTenant).WithInstanceDiscovery(false)
                .WithHttpManager(harness.HttpManager).WithCertificate(certificate).Build();
            int posts = 0;
            harness.HttpManager.AddMockHandler(TokenResponseHandler(_ => posts++));
            MsalClientException error = await Assert.ThrowsExactlyAsync<MsalClientException>(() =>
                app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync()).ConfigureAwait(false);
            Assert.AreEqual(MsalError.InvalidClientAssertion, error.ErrorCode);
            Assert.AreEqual(0, posts);
            Assert.AreEqual(1, harness.HttpManager.QueueSize);
            harness.HttpManager.ClearQueue();
        }

        private static void VerifyAssertion(HttpRequestMessage request, X509Certificate2 certificate,
            CompositeMLDsa verifier, int strength, bool sendX5C, int? curveBits = null)
        {
            var form = CoreHelpers.ParseKeyValueList(request.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '&', true, null);
            Assert.AreEqual(OAuth2AssertionType.JwtBearer, form[OAuth2Parameter.ClientAssertionType]);
            string assertion = form[OAuth2Parameter.ClientAssertion];
            var jwt = new JwtSecurityToken(assertion);
            Assert.AreEqual("ML-DSA-" + strength + "-ES" + (curveBits ?? (strength == 87 ? 384 : 256)), jwt.Header.Alg);
            Assert.AreEqual(TestConstants.ClientId, jwt.Issuer);
            Assert.AreEqual(TestConstants.ClientId, jwt.Subject);
            Assert.AreEqual(request.RequestUri.GetLeftPart(UriPartial.Path), jwt.Payload["aud"]);
            Assert.IsFalse(jwt.Header.ContainsKey("x5t"));
            using (SHA256 sha = SHA256.Create())
            {
                Assert.AreEqual(Base64UrlHelpers.Encode(sha.ComputeHash(certificate.RawData)), jwt.Header["x5t#S256"]);
            }
            Assert.AreEqual(sendX5C, jwt.Header.ContainsKey("x5c"));
            if (sendX5C)
            {
                Assert.AreEqual(Convert.ToBase64String(certificate.RawData), jwt.Header["x5c"]);
            }
            string[] parts = assertion.Split('.');
            byte[] input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
            byte[] signature = Base64UrlHelpers.DecodeBytes(parts[2]);
            Assert.IsTrue(verifier.VerifyData(input, signature));
            Assert.IsFalse(verifier.VerifyData(input, signature, new byte[] { 1 }));
            input[0] ^= 1;
            Assert.IsFalse(verifier.VerifyData(input, signature));
        }

        private static MockHttpMessageHandler TokenResponseHandler(Action<HttpRequestMessage> validation) => new MockHttpMessageHandler
        {
            ExpectedMethod = HttpMethod.Post,
            ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(),
            AdditionalRequestValidation = validation
        };

        private static string Oid(int strength, int? curveBits = null) => strength switch
        {
            44 => "1.3.6.1.5.5.7.6.40",
            65 when curveBits == 384 => "1.3.6.1.5.5.7.6.46",
            65 => "1.3.6.1.5.5.7.6.45",
            87 => "1.3.6.1.5.5.7.6.49",
            _ => throw new ArgumentOutOfRangeException(nameof(strength))
        };

        private sealed class CompositeCertificateFixture : IDisposable
        {
            private readonly CngKey _nativeKey;
            private readonly int _strength;
            private readonly int? _curveBits;
            private readonly bool _persisted;
            internal CompositeMLDsa Key { get; }

            internal CompositeCertificateFixture(int strength, bool persisted = false, int? curveBits = null)
            {
                _strength = strength;
                _curveBits = curveBits;
                _persisted = persisted;
                CompositeMLDsaAlgorithm algorithm = strength switch
                {
                    44 => CompositeMLDsaAlgorithm.MLDsa44WithECDsaP256,
                    65 when curveBits == 384 => CompositeMLDsaAlgorithm.MLDsa65WithECDsaP384,
                    65 => CompositeMLDsaAlgorithm.MLDsa65WithECDsaP256,
                    87 => CompositeMLDsaAlgorithm.MLDsa87WithECDsaP384,
                    _ => throw new ArgumentOutOfRangeException(nameof(strength))
                };
                try
                {
                    if (persisted)
                    {
                        var parameters = new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None };
                        parameters.Parameters.Add(new CngProperty("ParameterSetName",
                            Encoding.Unicode.GetBytes("44-ECDSA-P256-SHA256\0"), CngPropertyOptions.None));
                        _nativeKey = CngKey.Create(new CngAlgorithm("Composite-ML-DSA"),
                            "MSAL-Composite-Test-" + Guid.NewGuid().ToString("N"), parameters);
                        // BCRYPT_PARAMETER_SET_KEY_BLOB: magic, parameter-name byte count, public-key byte count.
                        byte[] blob = _nativeKey.Export(CngKeyBlobFormat.GenericPublicBlob);
                        int nameLength = BitConverter.ToInt32(blob, 4);
                        int keyLength = BitConverter.ToInt32(blob, 8);
                        Assert.AreEqual(0x4B504D43, BitConverter.ToInt32(blob, 0));
                        Assert.AreEqual(blob.Length, 12 + nameLength + keyLength);
                        Key = CompositeMLDsa.ImportCompositeMLDsaPublicKey(algorithm, blob.AsSpan(12 + nameLength, keyLength));
                    }
                    else
                    {
                        // Fixture setup only: import freshly generated test material, with export disabled in CNG.
                        using CompositeMLDsa generated = CompositeMLDsa.GenerateKey(algorithm);
                        Key = CompositeMLDsa.ImportSubjectPublicKeyInfo(generated.ExportSubjectPublicKeyInfo());
                        byte[] privateKey = generated.ExportPkcs8PrivateKey();
                        try
                        {
                            _nativeKey = CngKey.Import(privateKey, CngKeyBlobFormat.Pkcs8PrivateBlob);
                            Assert.AreEqual(CngExportPolicies.None, _nativeKey.ExportPolicy);
                        }
                        finally
                        {
                            Array.Clear(privateKey, 0, privateKey.Length);
                        }
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal X509Certificate2 CreateCertificate(byte[] publicKey = null, byte[] parameters = null, X509KeyUsageFlags? usage = null)
            {
                X509Certificate2 certificate = ClientAssertionMlDsaTests.CreatePublicCertificate(
                    Oid(_strength, _curveBits), publicKey ?? Key.ExportCompositeMLDsaPublicKey(), parameters, usage);
                bool associated;
                if (_persisted)
                {
                    var info = new KeyProviderInfo
                    {
                        ContainerName = _nativeKey.KeyName,
                        ProviderName = _nativeKey.Provider.Provider,
                        KeySpec = -1
                    };
                    associated = CertSetCertificateContextProperty(certificate.Handle, 2, 0, ref info);
                }
                else
                {
                    using (var handle = _nativeKey.Handle)
                    {
                        var context = new KeyContext { Size = Marshal.SizeOf<KeyContext>(), Key = handle.DangerousGetHandle(), KeySpec = -1 };
                        // CERT_STORE_NO_CRYPT_RELEASE_FLAG: fixture owns the key; certificates borrow it.
                        associated = CertSetCertificateContextProperty(certificate.Handle, 5, 1, ref context);
                    }
                }
                if (!associated)
                {
                    int error = Marshal.GetLastWin32Error();
                    certificate.Dispose();
                    throw new CryptographicException(error);
                }
                return certificate;
            }

            internal byte[] ExportNativePrivateKey() => _nativeKey.Export(CngKeyBlobFormat.Pkcs8PrivateBlob);

            public void Dispose()
            {
                Key?.Dispose();
                if (_nativeKey is not null)
                {
                    try
                    {
                        if (_persisted)
                        {
                            _nativeKey.Delete();
                        }
                    }
                    finally
                    {
                        _nativeKey.Dispose();
                    }
                }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct KeyProviderInfo
        {
            internal string ContainerName;
            internal string ProviderName;
            internal int ProviderType;
            internal int Flags;
            internal int ParameterCount;
            internal IntPtr Parameters;
            internal int KeySpec;
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertSetCertificateContextProperty(
            IntPtr certificate, int property, int flags, ref KeyProviderInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyContext
        {
            internal int Size;
            internal IntPtr Key;
            internal int KeySpec;
        }

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertSetCertificateContextProperty(
            IntPtr certificate, int property, int flags, ref KeyContext context);
    }
#pragma warning restore SYSLIB5006
}
