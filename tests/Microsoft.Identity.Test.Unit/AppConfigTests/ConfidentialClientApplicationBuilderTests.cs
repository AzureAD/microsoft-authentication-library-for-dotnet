// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.AppConfigTests
{
    [TestClass]
    [TestCategory(TestCategories.BuilderTests)]
    public class ConfidentialClientApplicationBuilderTests
    {
        [TestInitialize]
        public void TestInitialize()
        {
            ApplicationBase.ResetStateForTest();
        }

        [TestMethod]
        public void ClientSecretDeprecation_IsLimitedToCredentialConfiguration()
        {
            // Arrange
            var builderType = typeof(ConfidentialClientApplicationBuilder);
            var optionsType = typeof(ConfidentialClientApplicationOptions);
            var members = new MemberInfo[]
            {
                builderType.GetMethod(nameof(ConfidentialClientApplicationBuilder.WithClientSecret), new[] { typeof(string) }),
#pragma warning disable CS0618 // Inspect the deprecated property's metadata.
                optionsType.GetProperty(nameof(ConfidentialClientApplicationOptions.ClientSecret))
#pragma warning restore CS0618
            };

            // Act
            foreach (var member in members)
            {
                var obsolete = member.GetCustomAttribute<ObsoleteAttribute>();
                var browsable = member.GetCustomAttribute<EditorBrowsableAttribute>();

                // Assert
                Assert.IsNotNull(obsolete);
                Assert.IsFalse(obsolete.IsError);
                StringAssert.Contains(obsolete.Message, "WithCertificate");
                StringAssert.Contains(obsolete.Message, "callback-based WithClientAssertion");
                StringAssert.Contains(obsolete.Message, "https://aka.ms/msal-net-client-assertion");
                Assert.IsNotNull(browsable);
                Assert.AreEqual(EditorBrowsableState.Never, browsable.State);
            }

            Assert.IsNull(optionsType.GetCustomAttribute<ObsoleteAttribute>());
            Assert.IsNull(optionsType.GetCustomAttribute<EditorBrowsableAttribute>());
            Assert.IsNull(builderType.GetMethod(nameof(ConfidentialClientApplicationBuilder.CreateWithApplicationOptions))
                .GetCustomAttribute<ObsoleteAttribute>());
            Assert.IsNull(builderType.GetMethod(nameof(ConfidentialClientApplicationBuilder.CreateWithApplicationOptions))
                .GetCustomAttribute<EditorBrowsableAttribute>());
            Assert.IsNull(typeof(IAppConfig).GetProperty(nameof(IAppConfig.ClientSecret)).GetCustomAttribute<ObsoleteAttribute>());
            Assert.IsNull(typeof(IAppConfig).GetProperty(nameof(IAppConfig.ClientSecret)).GetCustomAttribute<EditorBrowsableAttribute>());
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow(" \t")]
        public void ClientSecretDeprecation_PreservesBlankInputBehavior(string secret)
        {
            // Arrange
            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId);
            var options = new ConfidentialClientApplicationOptions { ClientId = TestConstants.ClientId };
#pragma warning disable CS0618 // Exercise the legacy secret configuration contract.
            options.ClientSecret = secret;

            // Act
            var exception = Assert.Throws<ArgumentNullException>(() => builder.WithClientSecret(secret));
#pragma warning restore CS0618
            var optionsBuilder = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options);

            // Assert
            Assert.AreEqual("clientSecret", exception.ParamName);
            Assert.IsNull(optionsBuilder.Build().AppConfig.ClientSecret);
            var app = optionsBuilder.WithClientAssertion((AssertionRequestOptions _) => Task.FromResult("assertion")).Build();
            Assert.IsNull(app.AppConfig.ClientSecret);
        }

        [TestMethod]
        public void ClientSecretDeprecation_OptionsAllowCredentialOverride()
        {
            // Arrange
            var options = new ConfidentialClientApplicationOptions { ClientId = TestConstants.ClientId };
#pragma warning disable CS0618 // Exercise the legacy secret configuration contract.
            options.ClientSecret = TestConstants.ClientSecret;
#pragma warning restore CS0618

            // Act
            var app = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options)
                .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult("assertion"))
                .Build();

            // Assert
            Assert.IsNull(app.AppConfig.ClientSecret);
        }

        [TestMethod]
        public void TestConstructor()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                          .WithClientSecret("cats")
#pragma warning restore CS0618
                                                          .Build();

            Assert.AreEqual(TestConstants.ClientId, cca.AppConfig.ClientId);
            Assert.IsNotNull(cca.UserTokenCache);

            // Validate Defaults
            Assert.AreEqual(LogLevel.Info, cca.AppConfig.LogLevel);
            Assert.AreEqual(TestConstants.ClientId, cca.AppConfig.ClientId);
            Assert.IsNull(cca.AppConfig.ClientName);
            Assert.IsNull(cca.AppConfig.ClientVersion);
            Assert.IsFalse(cca.AppConfig.EnablePiiLogging);
            Assert.IsNull(cca.AppConfig.HttpClientFactory);
            Assert.IsFalse(cca.AppConfig.IsDefaultPlatformLoggingEnabled);
            Assert.IsNull(cca.AppConfig.LoggingCallback);
            Assert.AreEqual(Constants.DefaultConfidentialClientRedirectUri, cca.AppConfig.RedirectUri);
            Assert.IsNull(cca.AppConfig.TenantId);
        }

        private ConfidentialClientApplicationOptions CreateConfidentialClientApplicationOptions()
        {
            return new ConfidentialClientApplicationOptions
            {
                ClientId = TestConstants.ClientId,
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ClientSecret = "the_client_secret",
#pragma warning restore CS0618
                TenantId = "the_tenant_id",
            };
        }

        private void TestBuildConfidentialClientFromOptions(ConfidentialClientApplicationOptions options)
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            options.ClientSecret = "cats";
#pragma warning restore CS0618
            var app = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options).Build();
            var authorityInfo = ((ConfidentialClientApplication)app).ServiceBundle.Config.Authority.AuthorityInfo;
            Assert.AreEqual(new Uri("https://login.microsoftonline.com/the_tenant_id/"), authorityInfo.CanonicalAuthority);
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestBuildWithNoClientSecretButUsingCert()
        {
            var options = new ConfidentialClientApplicationOptions()
            {
                ClientId = TestConstants.ClientId,
                TenantId = "the_tenant_id",
                Instance = "https://login.microsoftonline.com",
            };

            var cert = new X509Certificate2(
               ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);

            var app = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options)
                                                          .WithCertificate(cert)
                                                          .Build();
            var authority = ((ConfidentialClientApplication)app).ServiceBundle.Config.Authority;
            Assert.AreEqual(new Uri("https://login.microsoftonline.com/the_tenant_id/"), authority.AuthorityInfo.CanonicalAuthority);
        }

        [TestMethod]
        public void TestBuildWithInstanceWithTrailingSlash()
        {
            var options = CreateConfidentialClientApplicationOptions();
            options.Instance = "https://login.microsoftonline.com/";
            TestBuildConfidentialClientFromOptions(options);
        }

        [TestMethod]
        public void CacheSynchronization_Default_IsTrue()
        {
            var ccaOptions = new ConfidentialClientApplicationOptions()
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ClientSecret = "secret",
#pragma warning restore CS0618
                ClientId = TestConstants.ClientId,
            };
            var cca = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(ccaOptions).Build();
            Assert.IsTrue((cca.AppConfig as ApplicationConfiguration).CacheSynchronizationEnabled);

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            cca = ConfidentialClientApplicationBuilder.Create(Guid.NewGuid().ToString()).WithClientSecret(TestConstants.ClientSecret).Build();
#pragma warning restore CS0618
            Assert.IsTrue((cca.AppConfig as ApplicationConfiguration).CacheSynchronizationEnabled);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CacheSynchronization_WithOptions(bool enableCacheSynchronization)
        {
            var ccaOptions = new ConfidentialClientApplicationOptions
            {
                ClientId = TestConstants.ClientId,
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ClientSecret = "secret",
#pragma warning restore CS0618
                EnableCacheSynchronization = enableCacheSynchronization
            };
            var cca = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(ccaOptions).Build();
            Assert.AreEqual(enableCacheSynchronization, (cca.AppConfig as ApplicationConfiguration).CacheSynchronizationEnabled);
        }

        [TestMethod]
        [DataRow(false, false, false)]
        [DataRow(true, true, true)]
        [DataRow(true, false, false)]
        [DataRow(false, true, true)]
        public void CacheSynchronization_WithCacheSynchronization_TakesPrecedence(bool optionFlag, bool builderFlag, bool result)
        {
            var options = new ConfidentialClientApplicationOptions
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ClientSecret = "secret",
#pragma warning restore CS0618
                ClientId = TestConstants.ClientId,
                EnableCacheSynchronization = optionFlag
            };
            var app = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options).WithCacheSynchronization(builderFlag).Build();
            Assert.AreEqual(result, (app.AppConfig as ApplicationConfiguration).CacheSynchronizationEnabled);
        }

        [TestMethod]
        public void TestBuildWithInstanceWithoutTrailingSlash()
        {
            var options = CreateConfidentialClientApplicationOptions();
            options.Instance = "https://login.microsoftonline.com";
            TestBuildConfidentialClientFromOptions(options);
        }

        [TestMethod]
        public void TestBuildWithNullInstance()
        {
            var options = CreateConfidentialClientApplicationOptions();
            options.Instance = null;
            TestBuildConfidentialClientFromOptions(options);
        }

        [TestMethod]
        public void TestBuildWithEmptyInstance()
        {
            var options = CreateConfidentialClientApplicationOptions();
            options.Instance = string.Empty;
            TestBuildConfidentialClientFromOptions(options);
        }

        [TestMethod]
        public void TestWithDifferentClientId()
        {
            const string ClientId = "9340c42a-f5de-4a80-aea0-874adc2ca325";
            const string AppIdUri = "https://microsoft.onmicrosoft.com/aa3e634f-58b3-4eb7-b4ed-244c44c29c47";
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(ClientId).WithClientSecret("cats").Build();
#pragma warning restore CS0618
            Assert.AreEqual(ClientId, cca.AppConfig.ClientId);

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            cca = ConfidentialClientApplicationBuilder.Create(AppIdUri).WithClientSecret("cats").Build();
#pragma warning restore CS0618
            Assert.AreEqual(AppIdUri, cca.AppConfig.ClientId);
        }

        [TestMethod]
        public void TestConstructor_ClientIdOverride()
        {
            const string ClientId = "73cc145e-798f-430c-8d6d-618f1a5802e9";
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                                .WithClientId(ClientId)
                                                                .WithClientSecret("cats")
#pragma warning restore CS0618
                                                                .Build();
            Assert.AreEqual(ClientId, cca.AppConfig.ClientId);
        }

        [TestMethod]
        public void TestConstructor_WithClientNameAndVersion()
        {
            const string ClientName = "my client name";
            const string ClientVersion = "1.2.3.4-prerelease";
            var cca =
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                            .WithClientName(ClientName)
                                                            .WithClientVersion(ClientVersion)
                                                            .WithClientSecret("cats")
#pragma warning restore CS0618
                                                            .Build();
            Assert.AreEqual(ClientName, cca.AppConfig.ClientName);
            Assert.AreEqual(ClientVersion, cca.AppConfig.ClientVersion);
        }

        [TestMethod]
        public void TestConstructor_WithDebugLoggingCallback()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                                .WithClientSecret("cats")
#pragma warning restore CS0618
                                                                .WithDebugLoggingCallback()
                                                                .Build();
            Assert.IsNotNull(cca.AppConfig.LoggingCallback);
        }

        [TestMethod]
        public void TestConstructor_WithHttpClientFactory()
        {
            var httpClientFactory = NSubstitute.Substitute.For<IMsalHttpClientFactory>();
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                                .WithHttpClientFactory(httpClientFactory)
                                                                .WithClientSecret("cats")
#pragma warning restore CS0618
                                                                .Build();
            Assert.AreEqual(httpClientFactory, cca.AppConfig.HttpClientFactory);
        }

        [TestMethod]
        public void TestConstructor_WithLogging()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                            .WithClientSecret("cats")
#pragma warning restore CS0618
                            .WithLogging((_, _, _) => { }).Build();

            Assert.IsNotNull(cca.AppConfig.LoggingCallback);
        }

        [TestMethod]
        public void TestConstructor_WithRedirectUri()
        {
            const string RedirectUri = "http://some_redirect_uri/";
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret("cats")
#pragma warning restore CS0618
                      .WithRedirectUri(RedirectUri).Build();

            Assert.AreEqual(RedirectUri, cca.AppConfig.RedirectUri);
        }

        [TestMethod]
        public void TestConstructor_WithNullRedirectUri()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret("cats")
#pragma warning restore CS0618
                      .WithRedirectUri(null).Build();

            Assert.AreEqual(Constants.DefaultConfidentialClientRedirectUri, cca.AppConfig.RedirectUri);
        }

        [TestMethod]
        public void TestConstructor_WithEmptyRedirectUri()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret("cats")
#pragma warning restore CS0618
                      .WithRedirectUri(string.Empty).Build();

            Assert.AreEqual(Constants.DefaultConfidentialClientRedirectUri, cca.AppConfig.RedirectUri);
        }

        [TestMethod]
        public void TestConstructor_WithWhitespaceRedirectUri()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret("cats")
#pragma warning restore CS0618
                      .WithRedirectUri("      ")
                      .Build();

            Assert.AreEqual(Constants.DefaultConfidentialClientRedirectUri, cca.AppConfig.RedirectUri);
        }

        [TestMethod]
        public void TestConstructor_WithInvalidRedirectUri()
        {
            Assert.Throws<InvalidOperationException>(() =>
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                    .WithClientSecret("cats")
#pragma warning restore CS0618
                                                    .WithRedirectUri("this is not a valid uri")
                                                    .Build());
        }

        [TestMethod]
        public void TestConstructor_WithTenantId()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret("cats")
#pragma warning restore CS0618
                      .WithTenantId(TestConstants.TenantId)
                      .Build();

            Assert.AreEqual(TestConstants.TenantId, cca.AppConfig.TenantId);
        }

        [TestMethod]
        public void TestConstructor_WithClientSecret()
        {
            const string ClientSecret = "secret value here";
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret(ClientSecret)
#pragma warning restore CS0618
                      .Build();

            Assert.IsNotNull(cca.AppConfig.ClientSecret);
            Assert.AreEqual(ClientSecret, cca.AppConfig.ClientSecret);
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestConstructor_WithCertificate_X509Certificate2()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);

            var cca = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert).Build();

            Assert.IsNotNull(cca.AppConfig.ClientCredentialCertificate);
        }

        [TestMethod]
        [DeploymentItem(@"Resources\valid_cert.cer")]
        public void TestConstructor_WithCertificate_WithoutPrivateKey()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("valid_cert.cer"));

            try
            {
                ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId).WithCertificate(cert).Build();

                Assert.Fail();
            }
            catch (MsalClientException e)
            {
                Assert.IsNotNull(e);
                Assert.AreEqual(MsalError.CertWithoutPrivateKey, e.ErrorCode);
            }
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestConstructor_WithCertificate_SendX5C()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);

            var app = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert)
                      .Build();

            Assert.IsFalse((app.AppConfig as ApplicationConfiguration).SendX5C);

            app = ConfidentialClientApplicationBuilder
                  .Create(TestConstants.ClientId)
                  .WithCertificate(cert, true)
                  .Build();

            Assert.IsTrue((app.AppConfig as ApplicationConfiguration).SendX5C);
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestConstructor_WithCertificate_CertificateOptions_SendX5C_True()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);
            var certificateOptions = new CertificateOptions { SendX5C = true };

            var app = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert, certificateOptions)
                      .Build();

            Assert.IsTrue((app.AppConfig as ApplicationConfiguration).SendX5C, "SendX5C should be true when CertificateOptions.SendX5C is true");
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestConstructor_WithCertificate_CertificateOptions_SendX5C_False()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);
            var certificateOptions = new CertificateOptions { SendX5C = false };

            var app = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert, certificateOptions)
                      .Build();

            Assert.IsFalse((app.AppConfig as ApplicationConfiguration).SendX5C, "SendX5C should be false when CertificateOptions.SendX5C is false");
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestConstructor_WithCertificate_NullCertificateOptions_DefaultsToSendX5C_False()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);

            var app = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert, (CertificateOptions)null)
                      .Build();

            Assert.IsFalse((app.AppConfig as ApplicationConfiguration).SendX5C, "SendX5C should default to false when CertificateOptions is null");
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void TestConstructor_WithCertificate_NullCertificate_ThrowsException()
        {
            var certificateOptions = new CertificateOptions { SendX5C = true };

            Assert.Throws<ArgumentNullException>(() =>
                ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithCertificate((X509Certificate2)null, certificateOptions)
                    .Build());
        }

        [TestMethod]
        [DeploymentItem(@"Resources\valid_cert.cer")]
        public void TestConstructor_WithCertificate_CertificateOptions_WithoutPrivateKey()
        {
            var cert = new X509Certificate2(
                ResourceHelper.GetTestResourceRelativePath("valid_cert.cer"));
            var certificateOptions = new CertificateOptions { SendX5C = false };

            try
            {
                ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert, certificateOptions)
                      .Build();

                Assert.Fail("Should have thrown MsalClientException");
            }
            catch (MsalClientException e)
            {
                Assert.IsNotNull(e);
                Assert.AreEqual(MsalError.CertWithoutPrivateKey, e.ErrorCode);
            }
        }

        [TestMethod]
        public void TestConstructor_CertificateOptions_SendCertificateOverMtls_DefaultsFalse()
        {
            var options = new CertificateOptions();
            Assert.IsFalse(options.SendCertificateOverMtls,
                "SendCertificateOverMtls should default to false.");
        }

        [TestMethod]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Test only")]
        public void TestConstructor_WithCertificate_CertificateOptions_SendCertificateOverMtls_True()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));

            var certificateOptions = new CertificateOptions { SendCertificateOverMtls = true };

            var app = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert, certificateOptions)
                      .Build();

            Assert.IsTrue((app.AppConfig as ApplicationConfiguration).CertificateOptions?.SendCertificateOverMtls ?? false,
                "SendCertificateOverMtls should be stored in ApplicationConfiguration when set to true.");
        }

        [TestMethod]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Test only")]
        public void TestConstructor_WithCertificate_CertificateOptions_SendCertificateOverMtls_False()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));

            var certificateOptions = new CertificateOptions { SendCertificateOverMtls = false };

            var app = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithCertificate(cert, certificateOptions)
                      .Build();

            Assert.IsFalse((app.AppConfig as ApplicationConfiguration).CertificateOptions?.SendCertificateOverMtls ?? false,
                "SendCertificateOverMtls should be false when not enabled.");
        }

        [TestMethod]
        public void TestBuild_SendCertificateOverMtls_WithNonCertificateCredential_ThrowsAtBuildTime()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var builder = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret);
#pragma warning restore CS0618

            // Simulate misconfiguration by setting CertificateOptions directly
            builder.Config.CertificateOptions = new CertificateOptions { SendCertificateOverMtls = true };

            var ex = Assert.Throws<MsalClientException>(() => builder.Build());

            Assert.AreEqual(MsalError.InvalidCredentialMaterial, ex.ErrorCode);
            StringAssert.Contains(ex.Message, "SendCertificateOverMtls",
                "Error message should reference the misconfigured property.");
        }

        [TestMethod]
        [DeploymentItem(@"Resources\CustomInstanceMetadata.json")]
        public void TestConstructor_WithValidInstanceDicoveryMetadata()
        {
            string instanceMetadataJson = File.ReadAllText(ResourceHelper.GetTestResourceRelativePath("CustomInstanceMetadata.json"));
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                   .WithClientSecret("cats")
#pragma warning restore CS0618
                                                   .WithInstanceDiscoveryMetadata(instanceMetadataJson)
                                                   .Build();

            var instanceDiscoveryMetadata = (cca.AppConfig as ApplicationConfiguration).CustomInstanceDiscoveryMetadata;
            Assert.HasCount(2, instanceDiscoveryMetadata.Metadata);
        }

        [TestMethod]
        [DeploymentItem(@"Resources\CustomInstanceMetadata.json")]
        public void TestConstructor_InstanceMetadata_ValidateAuthority_MutuallyExclusive()
        {
            string instanceMetadataJson = File.ReadAllText(ResourceHelper.GetTestResourceRelativePath("CustomInstanceMetadata.json"));
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var ex = AssertException.Throws<MsalClientException>(() => ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                  .WithInstanceDiscoveryMetadata(instanceMetadataJson)
                                                  .WithClientSecret("cats")
#pragma warning restore CS0618
                                                  .WithAuthority("https://some.authority/bogus/", true)
                                                  .Build());
            Assert.AreEqual(MsalError.ValidateAuthorityOrCustomMetadata, ex.ErrorCode);
        }

        [TestMethod]
        public void TestConstructor_BadInstanceMetadata()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var ex = AssertException.Throws<MsalClientException>(() => ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                  .WithInstanceDiscoveryMetadata("{bad_json_metadata")
                                                  .WithClientSecret("cats")
#pragma warning restore CS0618
                                                  .Build());

            Assert.AreEqual(MsalError.InvalidUserInstanceMetadata, ex.ErrorCode);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        [DataRow(null)] // Not specified, default is true
        public void TestConstructor_WithLegacyCacheCompatibility(bool? isLegacyCacheCompatibilityEnabled)
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var builder = ConfidentialClientApplicationBuilder
                      .Create(TestConstants.ClientId)
                      .WithClientSecret(TestConstants.ClientSecret);
#pragma warning restore CS0618

            if (isLegacyCacheCompatibilityEnabled.HasValue)
            {
                builder.WithLegacyCacheCompatibility(isLegacyCacheCompatibilityEnabled.Value);
            }
            else
            {
                isLegacyCacheCompatibilityEnabled = true;
            }

            var cca = builder.Build();

            Assert.AreEqual(isLegacyCacheCompatibilityEnabled, cca.AppConfig.LegacyCacheCompatibilityEnabled);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        [DataRow(null)] // Not specified, default is true
        public void TestConstructor_WithLegacyCacheCompatibility_WithOptions(bool? isLegacyCacheCompatibilityEnabled)
        {
            var options = CreateConfidentialClientApplicationOptions();

            if (isLegacyCacheCompatibilityEnabled.HasValue)
            {
                options.LegacyCacheCompatibilityEnabled = isLegacyCacheCompatibilityEnabled.Value;
            }
            else
            {
                isLegacyCacheCompatibilityEnabled = true;
            }

            var cca = ConfidentialClientApplicationBuilder
                      .CreateWithApplicationOptions(options)
                      .Build();

            Assert.AreEqual(isLegacyCacheCompatibilityEnabled, cca.AppConfig.LegacyCacheCompatibilityEnabled);
        }

        [TestMethod]
        public void WithClientCapabilities()
        {
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientCapabilities(new[] { "cp1", "cp2" })
                .Build();

            CollectionAssert.AreEquivalent(new[] { "cp1", "cp2" }, cca.AppConfig.ClientCapabilities.ToList());
        }

        [TestMethod]
        public void WithClientCapabilitiesViaOptions()
        {
            var options = new ConfidentialClientApplicationOptions
            {
                Instance = "https://login.microsoftonline.com",
                TenantId = "organizations",
                ClientId = TestConstants.ClientId,
                ClientCapabilities = new[] { "cp1", "cp2" }
            };

            var app = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options)
                .Build();

            CollectionAssert.AreEquivalent(new string[] { "cp1", "cp2" }, app.AppConfig.ClientCapabilities.ToList());
        }

        [TestMethod]
        public async Task Claims_Fail_WhenClaimsIsNotJson_Async()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                            .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                            .WithClientCapabilities(TestConstants.s_clientCapabilities)
                            .BuildConcrete();

            var ex = await AssertException.TaskThrowsAsync<MsalClientException>(
                () => app
                    .AcquireTokenForClient(TestConstants.s_scope)
                    .WithClaims("claims_that_are_not_json")
                    .ExecuteAsync(CancellationToken.None))
                .ConfigureAwait(false);

            Assert.AreEqual(MsalError.InvalidJsonClaimsFormat, ex.ErrorCode);
        }
    }
}
