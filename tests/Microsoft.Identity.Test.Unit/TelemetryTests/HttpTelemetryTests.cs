// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AuthScheme;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.OAuth2.Throttling;
using Microsoft.Identity.Client.TelemetryCore;
using Microsoft.Identity.Client.TelemetryCore.Http;
using Microsoft.Identity.Client.UI;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.Identity.Test.Common.Mocks;
using Microsoft.Identity.Test.Unit.Throttling;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Microsoft.Identity.Client.TelemetryCore.Internal.Events.ApiEvent;

namespace Microsoft.Identity.Test.Unit.TelemetryTests
{
    [TestClass]
    public class HttpTelemetryTests : TestBase
    {
        private MockHttpAndServiceBundle _harness;
        private PublicClientApplication _app;

        [TestCleanup]
        public override void TestCleanup()
        {
            _harness?.Dispose();
            base.TestCleanup();
        }

        /// <summary>
        /// 1.  Acquire Token Interactive successfully
        ///        Current_request = 4 | ATI_ID, 0 | 0
        /// 
        /// 2. Acquire token silent with AT served from cache ... no calls to /token endpoint
        ///        
        /// 3. Acquire token silent with AT not served from cache (AT expired)
        ///         Current_request = 4 | ATS_ID, 2 | 0
        ///         
        /// 4. Acquire Token silent with force_refresh = true -> error invalid_client
        /// Sent to server - 
        ///         Current_request = 4 | ATS_ID, 1 | 0
        /// 
        /// 5. Acquire Token silent with force_refresh = true -> error interaction_required
        /// Sent to the server - 
        ///         Current_request = 4 | ATS_ID, 1 | 0
        ///         
        /// 6. Acquire Token interactive -> error user_cancelled (i.e. no calls to /token endpoint)
        ///       No calls to token endpoint
        /// 
        /// 7. Acquire Token interactive -> HTTP error 503 (Service Unavailable)
        ///
        ///        Current_request = 4 | ATI_ID, 0 | 0
        ///
        /// 8. Acquire Token interactive -> successful
        ///
        /// Sent to the server - 
        ///        Current_request = 4 | ATI_ID, 0 | 0
        ///
        /// 9. Acquire Token Silent with force-refresh false -> successful
        /// Sent to the server - 
        ///         Current_request = 4 | ATI_ID, 2 | 0
        /// </summary>
        [TestMethod]
        public async Task TelemetryAcceptanceTestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();

                _app = CreatePublicClientApp();

                Trace.WriteLine("Step 1. Acquire Token Interactive successful");
                var result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.Success).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable);

                Trace.WriteLine("Step 2. Acquire Token Silent successful - AT served from cache");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessFromCache).ConfigureAwait(false);
                Assert.IsNull(result.HttpRequest, "No calls are made to the token endpoint");

                Trace.WriteLine("Step 3. Acquire Token Silent successful - via refresh_token flow");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessViaRefreshGrant).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.NoCachedAccessToken);

                Trace.WriteLine("Step 4. Acquire Token Silent with force_refresh = true and failure = invalid_grant");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.FailInvalidGrant, forceRefresh: true).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.ForceRefreshOrClaims);

                // invalid grant error puts MSAL in a throttled state - simulate some time passing for this
                _harness.ServiceBundle.ThrottlingManager.SimulateTimePassing(
                    UiRequiredProvider.s_uiRequiredExpiration.Add(TimeSpan.FromSeconds(1)));

                Guid step4Correlationid = result.Correlationid;
                Trace.WriteLine("Step 5. Acquire Token Silent with force_refresh = true and failure = interaction_required");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.FailInteractionRequired, forceRefresh: true).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.ForceRefreshOrClaims);
                Guid step5CorrelationId = result.Correlationid;

                Trace.WriteLine("Step 6. Acquire Token Interactive -  some /authorization error  -> token endpoint not hit");
                result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.AuthorizationError).ConfigureAwait(false);
                Assert.IsNull(result.HttpRequest, "No calls are made to the token endpoint");
                Guid step6CorrelationId = result.Correlationid;

                Trace.WriteLine("Step 7. Acquire Token Interactive -> HTTP 5xx error (i.e. AAD is down)");
                result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.AADUnavailableError).ConfigureAwait(false);
                Guid step7CorrelationId = result.Correlationid;

                // we can assert telemetry here, as it will be sent to AAD. However, AAD is down, so it will not record it.
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable);
                // the 5xx error puts MSAL in a throttling state, so "wait" until this clears
                _harness.ServiceBundle.ThrottlingManager.SimulateTimePassing(
                    HttpStatusProvider.s_throttleDuration.Add(TimeSpan.FromSeconds(1)));

                Trace.WriteLine("Step 8. Acquire Token Interactive -> Success");
                result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.Success).ConfigureAwait(false);

                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable);

                Trace.WriteLine("Step 9. Acquire Token Silent with force-refresh false -> successful");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessViaRefreshGrant, false).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.NoCachedAccessToken);
            }
        }

        /// <summary>
        /// 1.  Acquire Token Interactive successfully
        ///        Current_request = 4 |ATS_ID, 0 | , , 0, , , , 1
        /// 
        /// 2. Acquire token silent with AT served from cache ... no calls to /token endpoint
        ///        
        /// 3. Acquire token silent with AT expired
        ///         Current_request = 4 | ATS_ID, 3 | , , 1, , , , 1
        ///         
        /// 4. Acquire Token silent with refresh on
        ///         Current_request = 4 | ATS_ID, 4 | , , 1, , , , 1
        /// 
        /// 5. Acquire Token silent with force_refresh = true 
        ///         Current_request = 4 | ATS_ID, 1 | , , 1, , , , 1
        /// </summary>
        [TestMethod]
        public async Task TelemetryCacheRefreshTestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();

                _app = CreatePublicClientApp();

                TokenCacheHelper.PopulateCache(_app.UserTokenCacheInternal.Accessor, addSecondAt: false);

                Trace.WriteLine("Step 1. Acquire Token Interactive successful");
                var result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.Success).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable);

                Trace.WriteLine("Step 2. Acquire Token Silent successful - AT served from cache");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessFromCache).ConfigureAwait(false);
                Assert.IsNull(result.HttpRequest, "No calls are made to the token endpoint");

                Trace.WriteLine("Step 3. Acquire Token Silent successful - via expired token");
                TestCommon.UpdateATWithRefreshOn(_app.UserTokenCacheInternal.Accessor, expired: true);
                TokenCacheAccessRecorder cacheAccess = _app.UserTokenCache.RecordAccess();
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessViaCacheRefresh).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.Expired, isCacheSerialized: true);

                Trace.WriteLine("Step 4. Acquire Token Silent successful - via refresh on");
                TestCommon.UpdateATWithRefreshOn(_app.UserTokenCacheInternal.Accessor);
                cacheAccess = _app.UserTokenCache.RecordAccess();
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessViaCacheRefresh).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.ProactivelyRefreshed, isCacheSerialized: true);

                Trace.WriteLine("Step 5. Acquire Token Silent with force_refresh = true");
                result = await RunAcquireTokenSilentAsync(AcquireTokenSilentOutcome.SuccessViaCacheRefresh, forceRefresh: true).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenSilent, CacheRefreshReason.ForceRefreshOrClaims, isCacheSerialized: true);
            }
        }

        /// <summary>
        /// Acquire token with serialized token cache successfully
        ///    Current_request = 4 | ATC_ID, 0 | 1
        /// </summary>
        [TestMethod]
        public async Task TelemetryTestSerializedTokenCacheAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();

                _app = CreatePublicClientApp();

                var inMemoryTokenCache = new InMemoryTokenCache();
                inMemoryTokenCache.Bind(_app.UserTokenCache);

                Trace.WriteLine("Step 1. Acquire Token Interactive successful");
                var result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.Success).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable, isCacheSerialized: true);
            }
        }

        [TestMethod]
        public async Task TelemetryTestExceptionLogAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();

                _app = CreatePublicClientApp();

                Trace.WriteLine("Acquire token Interactive with OperationCanceledException.");
                var result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.TaskCanceledException).ConfigureAwait(false);
                var previousCorrelationId = result.Correlationid;

                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                Trace.WriteLine("Acquire token interactive successful.");
                result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.Success).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable);
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task LegacyCacheEnabledTelemetryTestAsync(bool isLegacyCacheEnabled)
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();

                _app = CreatePublicClientApp(isLegacyCacheEnabled);

                var result = await RunAcquireTokenInteractiveAsync(AcquireTokenInteractiveOutcome.Success).ConfigureAwait(false);
                AssertCurrentTelemetry(result.HttpRequest, ApiIds.AcquireTokenInteractive, CacheRefreshReason.NotApplicable, isLegacyCacheEnabled: isLegacyCacheEnabled);
            }
        }

        [TestMethod]
        public async Task CorrectApiIdSet_OnBehalfOf_TestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();

                var cca = CreateConfidentialClientApp();

                await cca.AcquireTokenOnBehalfOf(TestConstants.s_scope, new UserAssertion(TestConstants.DefaultAccessToken))
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.AcquireTokenOnBehalfOf, CacheRefreshReason.NoCachedAccessToken);
            }
        }

        [TestMethod]
        public async Task CorrectApiIdSet_LongRunningOnBehalfOf_TestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();

                var cca = CreateConfidentialClientApp();

                var cacheKey = string.Empty;
                await cca.InitiateLongRunningProcessInWebApi(TestConstants.s_scope, TestConstants.DefaultAccessToken, ref cacheKey)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.InitiateLongRunningObo, CacheRefreshReason.NotApplicable);

                // AcquireTokenInLongRunningProcess goes to AAD only in a refresh flow
                requestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();

                await cca.AcquireTokenInLongRunningProcess(TestConstants.s_scope, cacheKey)
                    .WithForceRefresh(true)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.AcquireTokenInLongRunningObo, CacheRefreshReason.ForceRefreshOrClaims);
            }
        }

        [TestMethod]
        public async Task CorrectApiIdSet_ClientCredentials_TestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = CreateConfidentialClientApp();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.AcquireTokenForClient, CacheRefreshReason.NoCachedAccessToken);
            }
        }

        [TestMethod]
        public async Task CorrectApiIdSet_AuthCode_TestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();

                var cca = CreateConfidentialClientApp();

                await cca.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.AcquireTokenByAuthorizationCode, CacheRefreshReason.NotApplicable);
            }
        }

        [TestMethod]
        public async Task CorrectApiIdSet_RefreshToken_TestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();

                var cca = CreateConfidentialClientApp();

                await ((IByRefreshToken)cca).AcquireTokenByRefreshToken(TestConstants.s_scope, TestConstants.RefreshToken)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.AcquireTokenByRefreshToken, CacheRefreshReason.NotApplicable);
            }
        }

        [TestMethod]
        public async Task CorrectApiIdSet_UsernamePassword_TestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                _harness.HttpManager.AddWsTrustMockHandler();
                var requestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();

                var pca = CreatePublicClientApp();

#pragma warning disable CS0618 // Type or member is obsolete
                await pca.AcquireTokenByUsernamePassword(TestConstants.s_scope, "username", TestConstants.DefaultPassword)
                    .ExecuteAsync().ConfigureAwait(false);
#pragma warning restore CS0618
                AssertCurrentTelemetry(requestHandler.ActualRequestMessage, ApiIds.AcquireTokenByUsernamePassword, CacheRefreshReason.NotApplicable);
            }
        }

        [TestMethod]
        public async Task CallerSdkDetailsTestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = CreateConfidentialClientApp();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(new Dictionary<string, (string, bool)> {
                        { "caller-sdk-id", ("testApiId", false) },
                        { "caller-sdk-ver", ("testSdkVersion", false)} })
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(
                    requestHandler.ActualRequestMessage,
                    ApiIds.AcquireTokenForClient,
                    CacheRefreshReason.NoCachedAccessToken,
                    callerSdkId: "testApiId",
                    callerSdkVersion: "testSdkVersion");
            }
        }

        [TestMethod]
        public async Task CallerSdkDetails_ConstraintsTestAsync()
        {
            string callerSdkId = "testApiIdMoreThan10Chars";
            string callerSdkVersion = "testSdkVersionMoreThan20Chars";

            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = CreateConfidentialClientApp();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(new Dictionary<string, (string, bool)> {
                        { "caller-sdk-id", (callerSdkId, false) },
                        { "caller-sdk-ver", (callerSdkVersion, false) } })
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(
                    requestHandler.ActualRequestMessage,
                    ApiIds.AcquireTokenForClient,
                    CacheRefreshReason.NoCachedAccessToken,
                    callerSdkId: callerSdkId.Substring(0, Math.Min(callerSdkId.Length, Constants.CallerSdkIdMaxLength)),
                    callerSdkVersion: callerSdkVersion.Substring(0, Math.Min(callerSdkVersion.Length, Constants.CallerSdkVersionMaxLength)));
            }
        }

        [TestMethod]
        public async Task CallerSdkDetails_AreNeverIncludedInCacheKeyComponentsAsync()
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = CreateConfidentialClientApp();
                var extraQueryParameters = new Dictionary<string, (string, bool)>
                {
                    { Constants.CallerSdkIdKey, ("testApiId", true) },
                    { Constants.CallerSdkVersionKey, ("testSdkVersion", true) },
                    { "custom-cache-key-component", ("custom-value", true) }
                };

                void AssertCallerSdkDetailsAreNotInCacheKeyComponents()
                {
                    var cachedAccessToken = cca.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single();

                    CollectionAssert.AreEquivalent(
                        new[] { "custom-cache-key-component" },
                        cachedAccessToken.AdditionalCacheKeyComponents.Keys.ToArray());

                    Assert.AreEqual("custom-value", cachedAccessToken.AdditionalCacheKeyComponents["custom-cache-key-component"]);
                }

                // Act
                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(extraQueryParameters)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert
                AssertCallerSdkDetailsAreNotInCacheKeyComponents();

                // Act
                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(new Dictionary<string, (string, bool)>
                    {
                        { Constants.CallerSdkIdKey, ("otherApiId", true) },
                        { Constants.CallerSdkVersionKey, ("otherSdkVersion", true) },
                        { "custom-cache-key-component", ("custom-value", true) }
                    })
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert
                AssertCallerSdkDetailsAreNotInCacheKeyComponents();
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task CallerSdk_NotInCacheKey_Obo_BothOrdersAsync(bool telemetryFirst)
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var tokenHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityUtidTenant);
                var cca = CreateTenantedConfidentialClientApp();
                var userAssertion = new UserAssertion(TestConstants.DefaultAccessToken);

                // Act
                var first = await cca.AcquireTokenOnBehalfOf(TestConstants.s_scope, userAssertion)
                    .WithExtraQueryParameters(CallerSdkParameters(telemetryFirst))
                    .ExecuteAsync().ConfigureAwait(false);
                var second = await cca.AcquireTokenOnBehalfOf(TestConstants.s_scope, userAssertion)
                    .WithExtraQueryParameters(CallerSdkParameters(!telemetryFirst))
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                AssertSinglePlainAccessToken(cca.UserTokenCacheInternal);
                if (telemetryFirst)
                {
                    AssertCallerSdkSentOnWire(tokenHandler);
                }
            }
        }

        [TestMethod]
        public async Task CallerSdk_NotInCacheKey_LongRunningOboAsync()
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var tokenHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityUtidTenant);
                var cca = CreateTenantedConfidentialClientApp();
                string oboCacheKey = "bridge-long-running-obo-key";

                // Act
                var first = await cca.InitiateLongRunningProcessInWebApi(TestConstants.s_scope, TestConstants.DefaultAccessToken, ref oboCacheKey)
                    .WithExtraQueryParameters(CallerSdkParameters(true))
                    .ExecuteAsync().ConfigureAwait(false);
                var second = await cca.AcquireTokenInLongRunningProcess(TestConstants.s_scope, oboCacheKey)
                    .WithExtraQueryParameters(CallerSdkParameters(false))
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                AssertSinglePlainAccessToken(cca.UserTokenCacheInternal);
                AssertCallerSdkSentOnWire(tokenHandler);
            }
        }

        [TestMethod]
        public async Task CallerSdk_NotInCacheKey_SilentAfterAuthCodeAsync()
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var tokenHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityUtidTenant);
                var cca = CreateTenantedConfidentialClientApp();

                // Act
                var first = await cca.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "some-code")
                    .WithExtraQueryParameters(CallerSdkParameters(true))
                    .ExecuteAsync().ConfigureAwait(false);
                var account = await cca.GetAccountAsync(first.Account.HomeAccountId.Identifier).ConfigureAwait(false);
                var second = await cca.AcquireTokenSilent(TestConstants.s_scope, account)
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                AssertSinglePlainAccessToken(cca.UserTokenCacheInternal);
                AssertCallerSdkSentOnWire(tokenHandler);
            }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task CallerSdk_NotInCacheKey_ClientCredentials_BothOrdersAsync(bool telemetryFirst)
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                var cca = CreateTenantedConfidentialClientApp();
                var suggestedCacheKeys = new List<string>();
                cca.AppTokenCache.SetBeforeAccess(args => suggestedCacheKeys.Add(args.SuggestedCacheKey));

                // Act
                var first = await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(CallerSdkParameters(telemetryFirst))
                    .ExecuteAsync().ConfigureAwait(false);
                var second = await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(CallerSdkParameters(!telemetryFirst))
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                AssertSinglePlainAccessToken(cca.AppTokenCacheInternal);
                Assert.IsTrue(suggestedCacheKeys.Count >= 2);
                string expectedKey = CacheKeyFactory.GetAppTokenCacheItemKey(TestConstants.ClientId, TestConstants.Utid, null);
                Assert.IsTrue(suggestedCacheKeys.All(key => key == expectedKey), string.Join(", ", suggestedCacheKeys));
            }
        }

        [DataTestMethod]
        [DataRow("CALLER-SDK-ID", "CALLER-SDK-VER")]
        [DataRow("Caller-Sdk-Id", "caller-SDK-ver")]
        public async Task CallerSdk_MixedCaseKeysAndValues_NotInCacheKey_ClientCredentialsAsync(string idKey, string versionKey)
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                var cca = CreateTenantedConfidentialClientApp();
                var suggestedCacheKeys = new List<string>();
                cca.AppTokenCache.SetBeforeAccess(args => suggestedCacheKeys.Add(args.SuggestedCacheKey));
                var mixedCaseTelemetry = new Dictionary<string, (string, bool)>
                {
                    { idKey, ("IDWeb_Mixed", true) },
                    { versionKey, ("4.9.1.0-Preview", true) }
                };

                // Act
                var first = await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(mixedCaseTelemetry)
                    .ExecuteAsync().ConfigureAwait(false);
                var second = await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                AssertSinglePlainAccessToken(cca.AppTokenCacheInternal);
                string plainPartitionKey = CacheKeyFactory.GetAppTokenCacheItemKey(TestConstants.ClientId, TestConstants.Utid, null);
                Assert.IsTrue(suggestedCacheKeys.Count >= 2);
                Assert.IsTrue(suggestedCacheKeys.All(key => key == plainPartitionKey), string.Join(", ", suggestedCacheKeys));
            }
        }

        [TestMethod]
        public async Task CallerSdk_MixedCaseKeysAndValues_NotInCacheKey_OboAsync()
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityUtidTenant);
                var cca = CreateTenantedConfidentialClientApp();
                var userAssertion = new UserAssertion(TestConstants.DefaultAccessToken);
                var mixedCaseTelemetry = new Dictionary<string, (string, bool)>
                {
                    { "Caller-SDK-Id", ("IDWeb_Mixed", true) },
                    { "CALLER-sdk-VER", ("4.9.1.0-Preview", true) }
                };

                // Act
                var first = await cca.AcquireTokenOnBehalfOf(TestConstants.s_scope, userAssertion)
                    .WithExtraQueryParameters(mixedCaseTelemetry)
                    .ExecuteAsync().ConfigureAwait(false);
                var second = await cca.AcquireTokenOnBehalfOf(TestConstants.s_scope, userAssertion)
                    .WithExtraQueryParameters(CallerSdkParameters(true))
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                AssertSinglePlainAccessToken(cca.UserTokenCacheInternal);
            }
        }

        [TestMethod]
        public async Task CallerSdk_WithCustomComponent_DownstreamApiShapeAsync()
        {
            using (_harness = CreateTestHarness())
            {
                // Arrange
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var tokenHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                var cca = CreateTenantedConfidentialClientApp();
                var withTelemetry = CallerSdkParameters(true);
                withTelemetry["custom"] = ("v", true);

                // Act
                var first = await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(withTelemetry)
                    .ExecuteAsync().ConfigureAwait(false);
                var second = await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(new Dictionary<string, (string, bool)> { { "custom", ("v", true) } })
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, second.AuthenticationResultMetadata.TokenSource);
                var cachedAccessToken = cca.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single();
                CollectionAssert.AreEquivalent(new[] { "custom" }, cachedAccessToken.AdditionalCacheKeyComponents.Keys.ToArray());
                Assert.AreEqual("v", cachedAccessToken.AdditionalCacheKeyComponents["custom"]);
                AssertCallerSdkSentOnWire(tokenHandler);
            }
        }

        private static Dictionary<string, (string, bool)> CallerSdkParameters(bool includeCallerSdk)
        {
            // Same shape as a caller that marks every extra query parameter as part of the cache key.
            var parameters = new Dictionary<string, (string, bool)>();
            if (includeCallerSdk)
            {
                parameters[Constants.CallerSdkIdKey] = ("IdWeb_1", true);
                parameters[Constants.CallerSdkVersionKey] = ("4.9.1.0", true);
            }

            return parameters;
        }

        private static void AssertSinglePlainAccessToken(ITokenCacheInternal cache)
        {
            var accessToken = cache.Accessor.GetAllAccessTokens().Single();
            Assert.IsNull(accessToken.AdditionalCacheKeyComponents);
            Assert.AreEqual(StorageJsonValues.CredentialTypeAccessToken, accessToken.CredentialType);
        }

        private static void AssertCallerSdkSentOnWire(MockHttpMessageHandler tokenHandler)
        {
            // Caller SDK details are sent to the token endpoint in the current-request telemetry header.
            string[] platformFields = tokenHandler.ActualRequestMessage.Headers
                .GetValues(TelemetryConstants.XClientCurrentTelemetry).Single()
                .Split('|')[2]
                .Split(',');
            Assert.AreEqual("IdWeb_1", platformFields[3]);
            Assert.AreEqual("4.9.1.0", platformFields[4]);
        }

        private ConfidentialClientApplication CreateTenantedConfidentialClientApp()
        {
            return ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithAuthority(TestConstants.AuthorityUtidTenant)
                .WithHttpManager(_harness.HttpManager)
                .BuildConcrete();
        }

        [TestMethod]
        public async Task CallerSdkDetailsWithClientNameTestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithClientName("testApiId")
                .WithClientVersion("testSdkVersion")
                .WithAuthority(TestConstants.AuthorityCommonTenant)
                .WithHttpManager(_harness.HttpManager)
                .WithLogging((a, b, c) => { })
                .BuildConcrete();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(
                    requestHandler.ActualRequestMessage,
                    ApiIds.AcquireTokenForClient,
                    CacheRefreshReason.NoCachedAccessToken,
                    callerSdkId: "testApiId",
                    callerSdkVersion: "testSdkVersion");
            }
        }

        [TestMethod]
        public async Task ClientNameVersionNotInHeaders()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithClientName("testApiId")
                .WithClientVersion("testSdkVersion")
                .WithAuthority(TestConstants.AuthorityCommonTenant)
                .WithHttpManager(_harness.HttpManager)
                .WithLogging((a, b, c) => { })
                .BuildConcrete();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync().ConfigureAwait(false);

                requestHandler.ActualRequestHeaders.TryGetValues(OAuth2Header.AppName, out var appName);
                requestHandler.ActualRequestHeaders.TryGetValues(OAuth2Header.AppVer, out var appVer);

                Assert.IsNull(appName);
                Assert.IsNull(appVer);
            }
        }

        [TestMethod]
        public async Task CallerSdkDetailsWithNullClientNameTestAsync()
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithClientName(null)
                .WithClientVersion(null)
                .WithAuthority(TestConstants.AuthorityCommonTenant)
                .WithHttpManager(_harness.HttpManager)
                .BuildConcrete();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(
                    requestHandler.ActualRequestMessage,
                    ApiIds.AcquireTokenForClient,
                    CacheRefreshReason.NoCachedAccessToken,
                    callerSdkId: "",
                    callerSdkVersion: "");
            }
        }

        [DataTestMethod]
        [DataRow("1")]
        [DataRow("0")]
        public async Task ManagedCert_AppearsInTelemetry_AndNotSentToAAD_TestAsync(string managedCertValue)
        {
            using (_harness = CreateTestHarness())
            {
                _harness.HttpManager.AddInstanceDiscoveryMockHandler();
                var requestHandler = _harness.HttpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var cca = CreateConfidentialClientApp();

                await cca.AcquireTokenForClient(TestConstants.s_scope)
                    .WithExtraQueryParameters(new Dictionary<string, (string, bool)> {
                        { Constants.ManagedCertKey, (managedCertValue, false) } })
                    .ExecuteAsync().ConfigureAwait(false);

                AssertCurrentTelemetry(
                    requestHandler.ActualRequestMessage,
                    ApiIds.AcquireTokenForClient,
                    CacheRefreshReason.NoCachedAccessToken,
                    managedCert: managedCertValue[0]);

                Assert.IsFalse(requestHandler.ActualRequestPostData.ContainsKey(Constants.ManagedCertKey), 
                    "ManagedCert should not be sent to AAD in the request body");
            }
        }

        private PublicClientApplication CreatePublicClientApp(bool isLegacyCacheEnabled = true)
        {
            return PublicClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(_harness.HttpManager)
                    .WithDefaultRedirectUri()
                    .WithLogging((lvl, msg, _) => Trace.WriteLine($"[MSAL_LOG][{lvl}] {msg}"))
                    .WithLegacyCacheCompatibility(isLegacyCacheEnabled)
                    .BuildConcrete();
        }

        private ConfidentialClientApplication CreateConfidentialClientApp()
        {
            return ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithAuthority(TestConstants.AuthorityCommonTenant)
                .WithHttpManager(_harness.HttpManager)
                .BuildConcrete();
        }

        private enum AcquireTokenSilentOutcome
        {
            SuccessFromCache,
            SuccessViaRefreshGrant,
            SuccessViaCacheRefresh,
            FailInvalidGrant,
            FailInteractionRequired
        }

        private enum AcquireTokenInteractiveOutcome
        {
            Success,

            /// <summary>
            /// An error occurs at the /authorization endpoint, for example
            /// the user closes the embedded browser or AAD complains about a bad redirect URI being configured            
            /// </summary>
            AuthorizationError,

            /// <summary>
            /// An error occurs at the /token endpoint. HTTP 5xx errors and 429 denote that AAD is down.
            /// In this case the telemetry will not have been recorded and MSAL needs to keep it around.
            /// </summary>
            AADUnavailableError,

            TaskCanceledException
        }

        private async Task<(HttpRequestMessage HttpRequest, Guid Correlationid)> RunAcquireTokenInteractiveAsync(
            AcquireTokenInteractiveOutcome outcome)
        {
            MockHttpMessageHandler tokenRequestHandler = null;
            Guid correlationId;

            switch (outcome)
            {
                case AcquireTokenInteractiveOutcome.Success:

                    _app.ServiceBundle.ConfigureMockWebUI();

                    tokenRequestHandler = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost();
                    var authResult = await _app
                        .AcquireTokenInteractive(TestConstants.s_scope)
                        .ExecuteAsync()
                        .ConfigureAwait(false);
                    correlationId = authResult.CorrelationId;
                    break;
                case AcquireTokenInteractiveOutcome.AuthorizationError:
                    correlationId = Guid.NewGuid();

                    var ui = Substitute.For<IWebUI>();
                    ui.UpdateRedirectUri(Arg.Any<Uri>()).Returns(new Uri("http://localhost:1234"));
                    ui.AcquireAuthorizationAsync(null, null, null, default).ReturnsForAnyArgs(
                        Task.FromException<AuthorizationResult>(new MsalClientException("user_cancelled")));
                    _app.ServiceBundle.ConfigureMockWebUI(ui);

                    var ex = await AssertException.TaskThrowsAsync<MsalClientException>(() =>
                        _app
                        .AcquireTokenInteractive(TestConstants.s_scope)
                        .WithCorrelationId(correlationId)
                        .ExecuteAsync())
                        .ConfigureAwait(false);

                    break;
                case AcquireTokenInteractiveOutcome.AADUnavailableError:
                    correlationId = Guid.NewGuid();

                    _app.ServiceBundle.ConfigureMockWebUI();

                    tokenRequestHandler = new MockHttpMessageHandler()
                    {
                        ExpectedMethod = HttpMethod.Post,
                        ResponseMessage = MockHelpers.CreateFailureMessage(
                           System.Net.HttpStatusCode.GatewayTimeout, "gateway timeout")
                    };
                    var tokenRequestHandler2 = new MockHttpMessageHandler()
                    {
                        ExpectedMethod = HttpMethod.Post,
                        ResponseMessage = MockHelpers.CreateFailureMessage(
                         System.Net.HttpStatusCode.GatewayTimeout, "gateway timeout")
                    };

                    // 2 of these are needed because MSAL has a "retry once" policy for 5xx errors
                    _harness.HttpManager.AddMockHandler(tokenRequestHandler2);
                    _harness.HttpManager.AddMockHandler(tokenRequestHandler);

                    var serviceEx = await AssertException.TaskThrowsAsync<MsalServiceException>(() =>
                        _app
                        .AcquireTokenInteractive(TestConstants.s_scope)
                        .WithCorrelationId(correlationId)
                        .ExecuteAsync())
                        .ConfigureAwait(false);

                    break;

                case AcquireTokenInteractiveOutcome.TaskCanceledException:
                    correlationId = Guid.NewGuid();

                    CancellationTokenSource cts = new CancellationTokenSource();
                    cts.Cancel(true);
                    CancellationToken token = cts.Token;

                    var operationCanceledException = await AssertException.TaskThrowsAsync<OperationCanceledException>(() =>
                        _app
                        .AcquireTokenInteractive(TestConstants.s_scope)
                        .WithCorrelationId(correlationId)
                        .ExecuteAsync(token), 
                        allowDerived: true) // do not catch TaskCanceledException

                        .ConfigureAwait(false);

                    break;

                default:
                    throw new NotImplementedException();
            }

            Assert.AreEqual(0, _harness.HttpManager.QueueSize);

            return (tokenRequestHandler?.ActualRequestMessage, correlationId);
        }

        private async Task<(HttpRequestMessage HttpRequest, Guid Correlationid)> RunAcquireTokenSilentAsync(
            AcquireTokenSilentOutcome outcome,
            bool forceRefresh = false)
        {
            MockHttpMessageHandler tokenRequest = null;
            Guid correlationId;

            var account = (await _app.GetAccountsAsync().ConfigureAwait(false)).Single();
            AcquireTokenSilentParameterBuilder request = _app
                      .AcquireTokenSilent(TestConstants.s_scope, account)
                      .WithForceRefresh(forceRefresh);

            switch (outcome)
            {
                case AcquireTokenSilentOutcome.SuccessFromCache:
                    var authResult = await request
                       .ExecuteAsync()
                       .ConfigureAwait(false);

                    correlationId = authResult.CorrelationId;
                    break;
                case AcquireTokenSilentOutcome.SuccessViaRefreshGrant:
                    // let's remove the AT so that they can't be used 
                    _app.UserTokenCacheInternal.Accessor.ClearAccessTokens();
                    tokenRequest = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityUtidTenant,
                        responseMessage: MockHelpers.CreateSuccessTokenResponseMessage(refreshToken: Guid.NewGuid().ToString()));
                    authResult = await request
                      .ExecuteAsync()
                      .ConfigureAwait(false);
                    correlationId = authResult.CorrelationId;

                    break;
                case AcquireTokenSilentOutcome.SuccessViaCacheRefresh:
                    tokenRequest = _harness.HttpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityUtidTenant,
                        responseMessage: MockHelpers.CreateSuccessTokenResponseMessage(refreshToken: Guid.NewGuid().ToString()));
                    authResult = await request
                      .ExecuteAsync()
                      .ConfigureAwait(false);
                    correlationId = authResult.CorrelationId;

                    break;
                case AcquireTokenSilentOutcome.FailInvalidGrant:
                    (tokenRequest, correlationId) = await RunSilentFlowWithTokenErrorAsync(request, "invalid_grant")
                        .ConfigureAwait(false);

                    break;
                case AcquireTokenSilentOutcome.FailInteractionRequired:
                    (tokenRequest, correlationId) = await RunSilentFlowWithTokenErrorAsync(request, "interaction_required")
                        .ConfigureAwait(false);
                    break;

                default:
                    throw new NotImplementedException();
            }

            TestCommon.YieldTillSatisfied(() => _harness.HttpManager.QueueSize == 0);
            Assert.AreEqual(0, _harness.HttpManager.QueueSize);
            return (tokenRequest?.ActualRequestMessage, correlationId);
        }

        private async Task<(MockHttpMessageHandler MockHttpHandler, Guid Correlationid)> RunSilentFlowWithTokenErrorAsync(AcquireTokenSilentParameterBuilder request, string errorCode)
        {
            _app.UserTokenCacheInternal.Accessor.ClearAccessTokens();

            var correlationId = Guid.NewGuid();
            var tokenRequest = _harness.HttpManager.AddFailureTokenEndpointResponse(
                errorCode,
                TestConstants.AuthorityUtidTenant,
                correlationId.ToString());

            var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(
                () => request.WithCorrelationId(correlationId).ExecuteAsync(),
                allowDerived: true)
                .ConfigureAwait(false);

            Assert.AreEqual(
                correlationId,
                Guid.Parse(ex.CorrelationId),
                "Test error - Exception correlation ID does not match WithCorrelationId value");

            return (tokenRequest, correlationId);
        }

        private void AssertCurrentTelemetry(
            HttpRequestMessage requestMessage,
            ApiIds apiId,
            CacheRefreshReason cacheInfo,
            bool isCacheSerialized = false,
            bool isLegacyCacheEnabled = true,
            string callerSdkId = "",
            string callerSdkVersion = "",
            char managedCert = '\0')
        {
            string[] telemetryCategories = requestMessage.Headers.GetValues(
                TelemetryConstants.XClientCurrentTelemetry).Single().Split('|');

            Assert.AreEqual(3, telemetryCategories.Length);
            Assert.AreEqual(1, telemetryCategories[0].Split(',').Length); // version
            Assert.AreEqual(5, telemetryCategories[1].Split(',').Length); // api_id, cache_info, region_used, region_source, region_outcome
            Assert.AreEqual(6, telemetryCategories[2].Split(',').Length); // platform_fields

            Assert.AreEqual(TelemetryConstants.HttpTelemetrySchemaVersion.ToString(), telemetryCategories[0]); // version

            Assert.AreEqual(
                apiId.ToString("D"),
                telemetryCategories[1].Split(',')[0]); // current_api_id

            Assert.AreEqual(cacheInfo.ToString("D"), telemetryCategories[1].Split(',')[1]); // cache_info

            Assert.AreEqual(isCacheSerialized ? "1" : "0", telemetryCategories[2].Split(',')[0]); // is_cache_serialized

            Assert.AreEqual(isLegacyCacheEnabled ? "1" : "0", telemetryCategories[2].Split(',')[1]); // is_legacy_cache_enabled

            Assert.AreEqual(TelemetryTokenTypeConstants.Bearer.ToString("D"), telemetryCategories[2].Split(',')[2]);

            Assert.AreEqual(callerSdkId, telemetryCategories[2].Split(',')[3]);

            Assert.AreEqual(callerSdkVersion, telemetryCategories[2].Split(',')[4]);

            string expectedManagedCert = managedCert == '\0' ? string.Empty : managedCert.ToString();
            Assert.AreEqual(expectedManagedCert, telemetryCategories[2].Split(',')[5]);
        }
    }
}
