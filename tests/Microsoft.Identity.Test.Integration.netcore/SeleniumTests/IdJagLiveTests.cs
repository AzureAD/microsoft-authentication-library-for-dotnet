using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Internal.Logger;
using Microsoft.Identity.Client.Platforms.Shared.DefaultOSBrowser;
using Microsoft.Identity.Client.Platforms.Shared.Desktop.OsBrowser;
using Microsoft.Identity.Client.Utils;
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
        private static readonly string[] s_signInScopes = { "openid", "profile", "offline_access" };
        private const string AutomatedTenantId = "10c419d4-4a50-45b2-aa4e-919fb84df24f";
        private const string AutomatedClientId = "74d23e75-cd50-48d0-8da8-5cc19ed5bb89";
        private const string AutomatedUpstreamClientId = "54a2d933-8bf8-483b-a8f8-0a31924f3c1f";
        private const string AutomatedRasAudience = "https://id4slab1.onmicrosoft.com/msal-id-jag/bd882607-9f3a-47e2-8517-4188efba08ca";
        private const string AutomatedResource = "https://resource.example.test/api";
        private const string AutomatedScope = "files.read";
        private const string AutomatedDeployment = "ESTS-PUB-WUS3-FD345-100";
        private const string AutomatedCertificateName = "LabAuth";

        public TestContext TestContext { get; set; }

        [TestInitialize]
        public void TestInitialize()
        {
            ApplicationBase.ResetStateForTest();
        }

        [RunOn(SkipConditions.OneBranchBuild)]
        [TestCategory("IdJagAutomatedPrerequisites")]
        public async Task AutomatedLabPrerequisitesAreAvailableAsync()
        {
            // Arrange
            var settings = await ReadScenarioSettingsAsync().ConfigureAwait(false);

            // Act
            using var certificate = await LoadScenarioCertificateAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AutomatedTenantId, settings.TenantId);
            Assert.AreEqual(AutomatedClientId, settings.ClientId);
            Assert.AreEqual(settings.AutomatedUser.ObjectId.ToString(), settings.PrincipalId);
            Assert.AreNotEqual(AutomatedUpstreamClientId, settings.ClientId);
            Assert.IsTrue(certificate.HasPrivateKey, "The application certificate must have an accessible private key.");
            Assert.IsTrue(certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow, "The application certificate must be currently valid.");
        }

        [RunOn(SkipConditions.OneBranchBuild)]
        [TestCategory(TestCategories.Selenium)]
        [TestCategory("IdJagAutomated")]
        [TestCategory("IdJagAutomatedAuthorizationCode")]
        public async Task AutomatedAuthorizationCodeIssuesIdJagAsync()
        {
            // Arrange
            var settings = await ReadScenarioSettingsAsync().ConfigureAwait(false);
            using var certificate = await LoadScenarioCertificateAsync().ConfigureAwait(false);
            using var factory = new RoutedHttpClientFactory(settings.Deployment);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            string redirectUri = SeleniumWebUI.FindFreeLocalhostRedirectUri() + "/web";
            var app = BuildApp(settings, certificate, factory, redirectUri);
            byte[] serializedCache = null;
            AttachSerializedCache(app, () => serializedCache, data => serializedCache = data);

            try
            {
                // Act
                var grant = await SignInAsync(app, settings, redirectUri, cancellation.Token, requestIdJag: true)
                    .ConfigureAwait(false);

                // Assert
                AssertGrant(grant, settings);
                var identity = ReadJwt(grant.IdToken);
                Assert.IsTrue(string.Equals(identity.GetPayloadValue<string>("oid"), settings.PrincipalId,
                    StringComparison.OrdinalIgnoreCase), "The signed-in user must match the configured consent principal.");
                Assert.AreEqual(TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
                Assert.IsGreaterThan(0, factory.TokenRequests, "The authorization code must be redeemed at ESTS.");
                Assert.IsNotNull(serializedCache, "The authorization-code ID-JAG must be persisted.");
                using var cache = JsonDocument.Parse(serializedCache);
                Assert.IsTrue(cache.RootElement.GetProperty("AccessToken").EnumerateObject().Any(entry =>
                    string.Equals(entry.Value.GetProperty("secret").GetString(), grant.AccessToken, StringComparison.Ordinal)),
                    "The issued grant must be present in the serialized cache.");
            }
            catch (MsalException exception)
            {
                Assert.Fail(DescribeFailure(exception, "authorization-code ID-JAG issuance"));
            }
            finally
            {
                if (serializedCache is not null)
                {
                    Array.Clear(serializedCache, 0, serializedCache.Length);
                }
            }
        }

        [RunOn(SkipConditions.OneBranchBuild)]
        [TestCategory(TestCategories.Selenium)]
        [TestCategory("IdJagAutomated")]
        [TestCategory("IdJagAutomatedRefreshToken")]
        public async Task AutomatedRefreshTokenGrantPreservesCacheIsolationAsync()
        {
            // Arrange
            var settings = await ReadScenarioSettingsAsync().ConfigureAwait(false);
            using var certificate = await LoadScenarioCertificateAsync().ConfigureAwait(false);
            using var factory = new RoutedHttpClientFactory(settings.Deployment);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            string redirectUri = SeleniumWebUI.FindFreeLocalhostRedirectUri() + "/web";
            var app = BuildApp(settings, certificate, factory, redirectUri);
            byte[] serializedCache = null;
            Action<byte[]> writeCache = data =>
            {
                if (serializedCache is not null)
                {
                    Array.Clear(serializedCache, 0, serializedCache.Length);
                }
                serializedCache = data;
            };
            AttachSerializedCache(app, () => serializedCache, writeCache);
            string stage = "authorization-code session bootstrap";

            try
            {
                var session = await SignInAsync(app, settings, redirectUri, cancellation.Token).ConfigureAwait(false);
                Assert.IsNotNull(session.Account, "Normal sign-in must establish an account and refresh-token session.");
                var identity = ReadJwt(session.IdToken);
                Assert.IsTrue(string.Equals(identity.GetPayloadValue<string>("oid"), settings.PrincipalId,
                    StringComparison.OrdinalIgnoreCase), "The signed-in user must match the configured lab user.");

                // Act
                stage = "initial ID-JAG refresh-token grant";
                int requestsBeforeGrant = factory.TokenRequests;
                var grant = await app.AcquireTokenSilent(settings.Scopes, session.Account)
                    .WithIdJag(settings.Audience, settings.Resource)
                    .ExecuteAsync(cancellation.Token).ConfigureAwait(false);

                // Assert
                AssertGrant(grant, settings);
                Assert.AreEqual(TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
                Assert.IsGreaterThan(requestsBeforeGrant, factory.TokenRequests, "The first grant must reach ESTS.");
                AssertCachedTokens(serializedCache, session.AccessToken, grant.AccessToken);

                var restarted = BuildApp(settings, certificate, factory, redirectUri);
                AttachSerializedCache(restarted, () => serializedCache, writeCache);
                var account = await restarted.GetAccountAsync(session.Account.HomeAccountId.Identifier).ConfigureAwait(false);
                Assert.IsNotNull(account, "The serialized session must restore the signed-in account.");

                if (grant.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(6))
                {
                    stage = "ID-JAG cache read after restart";
                    int requestsBeforeCacheHit = factory.TokenRequests;
                    var cached = await restarted.AcquireTokenSilent(settings.Scopes, account)
                        .WithIdJag(settings.Audience, settings.Resource)
                        .ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                    Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                    Assert.AreEqual(requestsBeforeCacheHit, factory.TokenRequests, "A cache hit must not request another token.");
                    Assert.IsTrue(string.Equals(grant.AccessToken, cached.AccessToken, StringComparison.Ordinal),
                        "The matching grant must survive serialization.");
                }
                else
                {
                    TestContext.WriteLine("Cache-hit check not exercised: grant lifetime is too close to MSAL's expiry buffer. Persistence and force-refresh checks still run.");
                }

                stage = "forced ID-JAG refresh";
                int requestsBeforeRefresh = factory.TokenRequests;
                var refreshed = await restarted.AcquireTokenSilent(settings.Scopes, account)
                    .WithIdJag(settings.Audience, settings.Resource).WithForceRefresh(true)
                    .ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                AssertGrant(refreshed, settings);
                Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
                Assert.IsGreaterThan(requestsBeforeRefresh, factory.TokenRequests, "Force-refresh must reach ESTS.");
                AssertCachedTokens(serializedCache, session.AccessToken, refreshed.AccessToken);

                stage = "ordinary-token cache read";
                int requestsBeforeOrdinary = factory.TokenRequests;
                var ordinary = await restarted.AcquireTokenSilent(s_signInScopes, account)
                    .ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(requestsBeforeOrdinary, factory.TokenRequests);
                Assert.IsTrue(string.Equals(session.AccessToken, ordinary.AccessToken, StringComparison.Ordinal),
                    "An ordinary request must return the original access token, not an ID-JAG.");

                stage = "ordinary-token refresh";
                var ordinaryRefresh = await restarted.AcquireTokenSilent(new[] { "https://graph.microsoft.com/openid" }, account)
                    .WithForceRefresh(true).ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                Assert.AreEqual(TokenSource.IdentityProvider, ordinaryRefresh.AuthenticationResultMetadata.TokenSource);
                AssertCachedTokens(serializedCache, ordinaryRefresh.AccessToken, refreshed.AccessToken);
                TestContext.WriteLine("Live ID-JAG issuance, session restoration, force-refresh, and cache isolation passed. RAS redemption was not tested.");
            }
            catch (MsalException exception)
            {
                Assert.Fail(DescribeFailure(exception, stage));
            }
            finally
            {
                if (serializedCache is not null)
                {
                    Array.Clear(serializedCache, 0, serializedCache.Length);
                }
            }
        }

        [RunOn(SkipConditions.OneBranchBuild)]
        [TestCategory(TestCategories.Selenium)]
        [TestCategory("IdJagAutomated")]
        [TestCategory("IdJagAutomatedObo")]
        public async Task AutomatedOnBehalfOfIssuesIdJagWithValidatedAssertionAsync()
        {
            // Arrange
            var settings = await ReadScenarioSettingsAsync().ConfigureAwait(false);
            var obo = (ClientId: AutomatedUpstreamClientId, Scope: $"api://{settings.ClientId}/access_as_user");
            using var certificate = await LoadScenarioCertificateAsync().ConfigureAwait(false);
            using var factory = new RoutedHttpClientFactory(settings.Deployment);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            string redirectUri = GetOboRedirectUri(SeleniumWebUI.FindFreeLocalhostRedirectUri());
            var upstream = BuildApp(settings, certificate, factory, redirectUri, obo.ClientId);
            var middleTier = BuildApp(settings, certificate, factory, redirectUri);
            byte[] serializedCache = null;
            AttachSerializedCache(middleTier, () => serializedCache, data =>
            {
                if (serializedCache is not null)
                {
                    Array.Clear(serializedCache, 0, serializedCache.Length);
                }
                serializedCache = data;
            });
            string stage = "upstream sign-in for middle-tier access token";

            try
            {
                var session = await SignInAsync(upstream, settings, redirectUri, cancellation.Token, scopes: new[] { obo.Scope })
                    .ConfigureAwait(false);
                stage = "incoming OBO access-token validation";
                await ValidateOboAssertionAsync(session.AccessToken, settings, obo.ClientId, factory.GetHttpClient(), cancellation.Token)
                    .ConfigureAwait(false);
                var assertion = new UserAssertion(session.AccessToken);

                // Act
                stage = "initial OBO ID-JAG issuance";
                int requestsBeforeGrant = factory.TokenRequests;
                var grant = await middleTier.AcquireTokenOnBehalfOf(settings.Scopes, assertion)
                    .WithIdJag(settings.Audience, settings.Resource).ExecuteAsync(cancellation.Token).ConfigureAwait(false);

                // Assert
                AssertGrant(grant, settings);
                Assert.AreEqual(TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
                Assert.IsGreaterThan(requestsBeforeGrant, factory.TokenRequests, "The first OBO grant must reach ESTS.");
                AssertCachedGrant(serializedCache, grant.AccessToken);
                var restarted = BuildApp(settings, certificate, factory, redirectUri);
                AttachSerializedCache(restarted, () => serializedCache, data =>
                {
                    Array.Clear(serializedCache, 0, serializedCache.Length);
                    serializedCache = data;
                });
                if (grant.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(6))
                {
                    stage = "OBO ID-JAG cache read after restart";
                    int requestsBeforeCacheHit = factory.TokenRequests;
                    var cached = await restarted.AcquireTokenOnBehalfOf(settings.Scopes, assertion)
                        .WithIdJag(settings.Audience, settings.Resource).ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                    Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                    Assert.AreEqual(requestsBeforeCacheHit, factory.TokenRequests);
                    Assert.IsTrue(string.Equals(grant.AccessToken, cached.AccessToken, StringComparison.Ordinal),
                        "OBO must reuse the matching grant after cache restoration.");
                }
                else
                {
                    TestContext.WriteLine("OBO cache-hit check not exercised: grant lifetime is too close to MSAL's expiry buffer.");
                }

                stage = "forced OBO ID-JAG refresh";
                int requestsBeforeRefresh = factory.TokenRequests;
                var refreshed = await restarted.AcquireTokenOnBehalfOf(settings.Scopes, assertion)
                    .WithIdJag(settings.Audience, settings.Resource).WithForceRefresh(true)
                    .ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                AssertGrant(refreshed, settings);
                Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
                Assert.IsGreaterThan(requestsBeforeRefresh, factory.TokenRequests);
                AssertCachedGrant(serializedCache, refreshed.AccessToken);
            }
            catch (MsalException exception)
            {
                Assert.Fail(DescribeFailure(exception, stage));
            }
            finally
            {
                if (serializedCache is not null)
                {
                    Array.Clear(serializedCache, 0, serializedCache.Length);
                }
            }
        }

        private static string GetOboRedirectUri(string localhostRedirectUri)
        {
            var redirectUri = new UriBuilder(localhostRedirectUri)
            {
            Path = "/"
            };
            return redirectUri.Uri.AbsoluteUri;
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        public void OboRedirectMatchesRegisteredApplication()
        {
            // Arrange
            const string localhostRedirectUri = "http://localhost:12345";

            // Act
            var redirectUri = new Uri(GetOboRedirectUri(localhostRedirectUri));

            // Assert
            Assert.AreEqual(Uri.UriSchemeHttp, redirectUri.Scheme);
            Assert.AreEqual("localhost", redirectUri.Host);
            Assert.AreEqual(12345, redirectUri.Port);
            Assert.AreEqual("/", redirectUri.AbsolutePath);
        }

        private static Prompt GetSignInPrompt(string clientId)
        {
            return string.Equals(clientId, AutomatedClientId, StringComparison.OrdinalIgnoreCase)
                ? Prompt.Consent
                : Prompt.SelectAccount;
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow(AutomatedClientId, true)]
        [DataRow("74D23E75-CD50-48D0-8DA8-5CC19ED5BB89", true)]
        [DataRow(AutomatedUpstreamClientId, false)]
        [DataRow("11111111-1111-1111-1111-111111111111", false)]
        public void AutomatedConsentIsLimitedToDedicatedClient(string clientId, bool expectConsent)
        {
            // Act
            Prompt prompt = GetSignInPrompt(clientId);

            // Assert
            Assert.AreEqual(expectConsent ? Prompt.Consent : Prompt.SelectAccount, prompt);
        }

        private async Task<AuthenticationResult> SignInAsync(
            IConfidentialClientApplication app, Settings settings, string redirectUri, CancellationToken cancellationToken,
            bool requestIdJag = false, string[] scopes = null)
        {
            var signInScopes = scopes ?? s_signInScopes;
            Prompt prompt = GetSignInPrompt(app.AppConfig.ClientId);
            var authorization = app.GetAuthorizationRequestUrl(signInScopes).WithPkce(out string verifier);
            var authorizationUri = new UriBuilder(await authorization.ExecuteAsync(cancellationToken).ConfigureAwait(false));
            string state = Guid.NewGuid().ToString("N");
            authorizationUri.AppendOrReplaceQueryParameter("state", state);
            authorizationUri.AppendOrReplaceQueryParameter("prompt", prompt == Prompt.Consent ? "consent" : "select_account");
            authorizationUri.AppendOrReplaceQueryParameter("response_mode", "form_post");

            using var listenerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var redirect = new Uri(redirectUri);
            var listener = new HttpListenerInterceptor(new NullLogger());
            var responseTask = listener.ListenToSingleRequestAndRespondAsync(
                redirect.Port,
                redirect.AbsolutePath,
                response => new MessageAndHttpCode(HttpStatusCode.OK, "Sign-in response received. Return to the test runner."),
                listenerCancellation.Token);

            try
            {
                using var driver = SeleniumExtensions.CreateDefaultWebDriver();
                string authorizationUrl = RouteRequest(authorizationUri.Uri, settings.Deployment).AbsoluteUri;
                Assert.IsNotNull(driver, "Automated sign-in requires a Selenium browser.");
                driver.Navigate().GoToUrl(authorizationUrl);
                driver.PerformLogin(settings.AutomatedUser, prompt, false, false);
                var response = await responseTask.WaitAsync(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                Assert.IsTrue(response.IsFormPost, "The authorization endpoint must honor response_mode=form_post.");
                Assert.IsTrue(string.IsNullOrEmpty(response.RequestUri.Query), "Authorization data must be in the POST body.");
                var parameters = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(response.PostData));
                Assert.IsTrue(string.Equals(state, parameters["state"], StringComparison.Ordinal), "Authorization state did not match.");
                if (!string.IsNullOrEmpty(parameters["error"]))
                {
                    string errorBody = JsonSerializer.Serialize(new
                    {
                        error = parameters["error"],
                        error_description = parameters["error_description"]
                    });
                    var secrets = new[] { state, verifier, parameters["code"], parameters["access_token"], parameters["id_token"] }
                        .Where(value => !string.IsNullOrEmpty(value));
                    string diagnostic = JsonSerializer.Serialize(RedactResponseBody(errorBody, secrets),
                        new JsonSerializerOptions { WriteIndented = true });
                    string directory = Environment.GetEnvironmentVariable("MSAL_IDJAG_HTTP_CAPTURE_DIR");
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                        await File.WriteAllTextAsync(Path.Combine(directory, $"authorization-error-{Guid.NewGuid():N}.json"),
                            diagnostic, cancellationToken).ConfigureAwait(false);
                    }
                    Assert.Fail("Browser authorization failed: " + diagnostic);
                }
                Assert.IsFalse(string.IsNullOrWhiteSpace(parameters["code"]), "No authorization code was returned.");
                var redemption = app.AcquireTokenByAuthorizationCode(requestIdJag ? settings.Scopes : signInScopes, parameters["code"])
                    .WithPkceCodeVerifier(verifier);
                if (requestIdJag)
                {
                    redemption.WithIdJag(settings.Audience, settings.Resource);
                }
                return await redemption.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                listenerCancellation.Cancel();
                try
                {
                    await responseTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        private static IConfidentialClientApplication BuildApp(
            Settings settings, X509Certificate2 certificate, RoutedHttpClientFactory factory, string redirectUri, string clientId = null)
        {
            return ConfidentialClientApplicationBuilder.Create(clientId ?? settings.ClientId)
                .WithAuthority($"https://login.microsoftonline.com/{settings.TenantId}")
                .WithCertificate(certificate)
                .WithRedirectUri(redirectUri)
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpClientFactory(factory)
                .Build();
        }

        private static void AssertGrant(AuthenticationResult result, Settings settings)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.AccessToken), "ESTS must issue a grant.");
            Assert.AreEqual("Bearer", result.TokenType, "This test exercises the agreed grant-extension response contract.");
            Assert.IsTrue(result.ExpiresOn > DateTimeOffset.UtcNow, "The issued grant must not already be expired.");
            var jwt = ReadJwt(result.AccessToken);
            Assert.AreEqual("oauth-id-jag+jwt", jwt.Typ);
            Assert.IsTrue(jwt.Audiences.Contains(settings.Audience, StringComparer.Ordinal), "The grant audience must match the configured RAS.");
            Assert.IsTrue(jwt.Claims.Any(claim => claim.Type == "resource" && string.Equals(claim.Value, settings.Resource, StringComparison.Ordinal)),
                "The grant resource must match the configured resource.");
            Assert.IsTrue(jwt.GetPayloadValue<string>("scope").Split(' ').Contains(settings.Scopes[0], StringComparer.Ordinal),
                "The grant must contain the requested RAS scope.");
        }

        private static async Task ValidateOboAssertionAsync(
            string token, Settings settings, string upstreamClientId, HttpClient httpClient, CancellationToken cancellationToken)
        {
            string issuer = $"https://login.microsoftonline.com/{settings.TenantId}/v2.0";
            using var metadataResponse = await httpClient.GetAsync(issuer + "/.well-known/openid-configuration", cancellationToken)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, metadataResponse.StatusCode, "Failed to retrieve the tenant's OpenID configuration.");
            using var metadata = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            Assert.IsTrue(string.Equals(issuer, metadata.RootElement.GetProperty("issuer").GetString(), StringComparison.Ordinal),
                "Discovery must identify the configured tenant's v2 issuer.");
            using var keysResponse = await httpClient.GetAsync(metadata.RootElement.GetProperty("jwks_uri").GetString(), cancellationToken)
                .ConfigureAwait(false);
            Assert.AreEqual(HttpStatusCode.OK, keysResponse.StatusCode, "Failed to retrieve the tenant's public signing keys.");
            var keys = new JsonWebKeySet(await keysResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            Assert.IsTrue(await IsValidOboAssertionAsync(token, settings, upstreamClientId, keys.GetSigningKeys()).ConfigureAwait(false),
                "The incoming OBO access token failed signature, issuer, audience, lifetime, tenant, user, client or delegated-scope validation.");
        }

        private static async Task<bool> IsValidOboAssertionAsync(
            string token, Settings settings, string upstreamClientId, IEnumerable<SecurityKey> signingKeys)
        {
            var validation = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidIssuer = $"https://login.microsoftonline.com/{settings.TenantId}/v2.0",
                ValidAudience = settings.ClientId,
                IssuerSigningKeys = signingKeys,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromMinutes(2),
                IncludeTokenOnFailedValidation = false,
                LogValidationExceptions = false
            }).ConfigureAwait(false);
            if (!validation.IsValid || validation.SecurityToken is not JsonWebToken jwt)
            {
                return false;
            }

            return jwt.TryGetPayloadValue<string>("tid", out var tenant) && string.Equals(tenant, settings.TenantId, StringComparison.OrdinalIgnoreCase) &&
                jwt.TryGetPayloadValue<string>("oid", out var principal) && string.Equals(principal, settings.PrincipalId, StringComparison.OrdinalIgnoreCase) &&
                jwt.TryGetPayloadValue<string>("azp", out var client) && string.Equals(client, upstreamClientId, StringComparison.OrdinalIgnoreCase) &&
                jwt.TryGetPayloadValue<string>("scp", out var scopes) && !string.IsNullOrWhiteSpace(scopes) &&
                scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("access_as_user", StringComparer.Ordinal);
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow("valid", true)]
        [DataRow("wrong-key", false)]
        [DataRow("wrong-issuer", false)]
        [DataRow("wrong-audience", false)]
        [DataRow("expired", false)]
        [DataRow("wrong-tenant", false)]
        [DataRow("wrong-user", false)]
        [DataRow("wrong-client", false)]
        [DataRow("wrong-scope", false)]
        public async Task OboAssertionValidationRejectsInvalidTokensAsync(string scenario, bool expectedValid)
        {
            // Arrange
            var settings = new Settings
            {
                TenantId = "11111111-1111-1111-1111-111111111111",
                ClientId = "22222222-2222-2222-2222-222222222222",
                PrincipalId = "33333333-3333-3333-3333-333333333333"
            };
            const string upstream = "44444444-4444-4444-4444-444444444444";
            using var signingRsa = RSA.Create(2048);
            using var otherRsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(signingRsa);
            var descriptor = new SecurityTokenDescriptor
            {
                Issuer = scenario == "wrong-issuer" ? "https://other.example.test/" : $"https://login.microsoftonline.com/{settings.TenantId}/v2.0",
                Audience = scenario == "wrong-audience" ? upstream : settings.ClientId,
                IssuedAt = DateTime.UtcNow.AddHours(-2),
                NotBefore = DateTime.UtcNow.AddHours(-2),
                Expires = scenario == "expired" ? DateTime.UtcNow.AddHours(-1) : DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256),
                Claims = new Dictionary<string, object>
                {
                    ["tid"] = scenario == "wrong-tenant" ? Guid.Empty.ToString() : settings.TenantId,
                    ["oid"] = scenario == "wrong-user" ? Guid.Empty.ToString() : settings.PrincipalId,
                    ["azp"] = scenario == "wrong-client" ? settings.ClientId : upstream,
                    ["scp"] = scenario == "wrong-scope" ? "other_scope" : "access_as_user"
                }
            };
            string token = new JsonWebTokenHandler().CreateToken(descriptor);
            SecurityKey validationKey = scenario == "wrong-key" ? new RsaSecurityKey(otherRsa) : signingKey;

            // Act
            bool valid = await IsValidOboAssertionAsync(token, settings, upstream, new[] { validationKey }).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(expectedValid, valid);
        }

        private static string DescribeFailure(MsalException exception, string stage)
        {
            string errorCode = Regex.IsMatch(exception.ErrorCode ?? string.Empty, @"\A[A-Za-z0-9._-]{1,100}\z")
                ? exception.ErrorCode : "unavailable";
            var serviceException = exception as MsalServiceException;
            var serviceCodes = new List<long>();
            if (!string.IsNullOrEmpty(serviceException?.ResponseBody))
            {
                try
                {
                    using var document = JsonDocument.Parse(serviceException.ResponseBody);
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty("error_codes", out var codes) && codes.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var code in codes.EnumerateArray().Take(10))
                        {
                            if (code.ValueKind == JsonValueKind.Number && code.TryGetInt64(out long value))
                            {
                                serviceCodes.Add(value);
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }

            string correlationId = Guid.TryParse(exception.CorrelationId, out var correlation)
                ? correlation.ToString() : "unavailable";
            return $"Live token acquisition failed at {stage} ({exception.GetType().Name}); " +
                $"error: {errorCode}; HTTP status: {serviceException?.StatusCode ?? 0}; " +
                $"ESTS error codes: {(serviceCodes.Count == 0 ? "none" : string.Join(",", serviceCodes))}; " +
                $"correlation ID: {correlationId}. Token values and credential fields are not logged.";
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow("{\"error_codes\":[70011,\"secret-token\"],\"access_token\":\"secret-token\"}", "70011")]
        [DataRow("not-json-secret-token", "none")]
        [DataRow("[]", "none")]
        public void ServiceFailureDiagnosticsExcludeSensitiveFields(string responseBody, string expectedCodes)
        {
            // Arrange
            var exception = new MsalServiceException("invalid_grant", "secret-token", 400)
            {
                ResponseBody = responseBody
            };

            // Act
            string description = DescribeFailure(exception, "ID-JAG refresh");

            // Assert
            Assert.Contains("ID-JAG refresh", description);
            Assert.Contains("invalid_grant", description);
            Assert.Contains("HTTP status: 400", description);
            Assert.Contains($"ESTS error codes: {expectedCodes}", description);
            Assert.DoesNotContain("secret-token", description);
        }

        private static JsonWebToken ReadJwt(string token)
        {
            try
            {
                return new JsonWebToken(token);
            }
            catch (ArgumentException)
            {
                Assert.Fail("The service response did not contain a readable JWT. Token contents are not logged.");
                throw;
            }
        }

        private static void AttachSerializedCache(IConfidentialClientApplication app, Func<byte[]> read, Action<byte[]> write)
        {
            app.UserTokenCache.SetBeforeAccess(args =>
            {
                byte[] data = read();
                if (data is not null)
                {
                    args.TokenCache.DeserializeMsalV3(data, shouldClearExistingCache: true);
                }
            });
            app.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    write(args.TokenCache.SerializeMsalV3());
                }
            });
        }

        private static void AssertCachedTokens(byte[] cache, string ordinaryToken, string grant)
        {
            Assert.IsNotNull(cache, "Cache notifications must persist the session.");
            using var document = JsonDocument.Parse(cache);
            var secrets = document.RootElement.GetProperty("AccessToken").EnumerateObject()
                .Select(entry => entry.Value.GetProperty("secret").GetString()).ToArray();
            Assert.IsTrue(secrets.Contains(ordinaryToken, StringComparer.Ordinal), "The ordinary token must remain cached.");
            Assert.IsTrue(secrets.Contains(grant, StringComparer.Ordinal), "The ID-JAG must be persisted alongside the ordinary token.");
            Assert.IsFalse(string.Equals(ordinaryToken, grant, StringComparison.Ordinal), "The ordinary token and ID-JAG must be distinct.");
        }

        private static void AssertCachedGrant(byte[] cache, string grant)
        {
            Assert.IsNotNull(cache, "Cache notifications must persist the grant.");
            using var document = JsonDocument.Parse(cache);
            Assert.IsTrue(document.RootElement.GetProperty("AccessToken").EnumerateObject().Any(entry =>
                string.Equals(entry.Value.GetProperty("secret").GetString(), grant, StringComparison.Ordinal)),
                "The issued grant must be present in the serialized cache.");
        }

        private static async Task<Settings> ReadScenarioSettingsAsync()
        {
            var user = await LabResponseHelper.GetUserConfigAsync(KeyVaultSecrets.UserPublicCloud).ConfigureAwait(false);
            return CreateAutomatedSettings(user);
        }

        private static Settings CreateAutomatedSettings(UserConfig user)
        {
            Assert.IsNotNull(user, "The existing lab-user configuration is required for automated ID-JAG tests.");
            Assert.IsTrue(string.Equals(user.TenantId, AutomatedTenantId, StringComparison.OrdinalIgnoreCase),
                "The automated user must belong to ID4SLAB1.");
            Assert.AreNotEqual(Guid.Empty, user.ObjectId, "The lab-user configuration must contain a valid object ID.");

            return new Settings
            {
                TenantId = AutomatedTenantId,
                ClientId = AutomatedClientId,
                PrincipalId = user.ObjectId.ToString(),
                Audience = AutomatedRasAudience,
                Resource = AutomatedResource,
                Scopes = new[] { AutomatedScope },
                Deployment = AutomatedDeployment,
                AutomatedUser = user
            };
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        public void AutomatedSettingsUseCheckedInLabConfiguration()
        {
            // Arrange
            var user = new UserConfig
            {
                TenantId = AutomatedTenantId,
                ObjectId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            };

            // Act
            var settings = CreateAutomatedSettings(user);

            // Assert
            Assert.AreEqual(AutomatedTenantId, settings.TenantId);
            Assert.AreEqual(AutomatedClientId, settings.ClientId);
            Assert.AreEqual(user.ObjectId.ToString(), settings.PrincipalId);
            Assert.AreEqual(AutomatedRasAudience, settings.Audience);
            Assert.AreEqual(AutomatedResource, settings.Resource);
            Assert.AreEqual(AutomatedScope, settings.Scopes.Single());
            Assert.AreEqual(AutomatedDeployment, settings.Deployment);
            Assert.AreSame(user, settings.AutomatedUser);
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("11111111-1111-1111-1111-111111111111")]
        public void AutomatedSettingsRejectUnexpectedUserTenant(string tenantId)
        {
            // Arrange
            var user = new UserConfig
            {
                TenantId = tenantId,
                ObjectId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            };

            // Act / Assert
            Assert.Throws<AssertFailedException>(() => CreateAutomatedSettings(user));
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        public void AutomatedSettingsRequireValidLabUser()
        {
            // Arrange
            var user = new UserConfig { TenantId = AutomatedTenantId, ObjectId = Guid.Empty };

            // Act / Assert
            Assert.Throws<AssertFailedException>(() => CreateAutomatedSettings(null));
            Assert.Throws<AssertFailedException>(() => CreateAutomatedSettings(user));
        }

        private static async Task<X509Certificate2> LoadScenarioCertificateAsync()
        {
            return await LabResponseHelper.KeyVaultSecretsProviderMsid
                .GetCertificateWithPrivateMaterialAsync(AutomatedCertificateName).ConfigureAwait(false);
        }

        private static Uri RouteRequest(Uri requestUri, string deployment)
        {
            if (requestUri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(requestUri.Host, "login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Live test HTTP requests must stay on the configured public-cloud login host.");
            }

            var uri = new UriBuilder(requestUri);
            var parameters = HttpUtility.ParseQueryString(uri.Query);
            parameters.Remove("Slice");
            parameters["dc"] = deployment;
            uri.Query = parameters.ToString();
            return uri.Uri;
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow("https://login.microsoftonline.com/tenant/v2.0/.well-known/openid-configuration")]
        [DataRow("https://login.microsoftonline.com/tenant/oauth2/v2.0/token?dc=old&other=keep")]
        [DataRow("https://login.microsoftonline.com/tenant/oauth2/v2.0/token?Slice=TestSlice&other=keep")]
        [DataRow("https://login.microsoftonline.com/tenant/oauth2/v2.0/token?DC=old&dc=duplicate&slice=old&Slice=duplicate&other=keep")]
        public void DeploymentRoutingPreservesEndpoint(string endpoint)
        {
            // Arrange
            var original = new Uri(endpoint);

            // Act
            Uri routed = RouteRequest(original, "test-deployment");
            var parameters = HttpUtility.ParseQueryString(routed.Query);

            // Assert
            Assert.AreEqual(original.GetLeftPart(UriPartial.Path), routed.GetLeftPart(UriPartial.Path));
            Assert.AreEqual("test-deployment", parameters["dc"]);
            Assert.HasCount(1, parameters.GetValues("dc"));
            Assert.IsNull(parameters["Slice"]);
            Assert.AreEqual(HttpUtility.ParseQueryString(original.Query)["other"], parameters["other"]);
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow("http://login.microsoftonline.com/tenant/oauth2/v2.0/token")]
        [DataRow("https://other.example.test/tenant/oauth2/v2.0/token")]
        public void DeploymentRoutingRejectsUnexpectedDestinations(string endpoint)
        {
            // Arrange
            var uri = new Uri(endpoint);

            // Act / Assert
            Assert.Throws<InvalidOperationException>(() => RouteRequest(uri, "test-deployment"));
        }

        private static string RedactHttpExchange(Uri uri, string requestBody, HttpResponseMessage response, string responseBody)
        {
            var safeRequestFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "client_id", "client_info", "grant_type", "requested_token_type", "audience", "resource", "scope",
                "redirect_uri", "client_assertion_type", "requested_token_use", "idjag_scope", "idjag_resource"
            };
            var form = HttpUtility.ParseQueryString(requestBody);
            var request = new Dictionary<string, object>(StringComparer.Ordinal);
            var secrets = new List<string>();
            foreach (string key in form.AllKeys.Where(key => key is not null))
            {
                string[] values = form.GetValues(key);
                bool safe = safeRequestFields.Contains(key);
                request[key] = values.Length == 1 ? (object)(safe ? values[0] : "<redacted>")
                    : values.Select(value => safe ? value : "<redacted>").ToArray();
                if (!safe)
                {
                    secrets.AddRange(values.Where(value => !string.IsNullOrEmpty(value)));
                }
            }

            var body = RedactResponseBody(responseBody, secrets);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in new[] { "Date", "request-id", "client-request-id", "x-ms-request-id", "x-ms-ests-server", "x-ms-clitelem" })
            {
                if (response.Headers.TryGetValues(name, out var values))
                {
                    headers[name] = string.Join(", ", values);
                }
            }

            return JsonSerializer.Serialize(new
            {
                request = new { method = "POST", url = uri.AbsoluteUri, content_type = "application/x-www-form-urlencoded", body = request },
                response = new { status = (int)response.StatusCode, headers, body }
            }, new JsonSerializerOptions { WriteIndented = true });
        }

        private static Dictionary<string, object> RedactResponseBody(string responseBody, IEnumerable<string> secrets)
        {
            var safeResponseFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "error", "timestamp", "trace_id", "correlation_id", "error_uri", "suberror",
                "token_type", "issued_token_type", "scope", "idjag_scope", "expires_in", "ext_expires_in"
            };
            var body = new Dictionary<string, object>(StringComparer.Ordinal);
            try
            {
                using var document = JsonDocument.Parse(responseBody);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (property.Name == "error_codes" && property.Value.ValueKind == JsonValueKind.Array)
                        {
                            body[property.Name] = property.Value.EnumerateArray()
                                .Where(value => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _))
                                .Select(value => value.GetInt64()).ToArray();
                        }
                        else if (safeResponseFields.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.String)
                        {
                            string text = property.Value.GetString();
                            foreach (string secret in secrets.OrderByDescending(value => value.Length))
                            {
                                text = text.Replace(secret, "<redacted>", StringComparison.Ordinal)
                                    .Replace(Uri.EscapeDataString(secret), "<redacted>", StringComparison.Ordinal);
                            }
                            text = Regex.Replace(text, @"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*", "<redacted-token>");
                            body[property.Name] = Regex.Replace(text, @"[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9.-]+", "<redacted-email>");
                        }
                        else if (safeResponseFields.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.Number)
                        {
                            body[property.Name] = property.Value.Clone();
                        }
                        else
                        {
                            body[property.Name] = "<redacted>";
                        }
                    }
                }
                else
                {
                    body["omitted"] = "Non-object response body";
                }
            }
            catch (JsonException)
            {
                body["omitted"] = "Non-JSON response body";
            }

            return body;
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        public void AuthorizationFailureDiagnosticsExcludeCallbackSecrets()
        {
            string response = JsonSerializer.Serialize(new
            {
                error = "access_denied",
                error_description = "Rejected private-state private-code user@example.test eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJwcml2YXRlIn0.c2ln Casey Example +1-202-555-0143 user object 00000000-0000-0000-0000-000000000123",
                error_codes = new[] { 70011 },
                trace_id = "11111111-1111-1111-1111-111111111111",
                correlation_id = "22222222-2222-2222-2222-222222222222"
            });

            var body = RedactResponseBody(response, new[] { "private-state", "private-code" });
            string diagnostic = JsonSerializer.Serialize(body);

            Assert.AreEqual("access_denied", body["error"]);
            Assert.DoesNotContain("private-", diagnostic);
            Assert.DoesNotContain("user@example.test", diagnostic);
            Assert.DoesNotContain("eyJ", diagnostic);
            Assert.AreEqual("<redacted>", body["error_description"]);
            Assert.DoesNotContain("Casey Example", diagnostic);
            Assert.DoesNotContain("+1-202-555-0143", diagnostic);
            Assert.DoesNotContain("00000000-0000-0000-0000-000000000123", diagnostic);
            CollectionAssert.AreEqual(new long[] { 70011 }, (long[])body["error_codes"]);
            Assert.AreEqual("11111111-1111-1111-1111-111111111111", body["trace_id"]);
            Assert.AreEqual("22222222-2222-2222-2222-222222222222", body["correlation_id"]);
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        public async Task HttpCaptureRedactsCredentialsAndEchoedSecretsAsync()
        {
            // Arrange
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["requested_token_type"] = "urn:ietf:params:oauth:token-type:id-jag",
                ["scope"] = "https://ras.example.test/.default openid profile offline_access",
                ["idjag_scope"] = "files.read",
                ["idjag_resource"] = "https://resource.example.test/api",
                ["client_assertion"] = "private-client-assertion",
                ["refresh_token"] = "private-refresh-token",
                ["code"] = "private-code",
                ["code_verifier"] = "private-verifier",
                ["assertion"] = "private-user-token",
                ["claims"] = "private-claims"
            });
            using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
            response.Headers.TryAddWithoutValidation("request-id", "11111111-1111-1111-1111-111111111111");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "private-cookie");
            string responseBody = JsonSerializer.Serialize(new
            {
                error = "invalid_request",
                error_description = "Rejected private-client-assertion private-refresh-token private-code private-verifier private-user-token private-claims user@example.test Casey Example +1-202-555-0143 user object 00000000-0000-0000-0000-000000000123",
                error_codes = new[] { 901002 },
                trace_id = "11111111-1111-1111-1111-111111111111",
                correlation_id = "22222222-2222-2222-2222-222222222222",
                access_token = "private-access-token",
                refresh_token = "private-response-refresh-token",
                claims = "private-response-claims"
            });

            // Act
            string capture = RedactHttpExchange(new Uri("https://login.microsoftonline.com/tenant/oauth2/v2.0/token?dc=test-deployment"),
                await form.ReadAsStringAsync().ConfigureAwait(false), response, responseBody);

            // Assert
            Assert.DoesNotContain("private-", capture);
            Assert.DoesNotContain("user@example.test", capture);
            Assert.DoesNotContain("Set-Cookie", capture);
            Assert.DoesNotContain("Casey Example", capture);
            Assert.DoesNotContain("+1-202-555-0143", capture);
            Assert.DoesNotContain("00000000-0000-0000-0000-000000000123", capture);
            using var document = JsonDocument.Parse(capture);
            Assert.AreEqual("refresh_token", document.RootElement.GetProperty("request").GetProperty("body").GetProperty("grant_type").GetString());
            Assert.AreEqual("https://ras.example.test/.default openid profile offline_access", document.RootElement.GetProperty("request").GetProperty("body").GetProperty("scope").GetString());
            Assert.AreEqual("files.read", document.RootElement.GetProperty("request").GetProperty("body").GetProperty("idjag_scope").GetString());
            Assert.AreEqual("https://resource.example.test/api", document.RootElement.GetProperty("request").GetProperty("body").GetProperty("idjag_resource").GetString());
            Assert.AreEqual("<redacted>", document.RootElement.GetProperty("request").GetProperty("body").GetProperty("refresh_token").GetString());
            Assert.AreEqual(901002, document.RootElement.GetProperty("response").GetProperty("body").GetProperty("error_codes")[0].GetInt32());
            Assert.AreEqual("<redacted>", document.RootElement.GetProperty("response").GetProperty("body").GetProperty("error_description").GetString());
            Assert.AreEqual("11111111-1111-1111-1111-111111111111", document.RootElement.GetProperty("response").GetProperty("body").GetProperty("trace_id").GetString());
            Assert.AreEqual("22222222-2222-2222-2222-222222222222", document.RootElement.GetProperty("response").GetProperty("body").GetProperty("correlation_id").GetString());
        }

        [TestMethod]
        [TestCategory("IdJagLiveConfiguration")]
        [DataRow("not-json-private-token")]
        [DataRow("[\"private-token\"]")]
        public void HttpCaptureOmitsUnexpectedResponseBodies(string responseBody)
        {
            // Arrange
            using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);

            // Act
            string capture = RedactHttpExchange(new Uri("https://login.microsoftonline.com/tenant/oauth2/v2.0/token"),
                "grant_type=refresh_token", response, responseBody);

            // Assert
            Assert.DoesNotContain("private-token", capture);
        }

        private sealed class Settings
        {
            public string TenantId { get; set; }
            public string ClientId { get; set; }
            public string PrincipalId { get; set; }
            public string Audience { get; set; }
            public string Resource { get; set; }
            public string[] Scopes { get; set; }
            public string Deployment { get; set; }
            public UserConfig AutomatedUser { get; set; }
        }

        private sealed class RoutedHttpClientFactory : IMsalHttpClientFactory, IDisposable
        {
            private readonly RoutingHandler _handler;
            private readonly HttpClient _client;

            public RoutedHttpClientFactory(string deployment)
            {
                _handler = new RoutingHandler(deployment);
                _client = new HttpClient(_handler);
            }

            public int TokenRequests => _handler.TokenRequests;
            public HttpClient GetHttpClient() => _client;
            public void Dispose() => _client.Dispose();
        }

        private sealed class RoutingHandler : DelegatingHandler
        {
            private readonly string _deployment;
            private int _tokenRequests;

            public RoutingHandler(string deployment) : base(new HttpClientHandler { AllowAutoRedirect = false })
            {
                _deployment = deployment;
            }

            public int TokenRequests => Volatile.Read(ref _tokenRequests);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                request.RequestUri = RouteRequest(request.RequestUri, _deployment);
                bool tokenRequest = request.RequestUri.AbsolutePath.EndsWith("/token", StringComparison.Ordinal);
                if (tokenRequest)
                {
                    Interlocked.Increment(ref _tokenRequests);
                }

                string directory = Environment.GetEnvironmentVariable("MSAL_IDJAG_HTTP_CAPTURE_DIR");
                string requestBody = null;
                bool isIdJagRequest = false;
                if (tokenRequest && !string.IsNullOrWhiteSpace(directory) && request.Content is not null)
                {
                    requestBody = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var form = HttpUtility.ParseQueryString(requestBody);
                    isIdJagRequest = string.Equals(form["requested_token_type"], "urn:ietf:params:oauth:token-type:id-jag", StringComparison.Ordinal);
                }

                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (requestBody is not null && (isIdJagRequest || !response.IsSuccessStatusCode))
                {
                    string responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    string capture = RedactHttpExchange(request.RequestUri, requestBody, response, responseBody);
                    Directory.CreateDirectory(directory);
                    await File.WriteAllTextAsync(Path.Combine(directory, $"id-jag-{Guid.NewGuid():N}.json"), capture, cancellationToken)
                        .ConfigureAwait(false);
                }
                return response;
            }
        }
    }
}