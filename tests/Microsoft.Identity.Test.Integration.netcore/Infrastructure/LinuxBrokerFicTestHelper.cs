// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if NET_CORE

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Test.LabInfrastructure;
using Microsoft.Identity.Test.Unit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.Infrastructure
{
    internal static class LinuxBrokerFicTestHelper
    {
        // Match the AAD FIC fixture in OneAuth's FicTestUtils.hpp.
        private const string ClientId = "d3590ed6-52b3-4102-aeff-aad2292ab01c";
        private const string AssertionClientId = "a7650da4-e728-40d0-9430-6d5af545ee1c";
        internal const string TenantId = "c7cef333-42af-492c-afb0-21f74a661133";
        internal const string Username = "ficuser@id4slab2.onmicrosoft.com";

        internal static IPublicClientApplication CreateApplication(
            WamLoggerValidator logger = null,
            bool enablePiiLogging = false)
        {
            return PublicClientApplicationBuilder.Create(ClientId)
                .WithAuthority(LabAuthenticationHelper.LabClientInstance, TenantId)
                .WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Linux)
                {
                    ListOperatingSystemAccounts = true
                })
                .WithLogging(logger ?? new WamLoggerValidator(), enablePiiLogging: enablePiiLogging)
                .Build();
        }

        internal static async Task<AuthenticationResult> SignInAsync(
            IPublicClientApplication pca,
            string[] scopes,
            CancellationToken cancellationToken,
            bool useInteractive = false)
        {
            await RemoveTestAccountsAsync(pca).ConfigureAwait(false);

            using var certificate = CertificateHelper.FindCertificateByName(TestConstants.AutomationTestCertName);
            Assert.IsNotNull(certificate, "The LabAuth certificate is required for Linux broker FIC tests.");
            var assertionApp = ConfidentialClientApplicationBuilder.Create(AssertionClientId)
                .WithAuthority(LabAuthenticationHelper.LabClientInstance, TenantId)
                .WithCertificate(certificate, sendX5C: true)
                .Build();
            AuthenticationResult assertion = await assertionApp
                .AcquireTokenForClient(new[] { "api://AzureADTokenExchange/.default" })
                .ExecuteAsync(cancellationToken).ConfigureAwait(false);
            Assert.IsFalse(string.IsNullOrEmpty(assertion.AccessToken), "FIC assertion acquisition returned no token.");

            var extraQueryParameters = new Dictionary<string, (string Value, bool IncludeInCacheKey)>
            {
                ["MSALRuntime_TestMode"] = ("true", false),
                ["fic_token_for_testing"] = (assertion.AccessToken, false),
                ["MSALRuntime_Username"] = (Username, false)
            };

            // Only initial sign-in carries FIC; subsequent requests must exercise the broker cache.
            if (useInteractive)
            {
                // Match OneAuth's SignInInteractivelyWithFicAssertion to bootstrap the broker PRT.
                return await pca.AcquireTokenInteractive(scopes)
                    .WithLoginHint(Username)
                    .WithExtraQueryParameters(extraQueryParameters)
                    .ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }

            // Select native silent sign-in without supplying a user password.
            extraQueryParameters["MSALRuntime_Password"] = (string.Empty, false);
            return await pca.AcquireTokenSilent(scopes, PublicClientApplication.OperatingSystemAccount)
                .WithExtraQueryParameters(extraQueryParameters)
                .ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        internal static async Task RemoveTestAccountsAsync(IPublicClientApplication pca)
        {
            var accounts = await pca.GetAccountsAsync().ConfigureAwait(false);
            foreach (IAccount account in accounts.Where(a =>
                string.Equals(a.Username, Username, StringComparison.OrdinalIgnoreCase)))
            {
                await pca.RemoveAsync(account).ConfigureAwait(false);
            }
        }
    }
}

#endif
