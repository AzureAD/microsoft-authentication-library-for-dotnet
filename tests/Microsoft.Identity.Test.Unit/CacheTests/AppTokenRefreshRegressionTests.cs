// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheTests
{
    /// <summary>
    /// Regression tests for app token (AcquireTokenForClient) caching and proactive refresh, run against MSAL's app token
    /// cache and the experimental app token store. Rows marked "known bug" document current behavior of the app token
    /// cache and are expected to fail until it is fixed.
    /// </summary>
    [TestClass]
    public class AppTokenRefreshRegressionTests : TestBase
    {
        private const string ScopeA = "api://resource-a/.default";
        private const string ScopeB = "api://resource-b/.default";

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy (known bug)")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ConcurrentMisses_ForSameToken_SendOneRequest_Async(AppTokenCacheMode mode)
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint();
            IConfidentialClientApplication app = AppTokenTestApps.Create(mode, endpoint);
            endpoint.CloseGate();

            // Act
            Task<AuthenticationResult>[] calls = Enumerable.Range(0, 20)
                .Select(_ => Task.Run(() => AcquireAsync(app, ScopeA)))
                .ToArray();
            await AppTokenTestApps.WaitUntilAsync(() => endpoint.TokenRequests >= 1, "first token request").ConfigureAwait(false);
            await Task.Delay(500).ConfigureAwait(false);
            endpoint.OpenGate();
            AuthenticationResult[] results = await Task.WhenAll(calls).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, endpoint.TokenRequests, "Concurrent misses for one token should share a single request.");
            Assert.AreEqual(1, results.Select(r => r.AccessToken).Distinct(StringComparer.Ordinal).Count());
        }

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy (known bug)")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ProactiveRefresh_UnderLoad_SendsOneRequest_Async(AppTokenCacheMode mode)
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint
            {
                Respond = (n, _) => n == 1 ? FakeTokenResponse.Valid(refreshIn: -600) : FakeTokenResponse.Valid(),
            };
            IConfidentialClientApplication app = AppTokenTestApps.Create(mode, endpoint);
            AuthenticationResult first = await AcquireAsync(app, ScopeA).ConfigureAwait(false);
            endpoint.CloseGate();

            // Act
            for (int i = 0; i < 20; i++)
            {
                AuthenticationResult hit = await AcquireAsync(app, ScopeA).ConfigureAwait(false);
                Assert.AreEqual(first.AccessToken, hit.AccessToken);
                Assert.AreEqual(TokenSource.Cache, hit.AuthenticationResultMetadata.TokenSource);
            }

            endpoint.OpenGate();
            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);
            AuthenticationResult refreshed = await AcquireAsync(app, ScopeA).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, endpoint.TokenRequests, "Hits past refresh_on should share one background refresh.");
            Assert.AreNotEqual(first.AccessToken, refreshed.AccessToken);
            Assert.AreEqual(TokenSource.Cache, refreshed.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy (known bug)")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ProactiveRefresh_RefreshPointDoesNotDriftEarlierUnderLoad_Async(AppTokenCacheMode mode)
        {
            // Arrange
            // refresh_on is 150 s away. The refresh point may be moved by jitter, but repeated cache hits must not keep
            // re-rolling it until one lands in the past.
            using var endpoint = new FakeTokenEndpoint
            {
                Respond = (_, _) => FakeTokenResponse.Valid(refreshIn: 150),
            };
            IConfidentialClientApplication app = AppTokenTestApps.Create(mode, endpoint);
            await AcquireAsync(app, ScopeA).ConfigureAwait(false);

            // Act
            for (int i = 0; i < 40; i++)
            {
                await AcquireAsync(app, ScopeA).ConfigureAwait(false);
            }

            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, endpoint.TokenRequests, "The token was refreshed long before refresh_on.");
        }

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy (known bug)")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ProactiveRefresh_UsesTokenRefreshedByAnotherInstance_Async(AppTokenCacheMode mode)
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint
            {
                Respond = (n, _) => n == 1 ? FakeTokenResponse.Valid(refreshIn: -600) : FakeTokenResponse.Valid(),
            };
            var l2 = new InMemoryAppTokenL2();
            IConfidentialClientApplication instanceA = AppTokenTestApps.Create(mode, endpoint, l2);
            IConfidentialClientApplication instanceB = AppTokenTestApps.Create(mode, endpoint, l2);

            AuthenticationResult issued = await AcquireAsync(instanceA, ScopeA).ConfigureAwait(false);
            AuthenticationResult fromB = await AcquireAsync(instanceB, ScopeA).ConfigureAwait(false);
            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);
            Assert.AreEqual(issued.AccessToken, fromB.AccessToken, "Instance B should start from the token in L2.");
            Assert.AreEqual(2, endpoint.TokenRequests, "Instance B should have refreshed the token in the background.");
            string refreshedByB = (await AcquireAsync(instanceB, ScopeA).ConfigureAwait(false)).AccessToken;

            // Act
            await AcquireAsync(instanceA, ScopeA).ConfigureAwait(false);
            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);
            AuthenticationResult fromA = await AcquireAsync(instanceA, ScopeA).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, endpoint.TokenRequests, "Instance A should use the token instance B refreshed, not call the token endpoint.");
            Assert.AreEqual(refreshedByB, fromA.AccessToken);
        }

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy (known bug)")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ExpiredToken_IsReadFromL2_WhenOtherTokensForTheTenantAreValid_Async(AppTokenCacheMode mode)
        {
            // Arrange
            // The first token for resource A expires within the 5 minute buffer, so it can never be served from cache.
            using var endpoint = new FakeTokenEndpoint
            {
                Respond = (n, _) => n == 1 ? FakeTokenResponse.Valid(expiresIn: 240) : FakeTokenResponse.Valid(),
            };
            var l2 = new InMemoryAppTokenL2();
            IConfidentialClientApplication instanceA = AppTokenTestApps.Create(mode, endpoint, l2);
            IConfidentialClientApplication instanceB = AppTokenTestApps.Create(mode, endpoint, l2);

            await AcquireAsync(instanceA, ScopeA).ConfigureAwait(false);
            await AcquireAsync(instanceA, ScopeB).ConfigureAwait(false);
            AuthenticationResult renewedByB = await AcquireAsync(instanceB, ScopeA).ConfigureAwait(false);
            Assert.AreEqual(3, endpoint.TokenRequests);

            // Act
            AuthenticationResult fromA = await AcquireAsync(instanceA, ScopeA).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(3, endpoint.TokenRequests, "Instance A should read the renewed token from L2 before calling the token endpoint.");
            Assert.AreEqual(renewedByB.AccessToken, fromA.AccessToken);
            Assert.AreEqual(TokenSource.Cache, fromA.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ProactiveRefreshFailure_ServesCachedToken_Async(AppTokenCacheMode mode)
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint
            {
                Respond = (n, _) => n == 1 ? FakeTokenResponse.Valid(refreshIn: -600) : FakeTokenResponse.Failure("temporarily_unavailable"),
            };
            IConfidentialClientApplication app = AppTokenTestApps.Create(mode, endpoint);
            AuthenticationResult first = await AcquireAsync(app, ScopeA).ConfigureAwait(false);

            // Act
            AuthenticationResult hit = await AcquireAsync(app, ScopeA).ConfigureAwait(false);
            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);
            AuthenticationResult afterFailure = await AcquireAsync(app, ScopeA).ConfigureAwait(false);

            // Assert
            Assert.IsGreaterThanOrEqualTo(2, endpoint.TokenRequests, "A background refresh should have been attempted.");
            Assert.AreEqual(first.AccessToken, hit.AccessToken);
            Assert.AreEqual(first.AccessToken, afterFailure.AccessToken);
            Assert.AreEqual(TokenSource.Cache, afterFailure.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [DataRow(AppTokenCacheMode.Legacy, DisplayName = "Legacy (known bug)")]
        [DataRow(AppTokenCacheMode.Store, DisplayName = "Store")]
        public async Task ProactiveRefreshFailure_IsNotRetriedOnEveryHit_Async(AppTokenCacheMode mode)
        {
            // Arrange
            using var endpoint = new FakeTokenEndpoint
            {
                Respond = (n, _) => n == 1 ? FakeTokenResponse.Valid(refreshIn: -600) : FakeTokenResponse.Failure("temporarily_unavailable"),
            };
            IConfidentialClientApplication app = AppTokenTestApps.Create(mode, endpoint);
            await AcquireAsync(app, ScopeA).ConfigureAwait(false);
            await AcquireAsync(app, ScopeA).ConfigureAwait(false);
            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);
            Assert.AreEqual(2, endpoint.TokenRequests);

            // Act
            for (int i = 0; i < 10; i++)
            {
                await AcquireAsync(app, ScopeA).ConfigureAwait(false);
            }

            await AppTokenTestApps.SettleAsync(endpoint).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, endpoint.TokenRequests, "After a failed refresh, hits should not retry it immediately.");
        }

        private static Task<AuthenticationResult> AcquireAsync(
            IConfidentialClientApplication app,
            string scope,
            CancellationToken cancellationToken = default) =>
            app.AcquireTokenForClient(new[] { scope }).ExecuteAsync(cancellationToken);
    }
}
