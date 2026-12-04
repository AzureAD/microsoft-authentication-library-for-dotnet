// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Utils;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
    [TestClass]
    [DeploymentItem(@"Resources\testCert.crtfile")]
    public class CryptographyTests : TestBase
    {
        [TestMethod]
        [DataRow(SecurityAlgorithms.RsaSha256)]
        [DataRow(SecurityAlgorithms.RsaSsaPssSha256)]
        [DataRow(SecurityAlgorithms.EcdsaSha256)]
        public void ClientAssertionSigningDoesNotUseGlobalWilsonFactory(string algorithm)
        {
            // Arrange
            using (AsymmetricAlgorithm key = algorithm == SecurityAlgorithms.EcdsaSha256
                ? ECDsa.Create(ECCurve.NamedCurves.nistP256)
                : RSA.Create(2048))
            {
                var rsa = key as RSA;
                var ec = key as ECDsa;
                CertificateRequest request = rsa is not null
                    ? new CertificateRequest("CN=RSA factory isolation", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                    : new CertificateRequest("CN=EC factory isolation", ec, HashAlgorithmName.SHA256);
                using (X509Certificate2 certificate = request.CreateSelfSigned(
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
                {
                    var restrictiveFactory = new RejectingCryptoProviderFactory();
                    CryptoProviderFactory originalFactory = CryptoProviderFactory.Default;
                    try
                    {
                        CryptoProviderFactory.Default = restrictiveFactory;
                        var crypto = new CommonCryptographyManager();

                        // Act
                        var jwt = new Microsoft.Identity.Client.Internal.JsonWebToken(crypto, TestConstants.ClientId, "aud");
                        string assertion = jwt.Sign(certificate, true, algorithm == SecurityAlgorithms.RsaSsaPssSha256);

                        // Assert
                        string[] segments = assertion.Split('.');
                        byte[] message = System.Text.Encoding.UTF8.GetBytes(segments[0] + "." + segments[1]);
                        byte[] signature = Base64UrlHelpers.DecodeBytes(segments[2]);
                        Assert.IsTrue(rsa is not null
                            ? rsa.VerifyData(message, signature, HashAlgorithmName.SHA256,
                                algorithm == SecurityAlgorithms.RsaSsaPssSha256 ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1)
                            : ec.VerifyData(message, signature, HashAlgorithmName.SHA256));
                        Assert.AreEqual(0, restrictiveFactory.AlgorithmChecks);
                    }
                    finally
                    {
                        CryptoProviderFactory.Default = originalFactory;
                    }
                }
            }
        }

        private sealed class RejectingCryptoProviderFactory : CryptoProviderFactory
        {
            public int AlgorithmChecks { get; private set; }

            public override bool IsSupportedAlgorithm(string algorithm, SecurityKey key)
            {
                AlgorithmChecks++;
                return false;
            }
        }

        [TestMethod]
        [TestCategory("CryptographyTests")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void SignWithCertificate()
        {
            var serviceBundle = TestCommon.CreateDefaultServiceBundle();
            // Tests the cryptography libraries used by MSAL to sign with certificates
            string resource = ResourceHelper.GetTestResourceRelativePath("testCert.crtfile");
            var cert = new X509Certificate2(resource, TestConstants.TestPlaceholderCredential);
            var crypto = serviceBundle.PlatformProxy.CryptographyManager;
            byte[] result = crypto.SignWithCertificate("TEST", cert, RSASignaturePadding.Pkcs1);
            string value = Base64UrlHelpers.Encode(result);
            Assert.IsNotNull(value);
            Assert.AreEqual("MrknKHbOAVu2iuLHMFSk2SK773H1ysxaAjAPcTXYSfH4P2fUfvzP6aIb9MkBknjoE_aBYtTnQ7jOAvyQETvogdeSH7pRDPhCk2aX_8VIQw0bjo_zBZj5yJYVWQDLIu8XvbuzIGEvVaXKz4jJ1nYM6toun4tM74rEHvwa0ferafmqHWOd5puPhlKH1VVK2RPuNOoKNLWBprVBaAQVJVFOdRcd3iR0INBHykxtOsG0pgo0Q2uQBlKP7KQb7Ox8i_sw-M21BuUzdIdGs_oeUYh0B8s-eIGf34JmHRWMwWCnRWzZgY9YuIjRoaWNqlWYb8ASjKOxzvk99x8eFEYKOjgAcA", value);
        }

        [TestMethod]
        [TestCategory("CryptographyTests")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void SignWithNonRsaCertificate_ThrowsException()
        {
            var serviceBundle = TestCommon.CreateDefaultServiceBundle();

            X509Certificate2 cert = CertHelper.GetOrCreateTestCert(KnownTestCertType.ECD);

            var crypto = serviceBundle.PlatformProxy.CryptographyManager;

            MsalClientException ex = AssertException.Throws<MsalClientException>(() =>
            {
                crypto.SignWithCertificate("TEST", cert, RSASignaturePadding.Pkcs1);
            });

            Assert.AreEqual(MsalError.CertificateNotRsa, ex.ErrorCode);
            Assert.AreEqual(ex.Message, MsalErrorMessage.CertMustBeRsa(cert.PublicKey.Oid.FriendlyName));
        }
    }
}
