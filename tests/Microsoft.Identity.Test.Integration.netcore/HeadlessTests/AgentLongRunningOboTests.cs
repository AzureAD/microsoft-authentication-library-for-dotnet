// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.LabInfrastructure;
using Microsoft.Identity.Test.Unit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MsalAgentIdentity.LongRunningObo;

namespace Microsoft.Identity.Test.Integration.HeadlessTests
{
    /// <summary>
    /// Long-running OBO as an agent identity, using the reference implementation in .github/skills/msal-agent-long-running-obo.
    /// </summary>
    [TestClass]
    public class AgentLongRunningOboTests
    {
        private const string BlueprintClientId = "aab5089d-e764-47e3-9f28-cc11c2513821";
        private const string TenantId = "10c419d4-4a50-45b2-aa4e-919fb84df24f";
        private const string AgentIdentity = "ab18ca07-d139-4840-8b3b-4be9610c6ed5";
        private const string AgentUserUpn = "agentuser1@id4slab1.onmicrosoft.com";
        private const string Authority = "https://login.microsoftonline.com/" + TenantId + "/";
        private const string BlueprintScope = "api://" + BlueprintClientId + "/.default";
        private static readonly string[] s_graphScopes = { "https://graph.microsoft.com/.default" };

        [TestInitialize]
        public void TestInitialize()
        {
            ApplicationBase.ResetStateForTest();
        }

        [TestMethod]
        [Ignore("Blocked: no lab client has consent for the blueprint API in ID4SLAB1. " +
                "Error: AADSTS65001 for AppS2S (54a2d933) requesting api://aab5089d-e764-47e3-9f28-cc11c2513821/.default. " +
                "Remove this attribute once AppS2S has admin consent for a delegated scope of the blueprint.")]
        public async Task LongRunningObo_AsAgentIdentity_RefreshesWithAgentRefreshToken_TestAsync()
        {
            // Arrange
            string userToken = await AcquireUserTokenForBlueprintAsync().ConfigureAwait(false);
            string userObjectId = ReadClaim(userToken, "oid");
            string sessionKey = $"{userObjectId}.{TenantId}.{Guid.NewGuid()}";

            var agent = new AgentLongRunningOboClient(CreateBlueprint(), AgentIdentity, Authority);
            var agentCache = ((ConfidentialClientApplication)agent.AgentApplication).UserTokenCacheInternal.Accessor;

            // Act
            AuthenticationResult started = await agent.StartSessionAsync(userToken, s_graphScopes, sessionKey).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, started.AuthenticationResultMetadata.TokenSource);
            AssertIssuedToAgentIdentityForUser(started.AccessToken, userObjectId);

            var refreshTokens = agentCache.GetAllRefreshTokens();
            Assert.HasCount(1, refreshTokens, "The OBO response for the agent identity did not include a refresh token.");
            Assert.AreEqual(sessionKey, refreshTokens.Single().OboCacheKey);
            Assert.AreEqual(AgentIdentity, refreshTokens.Single().ClientId);

            // Act
            AuthenticationResult cached = await agent.AcquireTokenAsync(s_graphScopes, sessionKey).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);

            // Act: redeem the refresh token of the agent identity, with a blueprint token as the client assertion
            AuthenticationResult refreshed = await agent.AcquireTokenAsync(s_graphScopes, sessionKey, forceRefresh: true).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
            AssertIssuedToAgentIdentityForUser(refreshed.AccessToken, userObjectId);
            Assert.HasCount(1, agentCache.GetAllRefreshTokens());

            // Act
            bool removed = await agent.StopSessionAsync(sessionKey).ConfigureAwait(false);
            MsalClientException exception = await AssertException.TaskThrowsAsync<MsalClientException>(
                () => agent.AcquireTokenAsync(s_graphScopes, sessionKey)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(removed);
            Assert.AreEqual(MsalError.OboCacheKeyNotInCacheError, exception.ErrorCode);
            Assert.IsTrue(AgentLongRunningOboClient.RequiresNewSession(exception));
        }

        /// <summary>
        /// Covers the refresh leg of long-running OBO without needing consent for the blueprint API: the agent identity
        /// redeems its own refresh token, with a blueprint token as the client assertion. The refresh token comes from
        /// the agent user flow instead of OBO.
        /// </summary>
        [TestMethod]
        public async Task AgentIdentity_RedeemsItsRefreshToken_WithBlueprintAssertion_TestAsync()
        {
            // Arrange
            IConfidentialClientApplication blueprint = CreateBlueprint();
            var agent = new AgentLongRunningOboClient(blueprint, AgentIdentity, Authority);
            var agentCache = ((ConfidentialClientApplication)agent.AgentApplication).UserTokenCacheInternal.Accessor;

            AuthenticationResult agentAssertion = await agent.AgentApplication
                .AcquireTokenForClient(new[] { AgentLongRunningOboClient.TokenExchangeScope })
                .ExecuteAsync()
                .ConfigureAwait(false);

            AuthenticationResult signedIn = await ((IByUserFederatedIdentityCredential)agent.AgentApplication)
                .AcquireTokenByUserFederatedIdentityCredential(s_graphScopes, AgentUserUpn, agentAssertion.AccessToken)
                .ExecuteAsync()
                .ConfigureAwait(false);

            Assert.HasCount(1, agentCache.GetAllRefreshTokens(), "The agent identity did not receive a refresh token.");
            Assert.AreEqual(AgentIdentity, agentCache.GetAllRefreshTokens().Single().ClientId);

            // Act
            AuthenticationResult refreshed = await agent.AgentApplication
                .AcquireTokenSilent(s_graphScopes, signedIn.Account)
                .WithForceRefresh(true)
                .ExecuteAsync()
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
            AssertIssuedToAgentIdentityForUser(refreshed.AccessToken, ReadClaim(signedIn.AccessToken, "oid"));
            Assert.HasCount(1, agentCache.GetAllRefreshTokens());
            Assert.HasCount(1, ((ConfidentialClientApplication)blueprint).AppTokenCacheInternal.Accessor.GetAllAccessTokens(),
                "The blueprint token should be acquired once and reused for every request of the agent identity.");
        }

        private static IConfidentialClientApplication CreateBlueprint()
        {
            X509Certificate2 certificate = CertificateHelper.FindCertificateByName(TestConstants.AutomationTestCertName);

            return ConfidentialClientApplicationBuilder
                .Create(BlueprintClientId)
                .WithAuthority(Authority)
                .WithCertificate(certificate, sendX5C: true)
                .Build();
        }

        // Stands in for the client that the user signs in to, which requests a token for the blueprint.
        // The blueprint can't sign in users itself: ROPC as the blueprint fails with AADSTS82002.
        private static async Task<string> AcquireUserTokenForBlueprintAsync()
        {
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserPublicCloud).ConfigureAwait(false);
            var clientApp = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.AppS2S).ConfigureAwait(false);

            IPublicClientApplication pca = PublicClientApplicationBuilder
                .Create(clientApp.AppId)
                .WithAuthority(Authority)
                .Build();

#pragma warning disable CS0618 // Type or member is obsolete
            AuthenticationResult result = await pca
                .AcquireTokenByUsernamePassword(new[] { BlueprintScope }, user.Upn, user.GetOrFetchPassword())
                .ExecuteAsync()
                .ConfigureAwait(false);
#pragma warning restore CS0618

            return result.AccessToken;
        }

        private static void AssertIssuedToAgentIdentityForUser(string accessToken, string userObjectId)
        {
            Assert.AreEqual(AgentIdentity, ReadClaim(accessToken, "appid") ?? ReadClaim(accessToken, "azp"));
            Assert.AreEqual(userObjectId, ReadClaim(accessToken, "oid"));
            Assert.IsNotNull(ReadClaim(accessToken, "scp"), "Expected a delegated token.");
        }

        private static string ReadClaim(string jwt, string claimType)
        {
            return new JwtSecurityTokenHandler().ReadJwtToken(jwt).Claims.FirstOrDefault(c => c.Type == claimType)?.Value;
        }
    }
}
