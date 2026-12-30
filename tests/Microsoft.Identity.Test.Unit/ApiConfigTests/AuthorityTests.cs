// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Instance;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.ApiConfigTests
{
    [TestClass]
    public class AuthorityTests : TestBase
    {
        private static readonly Authority s_commonAuthority = Authority.CreateAuthority(TestConstants.AuthorityCommonTenant, true);
        private static readonly string s_ppeOrgCommonUri = $@"https://{TestConstants.PpeOrgEnvironment}/{TestConstants.TenantId}";
        private static readonly Authority s_ppeOrgAuthority = Authority.CreateAuthority(s_ppeOrgCommonUri, true);
        private static readonly Authority s_utidAuthority = Authority.CreateAuthority(TestConstants.AuthorityUtidTenant, true);
        private static readonly Authority s_utid2Authority = Authority.CreateAuthority(TestConstants.AuthorityUtid2Tenant, true);
        private static readonly Authority s_b2cAuthority = Authority.CreateAuthority(TestConstants.B2CAuthority, true);
        private static readonly Authority s_commonNetAuthority = Authority.CreateAuthority(TestConstants.PrefCacheAuthorityCommonTenant, true);

        private static readonly Authority s_consumersTenantAuthority =
            Authority.CreateAuthority(TestConstants.AuthorityConsumersTenant, true);
        private static readonly Authority s_consumerTidAuthority =
            Authority.CreateAuthority(TestConstants.AuthorityConsumerTidTenant, true);

        private MockHttpAndServiceBundle _harness;
        private RequestContext _testRequestContext;

        [TestInitialize]
        public override void TestInitialize()
        {
            ApplicationBase.ResetStateForTest();
            base.TestInitialize();
            _harness = base.CreateTestHarness();
            _testRequestContext = new RequestContext(
                _harness.ServiceBundle,
                Guid.NewGuid(),
                null);
        }

        [TestCleanup]
        public override void TestCleanup()
        {
            _harness.Dispose();
            base.TestCleanup();
        }

        [TestMethod]
        [DataRow(TestConstants.ADFSAuthority)]
        public void WithTenantIdAtRequestLevel_Noop_AdfsGeneric(string inputAuthority)
        {
            var app = ConfidentialClientApplicationBuilder
               .Create(TestConstants.ClientId)
               .WithAuthority(inputAuthority)
               .WithClientSecret("secret")
               .Build();

            var parameterBuilder = app
                .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                .WithTenantId(TestConstants.TenantId2);

            // For ADFS and Generic authorities, WithTenantId is a no-op - the host should remain unchanged
            Assert.AreEqual(
                new Uri(inputAuthority).Host,
                parameterBuilder.CommonParameters.AuthorityOverride.Host,
                "The host should have stayed the same");
        }

        [TestMethod]
        [DataRow(TestConstants.DstsAuthorityCommon)]
        [DataRow(TestConstants.DstsAuthorityTenanted)]
        [DataRow(TestConstants.CiamAuthorityMainFormat)]
        [DataRow(TestConstants.CiamAuthorityWithFriendlyName)]
        [DataRow(TestConstants.CiamAuthorityWithGuid)]
        public void WithTenantIdAtRequestLevel_NonAad(string inputAuthority)
        {
            var app = ConfidentialClientApplicationBuilder
               .Create(TestConstants.ClientId)
               .WithAuthority(inputAuthority)
               .WithClientSecret("secret")
               .Build();

            var parameterBuilder = app
                .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                .WithTenantId(TestConstants.TenantId2);

            Assert.AreEqual(
                new Uri(inputAuthority).Host,
                parameterBuilder.CommonParameters.AuthorityOverride.Host,
                "The host should have stayed the same");

            Assert.AreEqual(
                TestConstants.TenantId2,
                AuthorityHelpers.GetTenantId(parameterBuilder.CommonParameters.AuthorityOverride.CanonicalAuthority),
                "The tenant id should have been changed");
        }

        [TestMethod]
        [DataRow(TestConstants.AuthorityCommonTenant, true)]
        [DataRow(TestConstants.AuthorityCommonPpeAuthority, true)]
        [DataRow(TestConstants.DstsAuthorityCommon, false)]
        [DataRow(TestConstants.DstsAuthorityTenanted, false)]
        [DataRow(TestConstants.CiamAuthorityMainFormat, true)]
        [DataRow(TestConstants.CiamAuthorityWithFriendlyName, true)]
        [DataRow(TestConstants.CiamAuthorityWithGuid, true)]
        [DataRow(TestConstants.B2CAuthority, true)]
        [DataRow(TestConstants.B2CCustomDomain, true)]
        [DataRow(TestConstants.ADFSAuthority, false)]
        public void IsSha2Supported(string inputAuthority, bool expected)
        {
            Authority a = Authority.CreateAuthority(inputAuthority);
            Assert.AreEqual(expected, a.AuthorityInfo.IsSha2CredentialSupported);
        }

        [TestMethod]
        public void GenericSha2()
        {
            var ai = new AuthorityInfo(AuthorityType.Generic, TestConstants.GenericAuthority, false);
            Assert.IsFalse(ai.IsSha2CredentialSupported);
        }

        [TestMethod]
        [DataRow(TestConstants.AuthorityCommonTenant)]
        [DataRow(TestConstants.AuthorityCommonPpeAuthority)]
        [DataRow(TestConstants.AuthorityConsumersTenant)]
        [DataRow(TestConstants.AuthorityOrganizationsTenant)]
        [DataRow(TestConstants.AuthorityGuidTenant)]
        [DataRow(TestConstants.DstsAuthorityCommon)]
        [DataRow(TestConstants.DstsAuthorityTenanted)]
        [DataRow(TestConstants.CiamAuthorityMainFormat)]
        [DataRow(TestConstants.CiamAuthorityWithFriendlyName)]
        [DataRow(TestConstants.CiamAuthorityWithGuid)]
        public void AppLevel_AuthorityAndTenant_TenantWins_Config(string inputAuthority)
        {
            var cca = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithTenantId(TestConstants.TenantId2)
                .WithAuthority(inputAuthority)
            .Build();

            Assert.AreEqual(
                new Uri(inputAuthority).Host,
                (cca.AppConfig as ApplicationConfiguration).Authority.AuthorityInfo.Host,
                "The host should have stayed the same");

            Assert.AreEqual(
                TestConstants.TenantId2,
                AuthorityHelpers.GetTenantId(new Uri(cca.Authority)));
        }

        [TestMethod]
        public void B2CAuthorityWithTenantAppLevel()
        {
            var cca = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithTenantId(TestConstants.TenantId2)
                .WithAuthority(TestConstants.B2CAuthority)
            .Build();

            Assert.AreEqual(
                new Uri(TestConstants.B2CAuthority).Host,
                (cca.AppConfig as ApplicationConfiguration).Authority.AuthorityInfo.Host,
                "The host should have stayed the same");

            Assert.AreEqual(
               "tenant",
               AuthorityHelpers.GetTenantId(new Uri(cca.Authority)));
        }

        [TestMethod]
        public void WithTenantId_B2C()
        {
            var app = ConfidentialClientApplicationBuilder
            .Create(TestConstants.ClientId)
            .WithAuthority(TestConstants.B2CAuthority)
            .WithClientSecret("secret")
            .Build();

            var parameterBuilder = app
                .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                .WithTenantId(TestConstants.TenantId);

            Assert.AreEqual(
                new Uri(TestConstants.B2CAuthority).Host,
                parameterBuilder.CommonParameters.AuthorityOverride.Host,
                "The host should have stayed the same");

            Assert.AreEqual(
                "tenant",
                AuthorityHelpers.GetTenantId(parameterBuilder.CommonParameters.AuthorityOverride.CanonicalAuthority),
                "The tenant id should have NOT changed");
        }

        [TestMethod]
        [DynamicData(nameof(TestData.GetAuthorityWithExpectedTenantId), typeof(TestData))]
        public void AADWithTenantId_Success(Uri authorityValue, string tenantId)
        {
            // Ignore authorityValue, it's just that we don't need to create another TestData method

            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityCommonTenant)
                .WithClientSecret("secret")
                .Build();

            var parameterBuilder = app
                .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                .WithTenantId(tenantId);

            // Verify Host still matches the original Authority
            Assert.AreEqual(new Uri(TestConstants.AuthorityCommonTenant).Host, parameterBuilder.CommonParameters.AuthorityOverride.Host);

            // Verify the Tenant Id matches
            Assert.AreEqual(tenantId, AuthorityHelpers.GetTenantId(parameterBuilder.CommonParameters.AuthorityOverride.CanonicalAuthority));
        }

        [TestMethod]
        [DynamicData(nameof(TestData.GetAuthorityWithExpectedTenantId), typeof(TestData))]
        public void AADWithTenantIdFromAuthority_Success(Uri authorityValue, string expectedTenantId)
        {
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityCommonTenant)
                .WithClientSecret("secret")
                .Build();

            var parameterBuilder = app
                .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                .WithTenantIdFromAuthority(authorityValue);

            // Verify Host still matches the original Authority
            Assert.AreEqual(new Uri(TestConstants.AuthorityCommonTenant).Host, parameterBuilder.CommonParameters.AuthorityOverride.Host);

            // Verify the Tenant Id matches
            Assert.AreEqual(expectedTenantId, AuthorityHelpers.GetTenantId(parameterBuilder.CommonParameters.AuthorityOverride.CanonicalAuthority));
        }

        [TestMethod]
        [DataRow("malformed tenant")]
        public void WithTenantId_AppLevel_MalformedTenant_ThrowsException(string tenantId)
        {
            // Tenant and authority modifiers
            Assert.Throws<ArgumentException>(() =>
                ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithTenantId(tenantId)
                    .WithAuthority(TestConstants.AuthorityCommonTenant)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build());

            // Tenant only modifier
            Assert.Throws<ArgumentException>(() =>
                ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithTenantId(tenantId)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build());
        }

        [TestMethod]
        [DataRow("malformed tenant")]
        public void WithTenantId_RequestLevel_MalformedTenant_ThrowsException(string tenantId)
        {
            var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();

            // Tenant and authority modifiers
            Assert.Throws<ArgumentException>(() =>
                app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                   .WithTenantId(tenantId));
        }

        [TestMethod]
        [DataRow(null)]
        public void WithTenantIdFromAuthority_NullUriAuthority_ThrowsException(Uri authorityValue)
        {
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithClientSecret("secret")
                .Build();

            Assert.Throws<ArgumentNullException>(() =>
                app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                   .WithTenantIdFromAuthority(authorityValue));
        }

        [TestMethod]
        public void WithTenantIdFromAuthority_MalformedTenant_ThrowsException()
        {
            var invalidAuthorityUri = new Uri("https://login.microsoftonline.com/invalid tenant/");
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithClientSecret("secret")
                .Build();

            Assert.Throws<ArgumentException>(() =>
                app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                   .WithTenantIdFromAuthority(invalidAuthorityUri));
        }

        [TestMethod]
        public void VerifyAuthorityTest()
        {
            VerifyAuthority(
                configAuthority: s_commonAuthority,
                requestAuthority: null,
                account: null,
                expectedTenantId: "common",
                _testRequestContext);

            VerifyAuthority(
               configAuthority: s_commonAuthority,
               requestAuthority: s_commonAuthority,
               account: null,
               expectedTenantId: "common",
               _testRequestContext);

            VerifyAuthority(
              configAuthority: s_commonAuthority,
              requestAuthority: s_commonAuthority,
              account: new Account(TestConstants.s_userIdentifier, "username", s_commonAuthority.AuthorityInfo.Host),
              expectedTenantId: TestConstants.Utid,
              _testRequestContext);

            VerifyAuthority(
             configAuthority: s_commonAuthority,
             requestAuthority: s_utidAuthority,
             account: null,
             expectedTenantId: TestConstants.Utid,
             _testRequestContext);

            VerifyAuthority(
             configAuthority: s_commonAuthority,
             requestAuthority: s_utid2Authority,
             account: new Account(TestConstants.s_userIdentifier, "username", s_utid2Authority.AuthorityInfo.Host),
             expectedTenantId: TestConstants.Utid2,
             _testRequestContext);

            VerifyAuthority(
                configAuthority: s_commonAuthority,
                requestAuthority: null,
                account: PublicClientApplication.OperatingSystemAccount,
                expectedTenantId: "common",
                _testRequestContext,
                multiCloudSupport: true);
        }

        [TestMethod]
        [DataRow("LOGIN.MICROSOFTONLINE.US", "login.microsoftonline.us", true)]
        [DataRow("custom.example", "custom.example", false)]
        [DataRow("[2001:db8::1]", "[2001:db8::1]", false)]
        public void CreateAuthorityWithEnvironment_ReplacesOnlyHost(string environment, string expectedHost, bool validateAuthority)
        {
            // Arrange
            var authority = Authority.CreateAuthority("https://login.microsoftonline.com:444/tenant/", validateAuthority);

            // Act
            var result = Authority.CreateAuthorityWithEnvironment(authority.AuthorityInfo, environment);

            // Assert
            Assert.AreEqual($"https://{expectedHost}:444/tenant/", result.AuthorityInfo.CanonicalAuthority.AbsoluteUri);
            Assert.AreEqual(validateAuthority, result.AuthorityInfo.ValidateAuthority);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow(" login.example ")]
        [DataRow("login.example\t")]
        [DataRow("https://login.example")]
        [DataRow("login.example:443")]
        [DataRow("login.example/tenant")]
        [DataRow("login.example\\tenant")]
        [DataRow("user@login.example")]
        [DataRow("login.example?query")]
        [DataRow("login.example#fragment")]
        public void CreateAuthorityWithEnvironment_RejectsValuesThatAreNotHosts(string environment)
        {
            // Arrange
            var authorityInfo = s_commonAuthority.AuthorityInfo;

            // Act
            var exception = Assert.Throws<ArgumentException>(() => Authority.CreateAuthorityWithEnvironment(authorityInfo, environment));

            // Assert
            Assert.AreEqual(nameof(environment), exception.ParamName);
        }

        [TestMethod]
        public void CreateAuthorityWithEnvironment_LeavesNonAadAuthorityUnchanged()
        {
            // Arrange
            var authorityInfo = s_b2cAuthority.AuthorityInfo;

            // Act
            var result = Authority.CreateAuthorityWithEnvironment(authorityInfo, null);

            // Assert
            Assert.AreEqual(authorityInfo.CanonicalAuthority, result.AuthorityInfo.CanonicalAuthority);
        }

        [TestMethod]
        [DataRow(null, TestConstants.Utid)]
        [DataRow(TestConstants.AuthorityCommonTenant, TestConstants.Utid)]
        [DataRow(TestConstants.AuthorityUtid2Tenant, TestConstants.Utid2)]
        public async Task CreateAuthorityForRequestAsync_UsesAccountHostAndResolvedTenantAsync(string requestAuthority, string expectedTenant)
        {
            // Arrange
            _testRequestContext.ServiceBundle.Config.Authority = s_commonAuthority;
            _testRequestContext.ServiceBundle.Config.MultiCloudSupportEnabled = true;
            var account = new Account(TestConstants.s_userIdentifier, "username", "login.microsoftonline.us");
            var requestAuthorityInfo = requestAuthority is null ? null : Authority.CreateAuthority(requestAuthority, true).AuthorityInfo;

            // Act
            var result = await Authority.CreateAuthorityForRequestAsync(_testRequestContext, requestAuthorityInfo, account).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(account.Environment, result.AuthorityInfo.Host);
            Assert.AreEqual(expectedTenant, result.TenantId);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CreateAuthorityForRequestAsync_ValidatesMultiCloudAccountEnvironmentAsync(bool withRequestAuthority)
        {
            // Arrange
            _testRequestContext.ServiceBundle.Config.Authority = s_commonAuthority;
            _testRequestContext.ServiceBundle.Config.MultiCloudSupportEnabled = true;
            var account = new Account(TestConstants.s_userIdentifier, "username", "login.example/tenant");
            var requestAuthority = withRequestAuthority ? s_utidAuthority.AuthorityInfo : null;

            // Act
            var exception = await Assert.ThrowsAsync<ArgumentException>(
                () => Authority.CreateAuthorityForRequestAsync(_testRequestContext, requestAuthority, account)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("environment", exception.ParamName);
        }

        [TestMethod]
        public async Task AuthorityMismatchTestAsync()
        {
            _testRequestContext.ServiceBundle.Config.Authority = s_utidAuthority;
            var ex = await AssertException.TaskThrowsAsync<MsalClientException>(
                () => Authority.CreateAuthorityForRequestAsync(_testRequestContext, s_b2cAuthority.AuthorityInfo, null))
                .ConfigureAwait(false);

            Assert.AreEqual(MsalError.AuthorityTypeMismatch, ex.ErrorCode);
        }

        [TestMethod]
        public async Task DefaultAuthorityDifferentTypeTestAsync()
        {
            _testRequestContext.ServiceBundle.Config.Authority = s_commonAuthority;
            var ex = await Assert.ThrowsAsync<MsalClientException>(
                () => Authority.CreateAuthorityForRequestAsync(_testRequestContext, s_b2cAuthority.AuthorityInfo, null)).ConfigureAwait(false);

            Assert.AreEqual(MsalError.B2CAuthorityHostMismatch, ex.ErrorCode);
        }

        [TestMethod]
        public async Task DifferentHostsAsync()
        {
            _harness.HttpManager.AddInstanceDiscoveryMockHandler();
            _testRequestContext.ServiceBundle.Config.HttpManager = _harness.HttpManager;
            _testRequestContext.ServiceBundle.Config.Authority = s_commonAuthority;
            var ex = await Assert.ThrowsAsync<MsalClientException>(
                () => Authority.CreateAuthorityForRequestAsync(_testRequestContext, s_ppeOrgAuthority.AuthorityInfo, null)).ConfigureAwait(false);
            Assert.AreEqual(MsalError.AuthorityHostMismatch, ex.ErrorCode);

            _harness.HttpManager.AddInstanceDiscoveryMockHandler();
            _testRequestContext.ServiceBundle.Config.Authority = s_ppeOrgAuthority;
            var ex2 = await Assert.ThrowsAsync<MsalClientException>(
              () => Authority.CreateAuthorityForRequestAsync(_testRequestContext, s_commonAuthority.AuthorityInfo, null)).ConfigureAwait(false);
            Assert.AreEqual(MsalError.AuthorityHostMismatch, ex2.ErrorCode);

            _testRequestContext.ServiceBundle.Config.Authority = Authority.CreateAuthority(TestConstants.ADFSAuthority, true);
            var ex3 = await Assert.ThrowsAsync<MsalClientException>(
             () => Authority.CreateAuthorityForRequestAsync(
                 _testRequestContext,
                 AuthorityInfo.FromAdfsAuthority(TestConstants.ADFSAuthority2, true),
                 null)).ConfigureAwait(false);
            Assert.AreEqual(MsalError.AuthorityHostMismatch, ex3.ErrorCode);

            _testRequestContext.ServiceBundle.Config.Authority = Authority.CreateAuthority(TestConstants.B2CAuthority, true);
            var ex4 = await Assert.ThrowsAsync<MsalClientException>(
                () => Authority.CreateAuthorityForRequestAsync(
                   _testRequestContext,
                   AuthorityInfo.FromAuthorityUri(TestConstants.B2CCustomDomain, true),
                   null)).ConfigureAwait(false);
            Assert.AreEqual(MsalError.B2CAuthorityHostMismatch, ex4.ErrorCode);
        }

        [TestMethod]
        public async Task DifferentHostsWithAliasedAuthorityAsync()
        {
            //Checking for aliased authority. Should not throw exception when a developer configures an authority on the application
            //but uses a different authority that is a known alias of the previously configured one.
            //See https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/2736
            _harness.HttpManager.AddInstanceDiscoveryMockHandler(TestConstants.PrefCacheAuthorityCommonTenant);
            _testRequestContext.ServiceBundle.Config.HttpManager = _harness.HttpManager;
            _testRequestContext.ServiceBundle.Config.Authority = s_commonNetAuthority;
            var authority = await Authority.CreateAuthorityForRequestAsync(_testRequestContext, s_commonAuthority.AuthorityInfo).ConfigureAwait(false);
            Assert.AreEqual(s_commonNetAuthority.AuthorityInfo.CanonicalAuthority, authority.AuthorityInfo.CanonicalAuthority);
        }

        [TestMethod]
        public void IsDefaultAuthorityTest()
        {
            Assert.IsTrue(
                Authority.CreateAuthority(ClientApplicationBase.DefaultAuthority)
                .AuthorityInfo.IsDefaultAuthority);

            Assert.IsFalse(s_utidAuthority.AuthorityInfo.IsDefaultAuthority);
            Assert.IsFalse(s_b2cAuthority.AuthorityInfo.IsDefaultAuthority);
        }

        [TestMethod]
        [DataRow(TestConstants.AuthorityCommonTenant, typeof(AadAuthority), "Aad")]
        [DataRow(TestConstants.AuthorityCommonPpeAuthority, typeof(AadAuthority), "Aad")]
        [DataRow(TestConstants.AuthorityConsumersTenant, typeof(AadAuthority), "Aad")]
        [DataRow(TestConstants.AuthorityOrganizationsTenant, typeof(AadAuthority), "Aad")]
        [DataRow(TestConstants.AuthorityGuidTenant, typeof(AadAuthority), "Aad")]
        [DataRow(TestConstants.DstsAuthorityCommon, typeof(DstsAuthority), "Dsts")]
        [DataRow(TestConstants.DstsAuthorityTenantless, typeof(DstsAuthority), "Dsts")]
        [DataRow(TestConstants.ADFSAuthority, typeof(AdfsAuthority), "Adfs")]
        [DataRow(TestConstants.CiamAuthorityMainFormat, typeof(CiamAuthority), "Ciam")]
        public void VerifyConfigAuthorityType(string authorityHost, Type authorityTypeInstance, string authorityType)
        {
            string tenantId = "tenant";

            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithAuthority(authorityHost, tenantId)
                .WithClientSecret("secret")
                .BuildConcrete();

            Assert.IsInstanceOfType(app.ServiceBundle.Config.Authority, authorityTypeInstance);
            Assert.AreEqual(app.AuthorityInfo.AuthorityType.ToString(), authorityType);
        }

        /// <summary>
        /// Regression test for https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/5951
        /// When WithTenantId is called with a real tenant (MSA GUID or "consumers" alias) at request level,
        /// it should be honored regardless of the app-level authority. Only "common" and "organizations"
        /// are truly tenantless and are ignored at request level.
        /// </summary>
        [TestMethod]
        [DataRow(TestConstants.AuthorityUtidTenant, TestConstants.AuthorityConsumerTidTenant, TestConstants.MsaTenantId,
            DisplayName = "AppSpecificTenant_RequestMsaGuid_MsaGuidWins")]
        [DataRow(TestConstants.AuthorityCommonTenant, TestConstants.AuthorityConsumerTidTenant, TestConstants.MsaTenantId,
            DisplayName = "AppCommon_RequestMsaGuid_MsaGuidWins")]
        [DataRow(TestConstants.AuthorityUtidTenant, TestConstants.AuthorityConsumersTenant, TestConstants.Consumers,
            DisplayName = "AppSpecificTenant_RequestConsumersAlias_ConsumersWins")]
        [DataRow(TestConstants.AuthorityCommonTenant, TestConstants.AuthorityConsumersTenant, TestConstants.Consumers,
            DisplayName = "AppCommon_RequestConsumersAlias_ConsumersWins")]
        [DataRow(TestConstants.AuthorityConsumerTidTenant, null, TestConstants.MsaTenantId,
            DisplayName = "AppMsaGuid_NoRequestOverride_MsaGuidUsed")]
        public void WithTenantId_ConsumerGuid_IsHonoredAtRequestLevel(
            string configAuthorityUrl,
            string requestAuthorityUrl,
            string expectedTenantId)
        {
            var configAuthority = Authority.CreateAuthority(configAuthorityUrl, true);
            Authority requestAuthority = requestAuthorityUrl == null
                ? null
                : Authority.CreateAuthority(requestAuthorityUrl, true);

            VerifyAuthority(
                configAuthority: configAuthority,
                requestAuthority: requestAuthority,
                account: null,
                expectedTenantId: expectedTenantId,
                _testRequestContext);
        }

        private static void VerifyAuthority(
            Authority configAuthority,
            Authority requestAuthority,
            IAccount account,
            string expectedTenantId,
            RequestContext requestContext,
            bool multiCloudSupport = false)
        {
            requestContext.ServiceBundle.Config.Authority = configAuthority;
            requestContext.ServiceBundle.Config.MultiCloudSupportEnabled = multiCloudSupport;
            var resultAuthority = Authority.CreateAuthorityForRequestAsync(requestContext, requestAuthority?.AuthorityInfo, account).Result;
            Assert.AreEqual(expectedTenantId, resultAuthority.TenantId);
        }

        [TestMethod]
        public void ValidatedEnvironmentsCache_IsCaseInsensitive()
        {
            // Act - add an uppercase hostname directly into the internal cache
            AuthorityManager.s_validatedEnvironments.TryAdd("LOGIN.MICROSOFTONLINE.COM", 0);

            // Assert - the lowercase variant must be found, proving OrdinalIgnoreCase is in effect.
            // If the comparer were case-sensitive (the default), this would return false and the test
            // would fail, catching any regression where StringComparer.OrdinalIgnoreCase is removed.
            Assert.IsTrue(
                AuthorityManager.s_validatedEnvironments.ContainsKey("login.microsoftonline.com"),
                "s_validatedEnvironments must use OrdinalIgnoreCase — hostnames are case-insensitive.");

            // Verify a completely different host is not found
            Assert.IsFalse(
                AuthorityManager.s_validatedEnvironments.ContainsKey("login.windows.net"),
                "A different host should not be considered validated.");
        }
    }
}
