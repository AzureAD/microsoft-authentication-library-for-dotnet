// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MsalAgentIdentity.LongRunningObo;

namespace Microsoft.Identity.Test.Unit.RequestsTests
{
    /// <summary>
    /// Tests for the reference implementation in .github/skills/msal-agent-long-running-obo:
    /// long-running OBO as an agent identity, whose client assertion is an FMI token of the agent identity blueprint.
    /// </summary>
    [TestClass]
    public class AgentLongRunningOboTests : TestBase
    {
        private const string BlueprintClientId = "blueprint-client-id";
        private const string AgentIdentityClientId = "agent-identity-client-id";
        private const string SessionKey = "user-oid.user-tid.task-1";
        private const string UserToken = "user-token-for-blueprint";
        private const string BlueprintToken = "blueprint-fmi-token";
        private const string TokenEndpoint = TestConstants.AuthorityTestTenant + "oauth2/v2.0/token";

        [TestMethod]
        public async Task StartSession_SendsBlueprintTokenAsClientAssertion_AndCachesTokensUnderSessionKey_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                httpManager.AddInstanceDiscoveryMockHandler();
                AddBlueprintTokenMock(httpManager, BlueprintToken);
                AddOboMock(httpManager, UserToken, BlueprintToken, TestConstants.ATSecret, TestConstants.RTSecret);

                AgentLongRunningOboClient agent = CreateAgent(httpManager, BuildBlueprint(httpManager));

                // Act
                AuthenticationResult started = await agent.StartSessionAsync(UserToken, TestConstants.s_scope, SessionKey).ConfigureAwait(false);
                AuthenticationResult cached = await agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, started.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TestConstants.ATSecret, cached.AccessToken);

                var accessor = GetAgentUserCache(agent).Accessor;
                MsalAccessTokenCacheItem accessToken = accessor.GetAllAccessTokens().Single();
                MsalRefreshTokenCacheItem refreshToken = accessor.GetAllRefreshTokens().Single();
                Assert.AreEqual(AgentIdentityClientId, accessToken.ClientId);
                Assert.AreEqual(SessionKey, accessToken.OboCacheKey);
                Assert.AreEqual(AgentIdentityClientId, refreshToken.ClientId);
                Assert.AreEqual(SessionKey, refreshToken.OboCacheKey);
                Assert.AreEqual(TestConstants.RTSecret, refreshToken.Secret);
            }
        }

        [TestMethod]
        public async Task AcquireToken_RedeemsRefreshToken_AndRenewsBlueprintTokenOnlyWhenExpired_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                httpManager.AddInstanceDiscoveryMockHandler();
                AddBlueprintTokenMock(httpManager, BlueprintToken);
                AddOboMock(httpManager, UserToken, BlueprintToken, "access-token-1", "refresh-token-1");

                ConfidentialClientApplication blueprint = BuildBlueprint(httpManager);
                AgentLongRunningOboClient agent = CreateAgent(httpManager, blueprint);
                await agent.StartSessionAsync(UserToken, TestConstants.s_scope, SessionKey).ConfigureAwait(false);

                // Act: the access token expired; the blueprint token is still cached
                TokenCacheHelper.ExpireAllAccessTokens(GetAgentUserCache(agent));
                AddRefreshTokenMock(httpManager, "refresh-token-1", BlueprintToken, "access-token-2", "refresh-token-2");
                AuthenticationResult refreshed = await agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey).ConfigureAwait(false);

                // Act: the access token and the blueprint token expired
                TokenCacheHelper.ExpireAllAccessTokens(GetAgentUserCache(agent));
                TokenCacheHelper.ExpireAllAccessTokens(blueprint.AppTokenCacheInternal);
                AddBlueprintTokenMock(httpManager, "blueprint-fmi-token-2");
                AddRefreshTokenMock(httpManager, "refresh-token-2", "blueprint-fmi-token-2", "access-token-3", "refresh-token-3");
                AuthenticationResult renewed = await agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey).ConfigureAwait(false);

                // Act: force refresh while the access token is valid
                AddRefreshTokenMock(httpManager, "refresh-token-3", "blueprint-fmi-token-2", "access-token-4", "refresh-token-4");
                AuthenticationResult forced = await agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey, forceRefresh: true).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("access-token-2", refreshed.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, renewed.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("access-token-3", renewed.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, forced.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("access-token-4", forced.AccessToken);

                MsalRefreshTokenCacheItem refreshToken = GetAgentUserCache(agent).Accessor.GetAllRefreshTokens().Single();
                Assert.AreEqual("refresh-token-4", refreshToken.Secret);
                Assert.AreEqual(SessionKey, refreshToken.OboCacheKey);
            }
        }

        [TestMethod]
        public async Task Sessions_OfSameUser_AreIsolated_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                const string otherSessionKey = "user-oid.user-tid.task-2";
                httpManager.AddInstanceDiscoveryMockHandler();
                AddBlueprintTokenMock(httpManager, BlueprintToken);
                AddOboMock(httpManager, UserToken, BlueprintToken, "access-token-1", "refresh-token-1");
                AddOboMock(httpManager, "user-token-2", BlueprintToken, "access-token-2", "refresh-token-2");

                AgentLongRunningOboClient agent = CreateAgent(httpManager, BuildBlueprint(httpManager));
                await agent.StartSessionAsync(UserToken, TestConstants.s_scope, SessionKey).ConfigureAwait(false);
                await agent.StartSessionAsync("user-token-2", TestConstants.s_scope, otherSessionKey).ConfigureAwait(false);

                // The sessions belong to the same user, so their refresh tokens have the same cache key and differ only by session key.
                // Serialize each session to its own distributed cache entry (SuggestedCacheKey); a single shared entry keeps only one of them.
                List<MsalRefreshTokenCacheItem> refreshTokens = GetAgentUserCache(agent).Accessor.GetAllRefreshTokens();
                Assert.HasCount(2, refreshTokens);
                Assert.AreEqual(refreshTokens[0].CacheKey, refreshTokens[1].CacheKey);

                // Act
                bool stopped = await agent.StopSessionAsync(SessionKey).ConfigureAwait(false);
                AuthenticationResult other = await agent.AcquireTokenAsync(TestConstants.s_scope, otherSessionKey).ConfigureAwait(false);
                MsalClientException exception = await AssertException.TaskThrowsAsync<MsalClientException>(
                    () => agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey))
                    .ConfigureAwait(false);

                // Assert
                Assert.IsTrue(stopped);
                Assert.AreEqual(TokenSource.Cache, other.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("access-token-2", other.AccessToken);
                Assert.AreEqual(MsalError.OboCacheKeyNotInCacheError, exception.ErrorCode);
                Assert.IsTrue(AgentLongRunningOboClient.RequiresNewSession(exception));
            }
        }

        [TestMethod]
        public async Task DistributedCache_PartitionedBySuggestedCacheKey_SharesSessionAcrossInstances_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                var store = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var suggestedExpiries = new List<DateTimeOffset?>();

                // Two instances of the service, each with its own blueprint application and in-memory blueprint token cache.
                AgentLongRunningOboClient instanceA = CreateAgent(httpManager, BuildBlueprint(httpManager));
                AgentLongRunningOboClient instanceB = CreateAgent(httpManager, BuildBlueprint(httpManager));
                UseDistributedCache(instanceA.AgentApplication.UserTokenCache, store, suggestedExpiries);
                UseDistributedCache(instanceB.AgentApplication.UserTokenCache, store, suggestedExpiries);

                httpManager.AddInstanceDiscoveryMockHandler();
                AddBlueprintTokenMock(httpManager, "blueprint-fmi-token-a");
                AddOboMock(httpManager, UserToken, "blueprint-fmi-token-a", TestConstants.ATSecret, TestConstants.RTSecret);
                AddBlueprintTokenMock(httpManager, "blueprint-fmi-token-b");
                AddRefreshTokenMock(httpManager, TestConstants.RTSecret, "blueprint-fmi-token-b", TestConstants.ATSecret2, TestConstants.RTSecret2);

                // Act
                await instanceA.StartSessionAsync(UserToken, TestConstants.s_scope, SessionKey).ConfigureAwait(false);
                AuthenticationResult cachedOnB = await instanceB.AcquireTokenAsync(TestConstants.s_scope, SessionKey).ConfigureAwait(false);
                AuthenticationResult refreshedOnB = await instanceB.AcquireTokenAsync(TestConstants.s_scope, SessionKey, forceRefresh: true).ConfigureAwait(false);
                AuthenticationResult cachedOnA = await instanceA.AcquireTokenAsync(TestConstants.s_scope, SessionKey).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.Cache, cachedOnB.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TestConstants.ATSecret, cachedOnB.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, refreshedOnB.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TestConstants.ATSecret2, refreshedOnB.AccessToken);
                Assert.AreEqual(TokenSource.Cache, cachedOnA.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TestConstants.ATSecret2, cachedOnA.AccessToken);

                Assert.AreEqual(SessionKey, store.Keys.Single());

                // MSAL does not suggest an expiry for long-running OBO, so distributed entries need an absolute expiration.
                Assert.IsNotEmpty(suggestedExpiries);
                Assert.IsTrue(suggestedExpiries.All(expiry => expiry is null));
            }
        }

        [TestMethod]
        public async Task AcquireToken_SessionStartedByAnotherClientId_RequiresNewSession_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                var store = new Dictionary<string, byte[]>(StringComparer.Ordinal);

                // A session that an application with a different client ID started before moving to the agent identity.
                ConfidentialClientApplication previousApplication = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .WithAuthority(TestConstants.AuthorityTestTenant)
                    .WithHttpManager(httpManager)
                    .BuildConcrete();
                UseDistributedCache(previousApplication.UserTokenCache, store);

                AgentLongRunningOboClient agent = CreateAgent(httpManager, BuildBlueprint(httpManager));
                UseDistributedCache(agent.AgentApplication.UserTokenCache, store);

                httpManager.AddInstanceDiscoveryMockHandler();
                AddTokenEndpointMock(
                    httpManager,
                    new Dictionary<string, string>
                    {
                        { OAuth2Parameter.ClientId, TestConstants.ClientId },
                        { OAuth2Parameter.GrantType, OAuth2GrantType.JwtBearer },
                    },
                    TestConstants.ATSecret,
                    TestConstants.RTSecret);

                string previousSessionKey = SessionKey;
                await previousApplication
                    .InitiateLongRunningProcessInWebApi(TestConstants.s_scope, UserToken, ref previousSessionKey)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Act
                MsalClientException exception = await AssertException.TaskThrowsAsync<MsalClientException>(
                    () => agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey))
                    .ConfigureAwait(false);

                // Assert
                Assert.IsTrue(store.ContainsKey(SessionKey));
                Assert.AreEqual(MsalError.OboCacheKeyNotInCacheError, exception.ErrorCode);
                Assert.IsTrue(AgentLongRunningOboClient.RequiresNewSession(exception));
            }
        }

        [TestMethod]
        public async Task AcquireToken_RefreshTokenRejected_RequiresNewSession_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                httpManager.AddInstanceDiscoveryMockHandler();
                AddBlueprintTokenMock(httpManager, BlueprintToken);
                AddOboMock(httpManager, UserToken, BlueprintToken, TestConstants.ATSecret, TestConstants.RTSecret);

                AgentLongRunningOboClient agent = CreateAgent(httpManager, BuildBlueprint(httpManager));
                await agent.StartSessionAsync(UserToken, TestConstants.s_scope, SessionKey).ConfigureAwait(false);
                TokenCacheHelper.ExpireAllAccessTokens(GetAgentUserCache(agent));

                httpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedUrl = TokenEndpoint,
                    ExpectedMethod = HttpMethod.Post,
                    ExpectedPostData = new Dictionary<string, string>
                    {
                        { OAuth2Parameter.GrantType, OAuth2GrantType.RefreshToken },
                        { OAuth2Parameter.RefreshToken, TestConstants.RTSecret },
                    },
                    ResponseMessage = MockHelpers.CreateInvalidGrantTokenResponseMessage()
                });

                // Act
                MsalUiRequiredException exception = await AssertException.TaskThrowsAsync<MsalUiRequiredException>(
                    () => agent.AcquireTokenAsync(TestConstants.s_scope, SessionKey))
                    .ConfigureAwait(false);

                // Assert
                Assert.IsTrue(AgentLongRunningOboClient.RequiresNewSession(exception));
            }
        }

        private static ConfidentialClientApplication BuildBlueprint(MockHttpManager httpManager)
        {
            return ConfidentialClientApplicationBuilder
                .Create(BlueprintClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithAuthority(TestConstants.AuthorityTestTenant)
                .WithHttpManager(httpManager)
                .BuildConcrete();
        }

        private static AgentLongRunningOboClient CreateAgent(MockHttpManager httpManager, IConfidentialClientApplication blueprint)
        {
            return new AgentLongRunningOboClient(
                blueprint,
                AgentIdentityClientId,
                TestConstants.AuthorityTestTenant,
                builder => builder.WithHttpManager(httpManager));
        }

        private static ITokenCacheInternal GetAgentUserCache(AgentLongRunningOboClient agent)
        {
            return ((ConfidentialClientApplication)agent.AgentApplication).UserTokenCacheInternal;
        }

        private static void AddBlueprintTokenMock(MockHttpManager httpManager, string blueprintToken)
        {
            MockHttpMessageHandler handler = httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(
                token: blueprintToken,
                expectedPostData: new Dictionary<string, string>
                {
                    { OAuth2Parameter.ClientId, BlueprintClientId },
                    { OAuth2Parameter.GrantType, OAuth2GrantType.ClientCredentials },
                    { OAuth2Parameter.Scope, AgentLongRunningOboClient.TokenExchangeScope },
                    { OAuth2Parameter.FmiPath, AgentIdentityClientId },
                });

            handler.ExpectedUrl = TokenEndpoint;
        }

        private static void AddOboMock(MockHttpManager httpManager, string userToken, string blueprintToken, string accessToken, string refreshToken)
        {
            AddTokenEndpointMock(
                httpManager,
                new Dictionary<string, string>
                {
                    { OAuth2Parameter.ClientId, AgentIdentityClientId },
                    { OAuth2Parameter.ClientAssertionType, OAuth2AssertionType.JwtBearer },
                    { OAuth2Parameter.ClientAssertion, blueprintToken },
                    { OAuth2Parameter.GrantType, OAuth2GrantType.JwtBearer },
                    { OAuth2Parameter.Assertion, userToken },
                    { OAuth2Parameter.RequestedTokenUse, OAuth2RequestedTokenUse.OnBehalfOf },
                    { OAuth2Parameter.Scope, TestConstants.ScopeStr + " openid profile offline_access" },
                },
                accessToken,
                refreshToken);
        }

        private static void AddRefreshTokenMock(MockHttpManager httpManager, string refreshToken, string blueprintToken, string newAccessToken, string newRefreshToken)
        {
            AddTokenEndpointMock(
                httpManager,
                new Dictionary<string, string>
                {
                    { OAuth2Parameter.ClientId, AgentIdentityClientId },
                    { OAuth2Parameter.ClientAssertionType, OAuth2AssertionType.JwtBearer },
                    { OAuth2Parameter.ClientAssertion, blueprintToken },
                    { OAuth2Parameter.GrantType, OAuth2GrantType.RefreshToken },
                    { OAuth2Parameter.RefreshToken, refreshToken },
                },
                newAccessToken,
                newRefreshToken);
        }

        private static void AddTokenEndpointMock(MockHttpManager httpManager, Dictionary<string, string> expectedPostData, string accessToken, string refreshToken)
        {
            httpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedUrl = TokenEndpoint,
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = expectedPostData,
                ResponseMessage = MockHelpers.CreateSuccessTokenResponseMessage(
                    TestConstants.UniqueId,
                    TestConstants.DisplayableId,
                    TestConstants.s_scope.ToArray(),
                    accessToken: accessToken,
                    refreshToken: refreshToken)
            });
        }

        // Same partitioning as a distributed token cache adapter: one entry per SuggestedCacheKey, which is the session key.
        private static void UseDistributedCache(ITokenCache tokenCache, Dictionary<string, byte[]> store, List<DateTimeOffset?> suggestedExpiries = null)
        {
            tokenCache.SetBeforeAccess(args =>
            {
                store.TryGetValue(args.SuggestedCacheKey, out byte[] data);
                args.TokenCache.DeserializeMsalV3(data, shouldClearExistingCache: true);
            });

            tokenCache.SetAfterAccess(args =>
            {
                if (!args.HasStateChanged)
                {
                    return;
                }

                suggestedExpiries?.Add(args.SuggestedCacheExpiry);

                if (args.HasTokens)
                {
                    store[args.SuggestedCacheKey] = args.TokenCache.SerializeMsalV3();
                }
                else
                {
                    store.Remove(args.SuggestedCacheKey);
                }
            });
        }
    }
}
