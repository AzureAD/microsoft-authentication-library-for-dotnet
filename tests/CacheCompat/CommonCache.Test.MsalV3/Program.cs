// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommonCache.Test.Common;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.Integration.Infrastructure;

namespace CommonCache.Test.MsalV2
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            new MsalV3CacheExecutor().Execute(args);
        }

        private class MsalV3CacheExecutor : AbstractCacheExecutor
        {
            /// <inheritdoc/>
            protected override async Task<IEnumerable<CacheExecutorAccountResult>> InternalExecuteAsync(TestInputData testInputData)
            {
                string resource = TestInputData.MsGraph;
                string[] scopes = new[]
                {
                    resource + "/user.read"
                };

                var results = new List<CacheExecutorAccountResult>();

                foreach (var labUserData in testInputData.LabUserDatas)
                {
                    var app = PublicClientApplicationBuilder
                       .Create(labUserData.ClientId)
                       .WithAuthority(new Uri(labUserData.Authority), true)
                       .WithLogging((LogLevel level, string message, bool containsPii) =>
                       {
                           Console.WriteLine("{0}: {1}", level, message);
                       })
                       .Build();

                    FileBasedTokenCacheHelper.ConfigureUserCache(
                        testInputData.StorageType,
                        app.UserTokenCache,
                        CommonCacheTestUtils.MsalV2CacheFilePath,
                        CommonCacheTestUtils.MsalV3CacheFilePath);

                    IEnumerable<IAccount> accounts = await app.GetAccountsAsync().ConfigureAwait(false);

                    IAccount accountToReference = accounts.FirstOrDefault(x => x.Username.Equals(labUserData.Upn, StringComparison.OrdinalIgnoreCase));

                    try
                    {
                        var result = await app
                            .AcquireTokenSilent(scopes, accountToReference)                            
                            .WithForceRefresh(false)
                            .ExecuteAsync(CancellationToken.None)
                            .ConfigureAwait(false);

                        Console.WriteLine($"got token for '{result.Account.Username}' from the cache");

                        results.Add(new CacheExecutorAccountResult(labUserData.Upn, result.Account.Username, true));
                    }
                    catch (MsalUiRequiredException)
                    {
                        var result = await AcquireUserFicTokenAsync(labUserData, scopes, testInputData).ConfigureAwait(false);

                        if (!string.Equals(result.Account.Username, labUserData.Upn, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException($"UserFIC must return the configured cache-compat user {labUserData.Upn}.");
                        }

                        if (string.IsNullOrWhiteSpace(result.AccessToken))
                        {
                            throw new InvalidOperationException("The UserFIC bootstrap did not return an access token.");
                        }

                        Console.WriteLine($"got token for '{result.Account.Username}' without the cache");
                        results.Add(new CacheExecutorAccountResult(labUserData.Upn, result.Account.Username, false));
                    }
                }

                return results;
            }

            // The original cache-test app must trust the lab certificate, and the original user must
            // have a FIC matching the lab assertion. CI already installs this certificate.
            private static async Task<AuthenticationResult> AcquireUserFicTokenAsync(
                LabUserData user,
                string[] scopes,
                TestInputData testInputData)
            {
                string assertion = await UserFicLabAuthentication.GetUserAssertionAsync(user.TenantId)
                    .ConfigureAwait(false);
                var builder = UserFicLabAuthentication.CreateCertificateClientBuilder(
                    user.ClientId, new Uri(user.Authority).GetLeftPart(UriPartial.Authority), user.TenantId);
                if (string.Equals(user.TenantId, UserFicLabAuthentication.TenantId, StringComparison.OrdinalIgnoreCase))
                {
                    builder.WithExtraQueryParameters(new Dictionary<string, (string value, bool includeInCacheKey)>
                    {
                        { "slice", ("first", false) }
                    });
                }

                var client = builder.Build();

                FileBasedTokenCacheHelper.ConfigureUserCache(
                    testInputData.StorageType,
                    client.UserTokenCache,
                    CommonCacheTestUtils.MsalV2CacheFilePath,
                    CommonCacheTestUtils.MsalV3CacheFilePath);

                return await ((IByUserFederatedIdentityCredential)client)
                    .AcquireTokenByUserFederatedIdentityCredential(scopes, user.Upn, assertion)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }

        }
    }
}
