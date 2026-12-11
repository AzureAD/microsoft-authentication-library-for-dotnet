// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Test.Integration.Infrastructure;
using Microsoft.Identity.Test.LabInfrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Test.Common.Core.Helpers;


namespace Microsoft.Identity.Test.Integration.HeadlessTests
{
    [TestClass]
    public class SilentAuthTests
    {
        private static readonly string[] s_scopes = { "User.Read" };

        /// <summary>
        /// Initialized by MSTest (do not make private or readonly)
        /// </summary>
        public TestContext TestContext { get; set; }

        private IConfidentialClientApplication _userClient;

        [TestInitialize]
        public void TestInitialize()
        {
            ApplicationBase.ResetStateForTest();
        }

        [TestMethod]
        public async Task SilentAuth_ForceRefresh_Async()
        {
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserPublicCloud).ConfigureAwait(false);
            var app = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.AppS2S).ConfigureAwait(false);

            _userClient = UserFicTestHelper.CreateClientBuilder(app.AppId)
                .WithTestLogging()
                .Build();

            Trace.WriteLine("Part 1 - Acquire a token with UserFIC");
            AuthenticationResult authResult = await UserFicTestHelper
                .AcquireTokenAsync(_userClient, s_scopes, user)
                .ConfigureAwait(false);

            await ValidateAuthResultAsync(authResult, user).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task SilentAuth_TokenCacheRemainsPersistent_Async()
        {
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserPublicCloud).ConfigureAwait(false);
            var app = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.AppS2S).ConfigureAwait(false);
            string cacheFilePath = null;

            try
            {
                cacheFilePath = Path.GetTempFileName();

                var userClient1 = UserFicTestHelper.CreateClientBuilder(app.AppId)
                   .WithTestLogging()
                   .Build();

                SetCacheSerializationToFile(userClient1, cacheFilePath);

                AuthenticationResult authResult = await UserFicTestHelper
                    .AcquireTokenAsync(userClient1, s_scopes, user)
                    .ConfigureAwait(false);

                MsalAssert.AssertAuthResult(authResult, user);
                Assert.AreEqual(
                   $"https://login.microsoftonline.com/{user.TenantId}/oauth2/v2.0/token",
                   authResult.AuthenticationResultMetadata.TokenEndpoint);

                // simulate a restart by creating a new client
                var userClient2 = UserFicTestHelper.CreateClientBuilder(app.AppId)
                 .WithTestLogging()
                 .Build();

                SetCacheSerializationToFile(userClient2, cacheFilePath);

                var account = await userClient2.GetAccountAsync(authResult.Account.HomeAccountId.Identifier).ConfigureAwait(false);
                Assert.IsNotNull(account, "The original account must survive cache serialization.");
                authResult = await userClient2.AcquireTokenSilent(s_scopes, account)
                  .WithTenantId(user.TenantId)
                  .ExecuteAsync()
                  .ConfigureAwait(false);

                MsalAssert.AssertAuthResult(authResult, user);
                Assert.AreEqual(TokenSource.Cache, authResult.AuthenticationResultMetadata.TokenSource);
            }
            finally
            {
                if (cacheFilePath != null && File.Exists(cacheFilePath))
                {
                    File.Delete(cacheFilePath);
                }
            }
        }

        private async Task ValidateAuthResultAsync(
            AuthenticationResult authResult,
            UserConfig user)
        {
            MsalAssert.AssertAuthResult(authResult, user);
            var at1 = authResult.AccessToken;

            Trace.WriteLine("Part 2 - Acquire a token silently, with forceRefresh = true");
            Assert.IsFalse(string.IsNullOrWhiteSpace(authResult.AccessToken));
            IAccount account = (await ((IClientApplicationBase)_userClient).GetAccountsAsync().ConfigureAwait(false)).Single();

            authResult = await _userClient.AcquireTokenSilent(s_scopes, account)
                .WithForceRefresh(true)
                .ExecuteAsync()
                .ConfigureAwait(false);
            MsalAssert.AssertAuthResult(authResult, user);
            var at2 = authResult.AccessToken;

            string tenantId = user.UserType == LabConstants.UserTypeMSA ?
                Constants.MsaTenantId :
                user.TenantId;

            Assert.AreEqual(
                 $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token",
                 authResult.AuthenticationResultMetadata.TokenEndpoint);

            Trace.WriteLine("Part 3 - Resolve the cached account and force another refresh");
            account = await _userClient.GetAccountAsync(account.HomeAccountId.Identifier).ConfigureAwait(false);
            Assert.IsNotNull(account);
            authResult = await _userClient.AcquireTokenSilent(s_scopes, account)
               .WithForceRefresh(true)
               .ExecuteAsync()
               .ConfigureAwait(false);
            MsalAssert.AssertAuthResult(authResult, user);
            var at3 = authResult.AccessToken;

            tenantId = user.UserType == LabConstants.UserTypeMSA ?
               Constants.MsaTenantId :
               user.TenantId;

            Assert.IsFalse(at1.Equals(at2, System.StringComparison.InvariantCultureIgnoreCase));
            Assert.IsFalse(at1.Equals(at3, System.StringComparison.InvariantCultureIgnoreCase));
            Assert.IsFalse(at2.Equals(at3, System.StringComparison.InvariantCultureIgnoreCase));
            Assert.AreEqual(TokenSource.IdentityProvider, authResult.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(
                $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token",
                authResult.AuthenticationResultMetadata.TokenEndpoint);

        }

        private static void SetCacheSerializationToFile(IConfidentialClientApplication client, string filePath)
        {
            client.UserTokenCache.SetBeforeAccess(notificationArgs =>
            {
                notificationArgs.TokenCache.DeserializeMsalV3(File.Exists(filePath)
                    ? File.ReadAllBytes(filePath)
                    : null);
            });

            client.UserTokenCache.SetAfterAccess(notificationArgs =>
            {
                // if the access operation resulted in a cache update
                if (notificationArgs.HasStateChanged)
                {
                    // reflect changes in the persistent store
                    File.WriteAllBytes(filePath, notificationArgs.TokenCache.SerializeMsalV3());
                }
            });
        }
    }
}
