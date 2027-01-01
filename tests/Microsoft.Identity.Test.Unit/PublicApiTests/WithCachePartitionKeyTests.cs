// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.PublicApiTests
{
    [TestClass]
    public class WithCachePartitionKeyTests
    {
        [TestMethod]
        public async Task WithCachePartitionKey_PopulatesCacheKeyComponents_Async()
        {
            // Arrange
            const string cachePartitionKey = "partition_key";
            const string cachePartitionValue = "partition_value";

            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                .WithClientSecret(TestConstants.ClientSecret)
                .BuildConcrete();

            var builder = app.AcquireTokenForClient(TestConstants.s_scope)
                .WithCachePartitionKey(cachePartitionKey, cachePartitionValue);

            // Act
            var commonParameters = GetCommonParameters(builder);

            // Assert
            Assert.IsNotNull(commonParameters.CacheKeyComponents);
            Assert.HasCount(1, commonParameters.CacheKeyComponents);
            Assert.IsTrue(commonParameters.CacheKeyComponents.ContainsKey(cachePartitionKey));
            var cachedValue = await commonParameters.CacheKeyComponents[cachePartitionKey](CancellationToken.None)
                .ConfigureAwait(false);
            Assert.AreEqual(cachePartitionValue, cachedValue);
            Assert.IsNull(commonParameters.ExtraQueryParameters);
        }

        [TestMethod]
        public async Task WithCachePartitionKey_DoesNotAddToExtraQueryParameters_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                const string cachePartitionKey = "partition_key";
                const string cachePartitionValue = "partition_value";

                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .WithHttpManager(httpManager)
                    .WithInstanceDiscovery(false)
                    .BuildConcrete();

                var handler = httpManager.AddSuccessTokenResponseMockHandlerForPost();
                handler.UnExpectedPostData = new Dictionary<string, string>
                {
                    { cachePartitionKey, null }
                };

                // Act
                var result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                    .WithCachePartitionKey(cachePartitionKey, cachePartitionValue)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert
                Assert.IsNotNull(result);
                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            }
        }

        [TestMethod]
        public void WithCachePartitionKey_ThrowsOnNullOrEmptyKey()
        {
            // Arrange
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                .WithClientSecret(TestConstants.ClientSecret)
                .BuildConcrete();

            var builder = app.AcquireTokenForClient(TestConstants.s_scope);

            // Act
            ArgumentNullException nullKeyException = AssertException.Throws<ArgumentNullException>(() => builder.WithCachePartitionKey(null, "value"));
            ArgumentException emptyKeyException = AssertException.Throws<ArgumentException>(() => builder.WithCachePartitionKey(string.Empty, "value"));

            // Assert
            Assert.AreEqual("key", nullKeyException.ParamName);
            Assert.AreEqual("key", emptyKeyException.ParamName);
        }

        [TestMethod]
        public void WithCachePartitionKey_ThrowsOnNullValue()
        {
            // Arrange
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                .WithClientSecret(TestConstants.ClientSecret)
                .BuildConcrete();

            var builder = app.AcquireTokenForClient(TestConstants.s_scope);

            // Act
            ArgumentNullException exception = AssertException.Throws<ArgumentNullException>(() => builder.WithCachePartitionKey("key", null));

            // Assert
            Assert.AreEqual("value", exception.ParamName);
        }

        [TestMethod]
        public void WithCachePartitionKey_PartitionRefreshToken_StickyAcrossChainedCalls()
        {
            // Arrange
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                .WithClientSecret(TestConstants.ClientSecret)
                .BuildConcrete();

            // Act: first call enables RT partition, second call adds another key without it
            var builder = app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                .WithCachePartitionKey("k1", "v1", partitionRefreshToken: true)
                .WithCachePartitionKey("k2", "v2");

            // Assert: PartitionRefreshToken must remain true
            var commonParameters = GetCommonParameters(builder);
            Assert.IsTrue(commonParameters.PartitionRefreshToken,
                "PartitionRefreshToken must stay true once set, even if a later call omits it");
            Assert.HasCount(2, commonParameters.CacheKeyComponents);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task WithCachePartitionKey_OnlySelectedKeysPartitionRefreshTokensAsync(bool reverseOrder)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            byte[] serializedCache = null;
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityHomeTenant)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithHttpManager(httpManager)
                .WithInstanceDiscovery(false)
                .BuildConcrete();
            app.UserTokenCache.SetAfterAccess(args => serializedCache = args.TokenCache.SerializeMsalV3());
            httpManager.AddSuccessTokenResponseMockHandlerForPost(authority: TestConstants.AuthorityHomeTenant);
            var request = app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode);
            if (reverseOrder)
            {
                request.WithCachePartitionKey("other", "B")
                    .WithCachePartitionKey("session", "A", partitionRefreshToken: true);
            }
            else
            {
                request.WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                    .WithCachePartitionKey("other", "B");
            }

            // Act
            var session = await request.ExecuteAsync().ConfigureAwait(false);

            // Assert
            var accessToken = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single();
            CollectionAssert.AreEquivalent(new[] { "session", "other" }, accessToken.AdditionalCacheKeyComponents.Keys.ToArray());
            var refreshToken = app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single();
            CollectionAssert.AreEquivalent(new[] { "session" }, refreshToken.AdditionalCacheKeyComponents.Keys.ToArray());
            Assert.AreEqual("A", refreshToken.AdditionalCacheKeyComponents["session"]);

            var restarted = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(TestConstants.AuthorityHomeTenant)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithHttpManager(httpManager)
                .WithInstanceDiscovery(false)
                .BuildConcrete();
            restarted.UserTokenCache.SetBeforeAccess(args => args.TokenCache.DeserializeMsalV3(serializedCache, shouldClearExistingCache: true));
            restarted.UserTokenCache.SetAfterAccess(args => serializedCache = args.TokenCache.SerializeMsalV3());
            var handler = httpManager.AddSuccessTokenResponseMockHandlerForPost(authority: TestConstants.AuthorityHomeTenant);
            handler.ExpectedPostData = new Dictionary<string, string>
            {
                [OAuth2Parameter.GrantType] = OAuth2GrantType.RefreshToken,
                [OAuth2Parameter.RefreshToken] = refreshToken.Secret
            };

            var refreshed = await restarted.AcquireTokenSilent(TestConstants.s_scope, session.Account)
                .WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                .WithCachePartitionKey("other", "C")
                .ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
            Assert.IsNotNull(handler.ActualRequestMessage);
            Assert.HasCount(2, restarted.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
            CollectionAssert.AreEquivalent(new[] { "session" }, restarted.UserTokenCacheInternal.Accessor
                .GetAllRefreshTokens().Single().AdditionalCacheKeyComponents.Keys.ToArray());

            var cached = await restarted.AcquireTokenSilent(TestConstants.s_scope, session.Account)
                .WithCachePartitionKey("other", "C")
                .WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);

            await Assert.ThrowsAsync<MsalUiRequiredException>(() => restarted.AcquireTokenSilent(TestConstants.s_scope, session.Account)
                .WithCachePartitionKey("session", "different-session", partitionRefreshToken: true)
                .WithCachePartitionKey("other", "C")
                .ExecuteAsync()).ConfigureAwait(false);
        }

        private static AcquireTokenCommonParameters GetCommonParameters(object builder)
        {
            Type currentType = builder.GetType();

            while (currentType != null)
            {
                var commonParametersProperty = currentType.GetProperty(
                    "CommonParameters",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (commonParametersProperty != null)
                {
                    return (AcquireTokenCommonParameters)commonParametersProperty.GetValue(builder);
                }

                currentType = currentType.BaseType;
            }

            Assert.Fail("CommonParameters property was not found on the builder.");
            return null;
        }
    }
}
