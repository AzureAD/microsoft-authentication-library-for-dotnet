// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if NET_CORE

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Integration.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.Broker
{
    [TestClass]
    [DoNotParallelize]
    public class LinuxRuntimeBrokerTests
    {
        private static readonly string[] s_scopes = { CoreUiTestConstants.MSGraph + "/.default" };
        private IPublicClientApplication _pca;
        private WamLoggerValidator _logger;
        private CancellationTokenSource _cancellation;

        public TestContext TestContext { get; set; }

        [TestCleanup]
        public async Task CleanupAsync()
        {
            try
            {
                if (_pca is not null)
                {
                    await LinuxBrokerFicTestHelper.RemoveTestAccountsAsync(_pca).ConfigureAwait(false);
                }
            }
            finally
            {
                _cancellation?.Dispose();
            }
        }

        [RunOn(SkipConditions.OneBranchBuild | SkipConditions.Windows | SkipConditions.macOS)]
        public async Task LinuxBrokerFicAcquisitionAsync()
        {
            // Arrange & Act
            AuthenticationResult result = await SignInWithFicAsync().ConfigureAwait(false);

            // Assert
            AssertBrokerResult(result);
            var accounts = await _pca.GetAccountsAsync().ConfigureAwait(false);
            Assert.IsTrue(accounts.Any(a =>
                string.Equals(a.HomeAccountId.Identifier, result.Account.HomeAccountId.Identifier, StringComparison.Ordinal)),
                "The broker should expose the account acquired through FIC.");
        }

        [RunOn(SkipConditions.OneBranchBuild | SkipConditions.Windows | SkipConditions.macOS)]
        public async Task LinuxBrokerFicSilentAcquisitionUsesCachedTokenAsync()
        {
            // Arrange
            AuthenticationResult initialResult = await SignInWithFicAsync().ConfigureAwait(false);
            AssertBrokerResult(initialResult);

            // Act
            AuthenticationResult cachedResult = await _pca.AcquireTokenSilent(s_scopes, initialResult.Account)
                .ExecuteAsync(_cancellation.Token).ConfigureAwait(false);

            // Assert
            AssertBrokerResult(cachedResult, expectBrokerAppUsed: false);
            Assert.IsTrue(string.Equals(initialResult.AccessToken, cachedResult.AccessToken, StringComparison.Ordinal),
                "Silent acquisition should reuse the broker-cached token without resupplying FIC.");
        }

        [RunOn(SkipConditions.OneBranchBuild | SkipConditions.Windows | SkipConditions.macOS)]
        public async Task LinuxBrokerFicForceRefreshRenewsTokenAsync()
        {
            // Arrange
            AuthenticationResult initialResult = await SignInWithFicAsync(useInteractive: true).ConfigureAwait(false);
            AssertBrokerResult(initialResult);
            AuthenticationResult cachedResult = await _pca.AcquireTokenSilent(s_scopes, initialResult.Account)
                .ExecuteAsync(_cancellation.Token).ConfigureAwait(false);
            AssertBrokerResult(cachedResult, expectBrokerAppUsed: false);
            Assert.IsTrue(string.Equals(initialResult.AccessToken, cachedResult.AccessToken, StringComparison.Ordinal),
                "Silent acquisition should reuse the broker-cached token before force refresh.");

            // Act
            AuthenticationResult refreshedResult;
            try
            {
                refreshedResult = await _pca.AcquireTokenSilent(s_scopes, initialResult.Account)
                    .WithForceRefresh(true)
                    .ExecuteAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (MsalException exception)
            {
                WriteBrokerTelemetry("FIC sign-in", initialResult.AuthenticationResultMetadata.Telemetry);
                if (exception.AdditionalExceptionData.TryGetValue(MsalException.BrokerTelemetry, out string telemetry))
                {
                    WriteBrokerTelemetry("Force refresh failure", telemetry);
                }

                throw;
            }

            // Assert
            AssertBrokerResult(refreshedResult);
            Assert.IsFalse(string.Equals(initialResult.AccessToken, refreshedResult.AccessToken, StringComparison.Ordinal),
                "Force refresh should renew the broker-cached token.");
        }

        [RunOn(SkipConditions.OneBranchBuild | SkipConditions.Windows | SkipConditions.macOS)]
        public async Task LinuxBrokerFicLoggingAsync()
        {
            // Arrange & Act
            AuthenticationResult result = await SignInWithFicAsync(enablePiiLogging: true).ConfigureAwait(false);

            // Assert
            AssertBrokerResult(result);
            Assert.IsTrue(_logger.HasLogged, "Expected native runtime diagnostics.");
            Assert.IsTrue(_logger.HasPiiLogged, "Expected native runtime PII logging to be enabled.");
        }

        [RunOn(SkipConditions.OneBranchBuild | SkipConditions.Windows | SkipConditions.macOS)]
        public async Task LinuxBrokerFicAccountRemovalAsync()
        {
            // Arrange
            AuthenticationResult result = await SignInWithFicAsync().ConfigureAwait(false);
            AssertBrokerResult(result);
            IAccount account = result.Account;

            // Act
            await _pca.RemoveAsync(account).ConfigureAwait(false);

            // Assert
            // Sign-out blocks silent acquisition but leaves the OS account discoverable.
            await Assert.ThrowsAsync<MsalUiRequiredException>(() =>
                _pca.AcquireTokenSilent(s_scopes, account).ExecuteAsync(_cancellation.Token)).ConfigureAwait(false);
        }

        private async Task<AuthenticationResult> SignInWithFicAsync(bool enablePiiLogging = false, bool useInteractive = false)
        {
            _cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            _logger = new WamLoggerValidator();
            _pca = LinuxBrokerFicTestHelper.CreateApplication(_logger, enablePiiLogging);
            return await LinuxBrokerFicTestHelper.SignInAsync(_pca, s_scopes, _cancellation.Token, useInteractive).ConfigureAwait(false);
        }

        private void WriteBrokerTelemetry(string stage, string telemetry)
        {
            if (string.IsNullOrEmpty(telemetry))
            {
                TestContext.WriteLine($"{stage}: native broker telemetry was not supplied.");
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(telemetry);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    TestContext.WriteLine($"{stage}: native broker telemetry was not a JSON object.");
                    return;
                }

                // Do not dump telemetry that could contain account or credential data.
                foreach (string field in new[]
                {
                    "broker_app_used",
                    "request_eligible_for_broker",
                    "broker_error_location",
                    "execution_flow",
                    "auth_flow",
                    "msal_version",
                    "broker_version",
                    "prt_enabled",
                    "request_new_prt"
                })
                {
                    string value = document.RootElement.TryGetProperty(field, out JsonElement element)
                        ? element.ToString()
                        : "<not reported>";
                    TestContext.WriteLine($"{stage}: {field}={value}");
                }
            }
            catch (JsonException)
            {
                TestContext.WriteLine($"{stage}: native broker telemetry was not valid JSON.");
            }
        }

        private static void AssertBrokerResult(AuthenticationResult result, bool expectBrokerAppUsed = true)
        {
            Assert.IsFalse(string.IsNullOrEmpty(result.AccessToken), "Broker acquisition returned no token.");
            Assert.IsNotNull(result.Account);
            Assert.IsTrue(string.Equals(LinuxBrokerFicTestHelper.Username, result.Account.Username, StringComparison.OrdinalIgnoreCase),
                "The broker returned a different account.");
            Assert.AreEqual(LinuxBrokerFicTestHelper.TenantId, result.TenantId);
            Assert.AreEqual(TokenSource.Broker, result.AuthenticationResultMetadata.TokenSource);
            Assert.IsFalse(string.IsNullOrEmpty(result.AuthenticationResultMetadata.Telemetry));
            using JsonDocument telemetry = JsonDocument.Parse(result.AuthenticationResultMetadata.Telemetry);
            Assert.IsTrue(telemetry.RootElement.TryGetProperty("broker_app_used", out JsonElement brokerAppUsed),
                "Broker telemetry did not report whether the broker app was used.");
            Assert.AreEqual(expectBrokerAppUsed ? "true" : "false", brokerAppUsed.ToString(),
                "Unexpected native Linux broker-app usage.");
        }
    }
}

#endif
