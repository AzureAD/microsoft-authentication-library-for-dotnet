// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.LabInfrastructure;
using Microsoft.Identity.Test.Unit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Identity.Test.Common.Core.Helpers;

namespace Microsoft.Identity.Test.Integration.HeadlessTests
{
    /// <summary>
    /// Tests for customer identity and access management (CIAM).
    /// </summary>
    /// <remarks>
    /// Custom user domain (CUD): <c>https://login.{customhost}}.com/{tenant}/v2.0/</c>.
    /// Standard: <c>https://{tenant}.ciamlogin.com</c>, <c>https://{tenant}.ciamlogin.com/{tenant}</c>, <c>https://{tenant}.ciamlogin.com/{tenantGuid}</c>
    /// </remarks>
    [TestClass]
    public class CiamIntegrationTests
    {
        private readonly string[] _ciamScopes = new[] { TestConstants.DefaultGraphScope };
        private const string _ciamRedirectUri = "http://localhost";

        [RunOn(SkipConditions.OneBranchBuild)]
        [Ignore("Temporarily disabled while CIAM test tenant login is blocked. Re-enable after tenant access is restored.")]
        public async Task ClientCredentialCiam_WithClientCredentials_ReturnsValidTokens()
        {
            string authority;
            //Get lab details
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserCiam).ConfigureAwait(false);
            var app = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.MsalAppCiam).ConfigureAwait(false);

            //https://tenantName.ciamlogin.com/
            authority = string.Format("https://{0}.ciamlogin.com/", user.LabName);
            await RunCiamCCATest(authority, app.AppId).ConfigureAwait(false);

            //https://tenantName.ciamlogin.com/tenantName.onmicrosoft.com
            authority = string.Format("https://{0}.ciamlogin.com/{1}.onmicrosoft.com", user.LabName, user.LabName);
            await RunCiamCCATest(authority, app.AppId).ConfigureAwait(false);

            //https://tenantName.ciamlogin.com/tenantGuid
            authority = string.Format("https://{0}.ciamlogin.com/{1}", user.LabName, user.TenantId);
            await RunCiamCCATest(authority, app.AppId).ConfigureAwait(false);

            //Ciam CUD
            authority = "https://login.msidlabsciam.com/fe362aec-5d43-45d1-b730-9755e60dc3b9/v2.0/";
            string ciamClient = "b244c86f-ed88-45bf-abda-6b37aa482c79";
            await RunCiamCCATest(authority, ciamClient, true).ConfigureAwait(false);
        }

        private async Task RunCiamCCATest(string authority, string appId, bool useOidcAuthority = false)
        {
            //Acquire tokens
            var msalConfidentialClientBuilder = ConfidentialClientApplicationBuilder
                .Create(appId)
                .WithCertificate(CertificateHelper.FindCertificateByName(TestConstants.AutomationTestCertName))
                .WithExperimentalFeatures();

            if (useOidcAuthority)
            {
                msalConfidentialClientBuilder.WithOidcAuthority(authority);
            }
            else
            {
                msalConfidentialClientBuilder.WithAuthority(authority);
            }

            var msalConfidentialClient = msalConfidentialClientBuilder.Build();

            var result = await msalConfidentialClient
                .AcquireTokenForClient(new[] { TestConstants.DefaultGraphScope })
                .ExecuteAsync()
                .ConfigureAwait(false);

            Assert.IsNotNull(result.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);

            //Fetch cached tokens
            result = await msalConfidentialClient
                .AcquireTokenForClient(_ciamScopes)
                .ExecuteAsync()
                .ConfigureAwait(false);

            Assert.IsNotNull(result.AccessToken);
            Assert.AreEqual(TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
        }

        [RunOn(SkipConditions.OneBranchBuild)]
        [Ignore("Temporarily disabled while CIAM test tenant login is blocked. Re-enable after tenant access is restored.")]
        [TestCategory("ManualMfa")]
        public async Task OBOCiam_CustomDomain_ReturnsValidTokens()
        {
            string authorityCud = "https://login.msidlabsciam.com/fe362aec-5d43-45d1-b730-9755e60dc3b9/v2.0/";
            string ciamWebApi = "634de702-3173-4a71-b336-a4fab786a479";

            //Get lab details
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserCiam).ConfigureAwait(false);
            var app = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.MsalAppCiam).ConfigureAwait(false);

            //Acquire tokens
            var msalPublicClient = PublicClientApplicationBuilder
                .Create(app.AppId)
                .WithAuthority(app.Authority, false)
                .WithRedirectUri(app.RedirectUri)
                .Build();

            // Manual MFA: use -- MSTest.CaptureTraceOutput=false to see the device-code prompt.
            var result = await msalPublicClient
                .AcquireTokenWithDeviceCode(new[] { app.DefaultScopes }, deviceCode =>
                {
                    Console.WriteLine(deviceCode.Message);
                    return Task.CompletedTask;
                })
                .ExecuteAsync()
                .ConfigureAwait(false);

            Assert.IsNotNull(result.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.IsTrue(
                string.Equals(user.Upn, result.Account.Username, StringComparison.OrdinalIgnoreCase),
                $"Sign in as the configured CIAM user {user.Upn}.");

            var userAssertion = new UserAssertion(result.AccessToken);
            string atHash = userAssertion.AssertionHash;

            //Acquire tokens for OBO
            var msalConfidentialClient = ConfidentialClientApplicationBuilder
                .Create(ciamWebApi)
                .WithCertificate(CertificateHelper.FindCertificateByName(TestConstants.AutomationTestCertName))
                .WithAuthority(authorityCud, false)
                .WithRedirectUri(_ciamRedirectUri)
                .BuildConcrete();

            var userCacheRecorder = msalConfidentialClient.UserTokenCache.RecordAccess();

            var resultObo = await msalConfidentialClient.AcquireTokenOnBehalfOf(new[] { "User.Read" }, userAssertion)
                                  .ExecuteAsync(CancellationToken.None)
                                  .ConfigureAwait(false);

            Assert.IsNotNull(resultObo.AccessToken);
            Assert.IsFalse(userCacheRecorder.LastAfterAccessNotificationArgs.IsApplicationCache);
            Assert.IsTrue(userCacheRecorder.LastAfterAccessNotificationArgs.HasTokens);
            Assert.AreEqual(atHash, userCacheRecorder.LastAfterAccessNotificationArgs.SuggestedCacheKey);
            Assert.AreEqual(TokenSource.IdentityProvider, resultObo.AuthenticationResultMetadata.TokenSource);

            //Fetch cached tokens
            resultObo = await msalConfidentialClient.AcquireTokenOnBehalfOf(new[] { "User.Read" }, userAssertion)
                                  .ExecuteAsync(CancellationToken.None)
                                  .ConfigureAwait(false);

            Assert.IsNotNull(resultObo.AccessToken);
            Assert.IsFalse(userCacheRecorder.LastAfterAccessNotificationArgs.IsApplicationCache);
            Assert.IsTrue(userCacheRecorder.LastAfterAccessNotificationArgs.HasTokens);
            Assert.AreEqual(atHash, userCacheRecorder.LastAfterAccessNotificationArgs.SuggestedCacheKey);
            Assert.AreEqual(TokenSource.Cache, resultObo.AuthenticationResultMetadata.TokenSource);
        }

        [RunOn(SkipConditions.OneBranchBuild)]
        [Ignore("Temporarily disabled while CIAM test tenant login is blocked. Re-enable after tenant access is restored.")]
        public async Task WithOidcAuthority_ValidatesIssuerSuccessfully()
        {
            //Get lab details
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserCiam).ConfigureAwait(false);
            var app = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.MsalAppCiam).ConfigureAwait(false);

            //Test with standard and CUD CIAM authorities
            string[] authorities =
            {
                string.Format("https://{0}.ciamlogin.com/{1}/v2.0/", user.TenantId, user.TenantId),
                string.Format("https://login.msidlabsciam.com/{0}/v2.0/", user.TenantId)
            };

            foreach (var authority in authorities)
            {
                await RunCiamCCATest(authority, app.AppId, true).ConfigureAwait(false);
            }
        }

        private string GetCiamSecret()
        {
            KeyVaultSecretsProvider provider = new KeyVaultSecretsProvider();
            return provider.GetSecretByName("msidlabciam2-cc").Value;
        }
    }
}
