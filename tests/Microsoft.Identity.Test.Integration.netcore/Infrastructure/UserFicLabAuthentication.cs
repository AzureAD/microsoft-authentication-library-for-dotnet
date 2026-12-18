// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.LabInfrastructure;

namespace Microsoft.Identity.Test.Integration.Infrastructure
{
    internal static class UserFicLabAuthentication
    {
        internal const string TenantId = "10c419d4-4a50-45b2-aa4e-919fb84df24f";
        // Non-agentic CCA used by MISE UserFicE2ETests; original users still need matching FIC bindings.
        internal const string AssertionClientId = "16fa95ba-096b-45b6-b321-799f48c582e6";
        private static readonly string[] s_exchangeScopes = { "api://AzureADTokenExchange/.default" };

        internal static ConfidentialClientApplicationBuilder CreateCertificateClientBuilder(
            string clientId,
            string authorityHost = "https://login.microsoftonline.com/",
            string tenantId = TenantId)
        {
            X509Certificate2 certificate = CertificateHelper.FindCertificateByName("LabAuth.MSIDLab.com");
            if (certificate is null || !certificate.HasPrivateKey)
            {
                throw new InvalidOperationException("UserFIC tests require the installed lab certificate with its private key.");
            }

            return ConfidentialClientApplicationBuilder.Create(clientId)
                .WithAuthority(authorityHost, tenantId)
                .WithCertificate(certificate, sendX5C: true)
                .WithExperimentalFeatures(true);
        }

        internal static Task<string> GetUserAssertionAsync(
            string tenantId,
            Func<string, string> readEnvironmentVariable = null,
            Func<Task<string>> acquireLabAssertion = null)
        {
            if (!Guid.TryParse(tenantId, out Guid tenant))
            {
                throw new ArgumentException("UserFIC requires a tenant GUID.", nameof(tenantId));
            }

            string variableName = $"MSAL_TEST_USER_FIC_ASSERTION_{tenant:N}".ToUpperInvariant();
            string assertion = (readEnvironmentVariable ?? Environment.GetEnvironmentVariable)(variableName);
            if (!string.IsNullOrWhiteSpace(assertion))
            {
                return Task.FromResult(assertion);
            }

            if (tenant == Guid.Parse(TenantId))
            {
                return (acquireLabAssertion ?? (() => AcquireLabAssertionAsync()))();
            }

            throw new InvalidOperationException(
                $"Noninteractive UserFIC setup is missing for tenant {tenantId}. " +
                $"Provision the user FIC binding and supply a CI-issued assertion in {variableName}.");
        }

        internal static async Task<string> AcquireLabAssertionAsync(IConfidentialClientApplication assertionApp = null)
        {
            assertionApp ??= CreateCertificateClientBuilder(AssertionClientId)
                .WithCacheOptions(CacheOptions.EnableSharedCacheOptions)
                .Build();

            var result = await assertionApp.AcquireTokenForClient(s_exchangeScopes)
                .ExecuteAsync()
                .ConfigureAwait(false);

            return result.AccessToken;
        }
    }
}
