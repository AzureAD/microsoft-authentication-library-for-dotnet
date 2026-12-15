// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.AppTokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheTests
{
    [TestClass]
    public class AppTokenStoreTests : TestBase
    {
        private const string ScopeA = "api://resource-a/.default";
        private const string OtherTenant = "0c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f";

        [TestMethod]
        public async Task SecondCall_IsServedFromMemory_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint);
            AuthenticationResult first = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Act
            AuthenticationResult second = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(CacheLevel.L1Cache, second.AuthenticationResultMetadata.CacheLevel);
            Assert.AreEqual(first.AccessToken, second.AccessToken);
            Assert.AreEqual(1, endpoint.TokenRequests);
            Assert.AreEqual(1, GetStore(app).Count);
        }

        [TestMethod]
        public async Task TenantAndScope_AreMatchedIgnoringCase_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint);
            await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Act
            AuthenticationResult result = await app.AcquireTokenForClient(new[] { ScopeA.ToUpperInvariant() })
                .WithTenantId(AppTokenTestApps.HomeTenant.ToUpperInvariant())
                .ExecuteAsync()
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(1, endpoint.TokenRequests);
        }

        [TestMethod]
        public async Task DifferentTenants_GetDifferentTokens_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint);
            AuthenticationResult home = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Act
            AuthenticationResult other = await app.AcquireTokenForClient(new[] { ScopeA })
                .WithTenantId(OtherTenant)
                .ExecuteAsync()
                .ConfigureAwait(false);
            AuthenticationResult homeAgain = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);
            AuthenticationResult otherAgain = await app.AcquireTokenForClient(new[] { ScopeA })
                .WithTenantId(OtherTenant)
                .ExecuteAsync()
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, endpoint.TokenRequests);
            Assert.IsTrue(other.AccessToken.EndsWith(OtherTenant, StringComparison.Ordinal));
            Assert.AreEqual(home.AccessToken, homeAgain.AccessToken);
            Assert.AreEqual(other.AccessToken, otherAgain.AccessToken);
            Assert.AreEqual(OtherTenant, otherAgain.TenantId);
        }

        [TestMethod]
        public async Task ForceRefresh_CallsTokenEndpoint_AndReplacesStoredToken_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint);
            AuthenticationResult first = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Act
            AuthenticationResult forced = await app.AcquireTokenForClient(new[] { ScopeA })
                .WithForceRefresh(true)
                .ExecuteAsync()
                .ConfigureAwait(false);
            AuthenticationResult hit = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, endpoint.TokenRequests);
            Assert.AreNotEqual(first.AccessToken, forced.AccessToken);
            Assert.AreEqual(forced.AccessToken, hit.AccessToken);
        }

        [TestMethod]
        public async Task CanceledCaller_DoesNotFailOthersWaitingForTheSameToken_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint);
            endpoint.CloseGate();
            using var leaderCancellation = new CancellationTokenSource();
            Task<AuthenticationResult> leader = app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync(leaderCancellation.Token);
            await AppTokenTestApps.WaitUntilAsync(() => endpoint.TokenRequests == 1, "leader request").ConfigureAwait(false);
            Task<AuthenticationResult> follower = app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync();

            // Act
            leaderCancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => leader).ConfigureAwait(false);
            await AppTokenTestApps.WaitUntilAsync(() => endpoint.TokenRequests == 2, "follower retries").ConfigureAwait(false);
            endpoint.OpenGate();
            AuthenticationResult result = await follower.ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(2, endpoint.TokenRequests);
        }

        [TestMethod]
        public async Task SizeLimit_EvictsLeastRecentlyUsedTokens_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(
                AppTokenCacheMode.Store,
                endpoint,
                configureStore: options => options.SizeLimitInBytes = 8 * 1024);
            AppTokenStore store = GetStore(app);

            // Act
            for (int i = 0; i < 20; i++)
            {
                await app.AcquireTokenForClient(new[] { $"api://resource-{i}/.default" }).ExecuteAsync().ConfigureAwait(false);
            }

            AuthenticationResult newest = await app.AcquireTokenForClient(new[] { "api://resource-19/.default" })
                .ExecuteAsync()
                .ConfigureAwait(false);
            AuthenticationResult oldest = await app.AcquireTokenForClient(new[] { "api://resource-0/.default" })
                .ExecuteAsync()
                .ConfigureAwait(false);

            // Assert
            Assert.IsLessThan(20, store.Count);
            Assert.IsLessThanOrEqualTo(store.SizeLimitInBytes, store.EstimatedSizeInBytes);
            Assert.AreEqual(TokenSource.Cache, newest.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.IdentityProvider, oldest.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        public async Task TokenEvictedFromMemory_IsReadFromDistributedStore_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            var l2 = new InMemoryAppTokenL2();
            IConfidentialClientApplication app = AppTokenTestApps.Create(
                AppTokenCacheMode.Store,
                endpoint,
                l2,
                options => options.SizeLimitInBytes = 1);
            AuthenticationResult first = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(0, GetStore(app).Count, "The entry should not fit in memory.");

            // Act
            AuthenticationResult second = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, endpoint.TokenRequests);
            Assert.AreEqual(1, l2.Count);
            Assert.AreEqual(first.AccessToken, second.AccessToken);
            Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(CacheLevel.L2Cache, second.AuthenticationResultMetadata.CacheLevel);
        }

        [TestMethod]
        public async Task DistributedStoreFailure_FallsBackToTokenEndpoint_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            var l2 = new InMemoryAppTokenL2 { Fail = true };
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint, l2);

            // Act
            AuthenticationResult first = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);
            AuthenticationResult second = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(1, endpoint.TokenRequests);
            Assert.AreEqual(1, l2.Reads);
            Assert.AreEqual(1, l2.Writes);
        }

        [TestMethod]
        public async Task DistributedStore_IsKeyedWithoutTokenOrRawIdentifiers_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            var l2 = new RecordingL2();
            IConfidentialClientApplication app = ConfidentialClientApplicationBuilder.Create(AppTokenTestApps.ClientId)
                .WithAuthority("https://login.microsoftonline.com/" + AppTokenTestApps.HomeTenant)
                .WithClientSecret("fake-secret")
                .WithHttpClientFactory(endpoint)
                .WithExperimentalFeatures()
                .WithAppTokenStore(new AppTokenStoreOptions { DistributedStore = l2 })
                .Build();

            // Act
            AuthenticationResult result = await app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(l2.LastKey);
            Assert.IsTrue(l2.LastKey.StartsWith(AppTokenStore.DistributedKeyPrefix, StringComparison.Ordinal));
            Assert.DoesNotContain(AppTokenTestApps.ClientId, l2.LastKey);
            Assert.DoesNotContain(AppTokenTestApps.HomeTenant, l2.LastKey);
            Assert.DoesNotContain(result.AccessToken, l2.LastKey);
            Assert.AreEqual(result.ExpiresOn, l2.LastExpiration);
        }

        [TestMethod]
        public async Task SerializationCallbacks_AreRejected_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(AppTokenCacheMode.Store, endpoint);
            app.AppTokenCache.SetBeforeAccess(_ => { });

            // Act
            MsalClientException ex = await Assert.ThrowsAsync<MsalClientException>(
                () => app.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(MsalError.AppTokenStoreIncompatibleConfiguration, ex.ErrorCode);
            Assert.AreEqual(0, endpoint.TokenRequests);
        }

        [TestMethod]
        public void Builder_ValidatesAppTokenStoreConfiguration()
        {
            // Arrange
            ConfidentialClientApplicationBuilder Builder() => ConfidentialClientApplicationBuilder.Create(AppTokenTestApps.ClientId)
                .WithClientSecret("fake-secret");

            // Act
            MsalClientException notExperimental = Assert.Throws<MsalClientException>(
                () => Builder().WithAppTokenStore(new AppTokenStoreOptions()).Build());
            MsalClientException sharedCache = Assert.Throws<MsalClientException>(
                () => Builder().WithExperimentalFeatures()
                    .WithAppTokenStore(new AppTokenStoreOptions())
                    .WithCacheOptions(CacheOptions.EnableSharedCacheOptions)
                    .Build());

            // Assert
            Assert.AreEqual(MsalError.ExperimentalFeature, notExperimental.ErrorCode);
            Assert.AreEqual(MsalError.AppTokenStoreIncompatibleConfiguration, sharedCache.ErrorCode);
            Assert.Throws<ArgumentNullException>(() => Builder().WithAppTokenStore(null));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AppTokenStoreOptions { SizeLimitInBytes = 0 });
        }

        [TestMethod]
        public async Task AppsBuiltFromOneBuilder_HaveSeparateStores_Async()
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            ConfidentialClientApplicationBuilder builder = ConfidentialClientApplicationBuilder.Create(AppTokenTestApps.ClientId)
                .WithAuthority("https://login.microsoftonline.com/" + AppTokenTestApps.HomeTenant)
                .WithClientSecret("fake-secret")
                .WithHttpClientFactory(endpoint)
                .WithExperimentalFeatures()
                .WithAppTokenStore(new AppTokenStoreOptions());
            IConfidentialClientApplication first = builder.Build();
            IConfidentialClientApplication second = builder.Build();

            // Act
            await first.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);
            AuthenticationResult fromSecond = await second.AcquireTokenForClient(new[] { ScopeA }).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, fromSecond.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(2, endpoint.TokenRequests);
        }

        private static AppTokenStore GetStore(IConfidentialClientApplication app) =>
            ((ConfidentialClientApplication)app).AppTokenStore;

        private sealed class RecordingL2 : IAppTokenDistributedStore
        {
            public string LastKey { get; private set; }
            public DateTimeOffset LastExpiration { get; private set; }

            public Task<byte[]> GetAsync(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]>(null);

            public Task SetAsync(string key, byte[] value, DateTimeOffset absoluteExpiration, CancellationToken cancellationToken)
            {
                LastKey = key;
                LastExpiration = absoluteExpiration;
                return Task.CompletedTask;
            }
        }
    }
}
