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

            // The same cache-test application must have a confidential credential and user FIC bindings.
            // Supply these inputs securely from CI; never use LabUserData.Password for app authentication.
            private static async Task<AuthenticationResult> AcquireUserFicTokenAsync(
                LabUserData user,
                string[] scopes,
                TestInputData testInputData)
            {
                string assertion = GetRequiredEnvironmentVariable(
                    $"MSAL_TEST_USER_FIC_ASSERTION_{user.TenantId.Replace("-", "").ToUpperInvariant()}");
                string clientSecret = GetRequiredEnvironmentVariable(
                    $"MSAL_TEST_USER_FIC_CLIENT_SECRET_{user.ClientId.Replace("-", "").ToUpperInvariant()}");
                var client = ConfidentialClientApplicationBuilder.Create(user.ClientId)
                    .WithAuthority(user.Authority)
                    .WithClientSecret(clientSecret)
                    .WithExperimentalFeatures(true)
                    .Build();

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

            private static string GetRequiredEnvironmentVariable(string variableName)
            {
                string value = Environment.GetEnvironmentVariable(variableName);
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new InvalidOperationException(
                        $"Noninteractive UserFIC setup is missing. Provision the application credential and user FIC binding, " +
                        $"then supply {variableName} securely from CI.");
                }

                return value;
            }
        }
    }
}
