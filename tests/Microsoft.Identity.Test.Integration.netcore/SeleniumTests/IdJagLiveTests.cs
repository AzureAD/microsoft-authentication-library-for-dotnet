using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Internal.Logger;
using Microsoft.Identity.Client.UI;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Integration.Infrastructure;
using Microsoft.Identity.Test.LabInfrastructure;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.SeleniumTests
{
    [TestClass]
    [DoNotParallelize]
    public class IdJagLiveTests
    {
        private const string TenantId = "10c419d4-4a50-45b2-aa4e-919fb84df24f";
        private const string ClientId = "74d23e75-cd50-48d0-8da8-5cc19ed5bb89";
        private const string Authority = "https://login.microsoftonline.com/" + TenantId;
        private const string Audience = "https://id4slab1.onmicrosoft.com/msal-id-jag/bd882607-9f3a-47e2-8517-4188efba08ca";
        private const string Resource = "https://resource.example.test/api";
        private static readonly string[] s_scopes = { "files.read" };
        private static readonly string[] s_signInScopes = { "openid", "profile", "offline_access" };
        private static readonly Dictionary<string, (string, bool)> s_routingParameters = new Dictionary<string, (string, bool)>
        {
            ["dc"] = ("ESTS-PUB-WUS3-FD345-100", false)
        };

        private UserConfig _user;
        private X509Certificate2 _certificate;
        private HttpSnifferClientFactory _httpFactory;
        private byte[] _serializedCache;

        public TestContext TestContext { get; set; }

        [TestInitialize]
        public void Initialize()
        {
            ApplicationBase.ResetStateForTest();
            _httpFactory = new HttpSnifferClientFactory(logHttpTraffic: false);
        }

        private async Task LoadUserAndCertificateAsync()
        {
            TestContext.WriteLine("ID-JAG setup: loading the existing lab user.");
            _user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserPublicCloud).ConfigureAwait(false);
            Assert.AreEqual(TenantId, _user.TenantId);
            TestContext.WriteLine("ID-JAG setup: loading the existing LabAuth application certificate.");
            _certificate = await LabResponseHelper.KeyVaultSecretsProviderMsid
                .GetCertificateWithPrivateMaterialAsync("LabAuth").ConfigureAwait(false);
        }

        [TestCleanup]
        public void Cleanup()
        {
            _certificate?.Dispose();
            _httpFactory?.GetHttpClient().Dispose();
            _httpFactory?.RequestsAndResponses.Clear();
            HttpSnifferClientFactory.LastHttpContentData = null;
            if (_serializedCache is not null)
            {
                Array.Clear(_serializedCache, 0, _serializedCache.Length);
            }
        }

        [TestMethod]
        [TestCategory(TestCategories.Selenium)]
        [TestCategory("IdJagAutomated")]
        [Timeout(180000, CooperativeCancellation = true)]
        public Task AutomatedAuthorizationCodeIssuesIdJagAsync() => RunTokenScenarioAsync(async () =>
        {
            // Arrange
            await LoadUserAndCertificateAsync().ConfigureAwait(false);
            string redirectUri = SeleniumWebUI.FindFreeLocalhostRedirectUri() + "/web";
            var app = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority(Authority)
                .WithCertificate(_certificate)
                .WithRedirectUri(redirectUri)
                .WithHttpClientFactory(_httpFactory)
                .WithExtraQueryParameters(s_routingParameters)
                .WithExperimentalFeatures()
                .Build();
            var authorization = await GetAuthorizationCodeAsync(app, redirectUri, s_signInScopes, Prompt.Consent).ConfigureAwait(false);
            _httpFactory.RequestsAndResponses.Clear();
            HttpSnifferClientFactory.LastHttpContentData = null;

            // Act
            var grant = await app.AcquireTokenByAuthorizationCode(s_scopes, authorization.Code)
                .WithPkceCodeVerifier(authorization.Verifier)
                .WithIdJag(Audience, Resource)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);

            // Assert
            AssertGrant(grant);
            Assert.AreEqual(TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
            AssertTokenRequest("authorization_code");
        });

        [TestMethod]
        [TestCategory(TestCategories.Selenium)]
        [TestCategory("IdJagAutomated")]
        [Timeout(180000, CooperativeCancellation = true)]
        public Task AutomatedRefreshTokenGrantPreservesCacheIsolationAsync() => RunTokenScenarioAsync(async () =>
        {
            // Arrange
            await LoadUserAndCertificateAsync().ConfigureAwait(false);
            string redirectUri = SeleniumWebUI.FindFreeLocalhostRedirectUri() + "/web";
            var app = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority(Authority)
                .WithCertificate(_certificate)
                .WithRedirectUri(redirectUri)
                .WithHttpClientFactory(_httpFactory)
                .WithExtraQueryParameters(s_routingParameters)
                .WithExperimentalFeatures()
                .Build();
            app.UserTokenCache.SetBeforeAccess(BeforeCacheAccess);
            app.UserTokenCache.SetAfterAccess(AfterCacheAccess);
            string[] ordinaryScopes = { "https://graph.microsoft.com/openid" };
            var authorization = await GetAuthorizationCodeAsync(app, redirectUri, ordinaryScopes, Prompt.Consent).ConfigureAwait(false);
            var session = await app.AcquireTokenByAuthorizationCode(ordinaryScopes, authorization.Code)
                .WithPkceCodeVerifier(authorization.Verifier)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);
            Assert.IsNotNull(_serializedCache);
            _httpFactory.RequestsAndResponses.Clear();
            HttpSnifferClientFactory.LastHttpContentData = null;

            // Act
            var grant = await app.AcquireTokenSilent(s_scopes, session.Account)
                .WithIdJag(Audience, Resource)
                .WithForceRefresh(true)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);

            // Assert
            AssertGrant(grant);
            Assert.AreEqual(TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
            Assert.IsNotNull(await app.GetAccountAsync(session.Account.HomeAccountId.Identifier).ConfigureAwait(false));
            AssertTokenRequest("refresh_token");
            var ordinary = await app.AcquireTokenSilent(session.Scopes, session.Account)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
            Assert.IsTrue(string.Equals(session.AccessToken, ordinary.AccessToken, StringComparison.Ordinal), "The ordinary token must remain cached.");
        });

        [TestMethod]
        [TestCategory(TestCategories.Selenium)]
        [TestCategory("IdJagAutomated")]
        [Timeout(180000, CooperativeCancellation = true)]
        public Task AutomatedOnBehalfOfIssuesIdJagWithValidatedAssertionAsync() => RunTokenScenarioAsync(async () =>
        {
            // Arrange
            await LoadUserAndCertificateAsync().ConfigureAwait(false);
            var upstreamConfiguration = await LabResponseHelper.GetAppConfigAsync(KeyVaultSecrets.AppS2S).ConfigureAwait(false);
            string redirectUri = SeleniumWebUI.FindFreeLocalhostRedirectUri() + "/";
            var upstream = ConfidentialClientApplicationBuilder.Create(upstreamConfiguration.AppId)
                .WithAuthority(Authority)
                .WithCertificate(_certificate)
                .WithRedirectUri(redirectUri)
                .WithHttpClientFactory(_httpFactory)
                .WithExtraQueryParameters(s_routingParameters)
                .Build();
            var middleTier = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority(Authority)
                .WithCertificate(_certificate)
                .WithHttpClientFactory(_httpFactory)
                .WithExtraQueryParameters(s_routingParameters)
                .WithExperimentalFeatures()
                .Build();
            string[] upstreamScopes = { $"api://{ClientId}/access_as_user" };
            var authorization = await GetAuthorizationCodeAsync(upstream, redirectUri, upstreamScopes, Prompt.SelectAccount).ConfigureAwait(false);
            var upstreamToken = await upstream.AcquireTokenByAuthorizationCode(upstreamScopes, authorization.Code)
                .WithPkceCodeVerifier(authorization.Verifier)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);
            await ValidateIncomingAssertionAsync(upstreamToken.AccessToken, upstreamConfiguration.AppId).ConfigureAwait(false);
            _httpFactory.RequestsAndResponses.Clear();
            HttpSnifferClientFactory.LastHttpContentData = null;

            // Act
            var grant = await middleTier.AcquireTokenOnBehalfOf(s_scopes, new UserAssertion(upstreamToken.AccessToken))
                .WithIdJag(Audience, Resource)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);

            // Assert
            AssertGrant(grant);
            Assert.AreEqual(TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
            AssertTokenRequest("urn:ietf:params:oauth:grant-type:jwt-bearer");
        });

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [TestCategory("IdJagAutomated")]
        [TestCategory("IdJagHeadless")]
        [Timeout(180000, CooperativeCancellation = true)]
        public Task AutomatedPasswordGrantIssuesRequestedTokenAsync(bool idJag) => RunTokenScenarioAsync(async () =>
        {
            // Arrange
            await LoadUserAndCertificateAsync().ConfigureAwait(false);
            var app = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority(Authority)
                .WithCertificate(_certificate)
                .WithHttpClientFactory(_httpFactory)
                .WithExtraQueryParameters(s_routingParameters)
                .WithExperimentalFeatures()
                .Build();
            TestContext.WriteLine("ID-JAG password scenario: loading the existing lab user's password.");
            string password = _user.GetOrFetchPassword();
            string[] scopes = idJag ? s_scopes : new[] { "https://graph.microsoft.com/openid" };
            var request = ((IByUsernameAndPassword)app).AcquireTokenByUsernamePassword(scopes, _user.Upn, password);
            if (idJag)
            {
                request.WithIdJag(Audience, Resource);
            }
            _httpFactory.RequestsAndResponses.Clear();
            HttpSnifferClientFactory.LastHttpContentData = null;

            // Act
            TestContext.WriteLine(idJag ? "ID-JAG password scenario: requesting the grant." : "ID-JAG password scenario: requesting the ordinary-token control.");
            var result = await request.ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.AccessToken));
            Assert.AreEqual("Bearer", result.TokenType);
            AssertTokenRequest("password", idJag);
            if (idJag)
            {
                AssertGrant(result);
            }
        });

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [TestCategory("IdJagAutomated")]
        [TestCategory("IdJagHeadless")]
        [Timeout(180000, CooperativeCancellation = true)]
        public Task AutomatedUserFicGrantIssuesRequestedTokenAsync(bool idJag) => RunTokenScenarioAsync(async () =>
        {
            // Arrange
            var userObjectId = new Guid("85d5a969-b5bf-4acd-8d9f-43155a92e090");
            string[] tokenExchangeScopes = { "api://AzureADTokenExchange/.default" };
            _certificate = CertificateHelper.FindCertificateByName(Microsoft.Identity.Test.Unit.TestConstants.AutomationTestCertName);
            var app = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority(Authority)
                .WithCertificate(_certificate)
                .WithHttpClientFactory(_httpFactory)
                .WithExtraQueryParameters(s_routingParameters)
                .WithExperimentalFeatures()
                .Build();
            TestContext.WriteLine("ID-JAG UserFIC scenario: acquiring the ordinary-user assertion.");
            var assertion = await app.AcquireTokenForClient(tokenExchangeScopes)
                .ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);
            string[] scopes = idJag ? s_scopes : new[] { "https://graph.microsoft.com/openid" };
            var request = ((IByUserFederatedIdentityCredential)app)
                .AcquireTokenByUserFederatedIdentityCredential(scopes, userObjectId, assertion.AccessToken);
            if (idJag)
            {
                request.WithIdJag(Audience, Resource);
            }
            _httpFactory.RequestsAndResponses.Clear();
            HttpSnifferClientFactory.LastHttpContentData = null;

            // Act
            TestContext.WriteLine(idJag ? "ID-JAG UserFIC scenario: requesting the grant." : "ID-JAG UserFIC scenario: requesting the ordinary-token control.");
            var result = await request.ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.AccessToken));
            Assert.AreEqual("Bearer", result.TokenType);
            AssertTokenRequest("user_fic", idJag);
            if (idJag)
            {
                AssertGrant(result);
            }
        });

        private static async Task RunTokenScenarioAsync(Func<Task> scenario)
        {
            try
            {
                await scenario().ConfigureAwait(false);
            }
            catch (MsalException exception)
            {
                string correlation = Guid.TryParse(exception.CorrelationId, out var value) ? value.ToString() : "unavailable";
                string[] knownErrors = { "invalid_request", "invalid_client", "invalid_grant", "invalid_scope", "invalid_target", "unauthorized_client", "unsupported_grant_type", "interaction_required", "consent_required", "access_denied", "temporarily_unavailable", "server_error" };
                string error = knownErrors.Contains(exception.ErrorCode, StringComparer.Ordinal) ? exception.ErrorCode : "unclassified";
                string serviceCodes = "unavailable";
                if (exception is MsalServiceException serviceException && !string.IsNullOrWhiteSpace(serviceException.ResponseBody))
                {
                    try
                    {
                        using var response = JsonDocument.Parse(serviceException.ResponseBody);
                        if (response.RootElement.ValueKind == JsonValueKind.Object &&
                            response.RootElement.TryGetProperty("error_codes", out var codes) && codes.ValueKind == JsonValueKind.Array)
                        {
                            serviceCodes = string.Join(",", codes.EnumerateArray()
                                .Where(code => code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out _))
                                .Take(8).Select(code => code.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)));
                        }
                    }
                    catch (JsonException)
                    {
                        serviceCodes = "unavailable";
                    }
                }
                Assert.Fail($"Token acquisition failed ({exception.GetType().Name}); HTTP status: {(exception as MsalServiceException)?.StatusCode ?? 0}; error: {error}; service codes: {serviceCodes}; correlation ID: {correlation}.");
            }
        }

        private async Task<(string Code, string Verifier)> GetAuthorizationCodeAsync(
            IConfidentialClientApplication app, string redirectUri, string[] scopes, Prompt prompt)
        {
            string state = Guid.NewGuid().ToString("N");
            var request = app.GetAuthorizationRequestUrl(scopes).WithPrompt(prompt).WithPkce(out string verifier);
            request.WithExtraQueryParameters(new Dictionary<string, (string, bool)> { ["state"] = (state, false), ["dc"] = s_routingParameters["dc"] });
            var authorizationUri = await request.ExecuteAsync(TestContext.CancellationToken).ConfigureAwait(false);
            var browser = new SeleniumWebUI(driver => driver.PerformLogin(_user, prompt, false, false),
                TestContext, new NullLogger(), captureFailureDetails: false);
            Uri response;
            try
            {
                response = await browser.AcquireAuthorizationCodeAsync(authorizationUri, new Uri(redirectUri), TestContext.CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Assert.Fail($"Browser sign-in failed ({exception.GetType().Name}); sensitive diagnostics are omitted.");
                throw;
            }
            var parameters = HttpUtility.ParseQueryString(response.Query);
            Assert.IsTrue(string.Equals(state, parameters["state"], StringComparison.Ordinal), "Authorization state did not match.");
            var result = AuthorizationResult.FromUri(response.AbsoluteUri);
            Assert.AreEqual(AuthorizationStatus.Success, result.Status, "Browser authorization did not succeed.");
            return (result.Code, verifier);
        }

        private async Task ValidateIncomingAssertionAsync(string token, string upstreamClientId)
        {
            var http = _httpFactory.GetHttpClient();
            using var metadata = JsonDocument.Parse(await http.GetStringAsync(Authority + "/v2.0/.well-known/openid-configuration", TestContext.CancellationToken).ConfigureAwait(false));
            var keys = new JsonWebKeySet(await http.GetStringAsync(metadata.RootElement.GetProperty("jwks_uri").GetString(), TestContext.CancellationToken).ConfigureAwait(false));
            var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidIssuer = Authority + "/v2.0",
                ValidAudience = ClientId,
                IssuerSigningKeys = keys.GetSigningKeys(),
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                IncludeTokenOnFailedValidation = false,
                LogValidationExceptions = false
            }).ConfigureAwait(false);
            Assert.IsTrue(result.IsValid, "Incoming OBO assertion validation failed.");
            var jwt = (JsonWebToken)result.SecurityToken;
            Assert.IsTrue(string.Equals(TenantId, jwt.GetPayloadValue<string>("tid"), StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(string.Equals(_user.ObjectId.ToString(), jwt.GetPayloadValue<string>("oid"), StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(string.Equals(upstreamClientId, jwt.GetPayloadValue<string>("azp"), StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(jwt.GetPayloadValue<string>("scp").Split(' ').Contains("access_as_user", StringComparer.Ordinal));
        }

        private void AssertTokenRequest(string grantType, bool idJag = true)
        {
            Assert.IsTrue(_httpFactory.RequestsAndResponses.Any(pair => pair.Item1.Method == HttpMethod.Post &&
                pair.Item1.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)), "A token endpoint request must be recorded.");
            Assert.IsNotNull(HttpSnifferClientFactory.LastHttpContentData, "The token request body must be captured before disposal.");
            var body = HttpUtility.ParseQueryString(HttpSnifferClientFactory.LastHttpContentData);
            Assert.AreEqual(grantType, body["grant_type"]);
            if (!idJag)
            {
                Assert.IsNull(body["requested_token_type"]);
                Assert.IsNull(body["idjag_resource"]);
                Assert.IsNull(body["idjag_scope"]);
                return;
            }
            Assert.AreEqual("urn:ietf:params:oauth:token-type:id-jag", body["requested_token_type"]);
            Assert.AreEqual(Resource, body["idjag_resource"]);
            Assert.AreEqual("files.read", body["idjag_scope"]);
        }

        private static void AssertGrant(AuthenticationResult result)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.AccessToken));
            Assert.AreEqual("Bearer", result.TokenType);
            Assert.IsTrue(result.ExpiresOn > DateTimeOffset.UtcNow);
            JsonWebToken grant;
            try
            {
                grant = new JsonWebToken(result.AccessToken);
            }
            catch (ArgumentException)
            {
                Assert.Fail("The service returned an unreadable ID-JAG; token contents are omitted.");
                throw;
            }
            Assert.AreEqual("oauth-id-jag+jwt", grant.Typ);
            Assert.IsTrue(grant.Audiences.Contains(Audience, StringComparer.Ordinal));
            Assert.IsTrue(string.Equals(Resource, grant.GetPayloadValue<string>("resource"), StringComparison.Ordinal));
            Assert.IsTrue(grant.GetPayloadValue<string>("scope").Split(' ').Contains("files.read", StringComparer.Ordinal));
        }

        private void BeforeCacheAccess(TokenCacheNotificationArgs args)
        {
            if (_serializedCache is not null)
            {
                args.TokenCache.DeserializeMsalV3(_serializedCache, shouldClearExistingCache: true);
            }
        }

        private void AfterCacheAccess(TokenCacheNotificationArgs args)
        {
            if (args.HasStateChanged)
            {
                _serializedCache = args.TokenCache.SerializeMsalV3();
            }
        }
    }
}