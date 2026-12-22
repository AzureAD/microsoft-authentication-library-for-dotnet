using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Http;
using Microsoft.Identity.Client.Instance;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Internal.Requests;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.RequestsTests
{
    [TestClass]
    public class IdJagTests : TestBase
    {
        private const string Audience = "https://authorization-server.example/";
        private const string Resource = "https://api.example/";
        private const string IdJagTokenType = "urn:ietf:params:oauth:token-type:id-jag";
        private static readonly string[] s_scopes = { "agent.read", "agent.write" };

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task CertificateAssociationPreservesAccessTokenCacheComponentsAsync(bool idJag, bool hasCallerComponents)
        {
            // Arrange
            using var harness = new MockHttpAndServiceBundle();
            using var certificate = CertHelper.CreateTestCert();
            using var rotatedCertificate = CertHelper.CreateTestCert();
            var commonParameters = new AcquireTokenCommonParameters { Scopes = s_scopes };
            if (idJag)
            {
                commonParameters.IdJagAudience = Audience;
                commonParameters.IdJagResource = Resource;
            }
            var context = new RequestContext(harness.ServiceBundle, Guid.NewGuid(), null);
            var authority = await Authority.CreateAuthorityForRequestAsync(context, commonParameters.AuthorityOverride).ConfigureAwait(false);
            var callerComponents = hasCallerComponents
                ? new SortedList<string, string>(StringComparer.Ordinal) { ["caller"] = "value" }
                : null;
            var parameters = new AuthenticationRequestParameters(
                harness.ServiceBundle, new TokenCache(harness.ServiceBundle, false), commonParameters,
                context, authority, cacheKeyComponents: callerComponents);

            // Act
            parameters.AssociateTokenWithCertificate(certificate);

            // Assert
            Assert.AreEqual(certificate.SerialNumber, parameters.CacheKeyComponents[Constants.CertSerialNumber]);
            Assert.AreEqual(certificate.SerialNumber, parameters.AccessTokenCacheKeyComponents[Constants.CertSerialNumber]);
            Assert.AreSame(certificate, parameters.CertificateForCacheAssociation);
            Assert.HasCount(hasCallerComponents ? 2 : 1, parameters.CacheKeyComponents);
            Assert.IsFalse(parameters.CacheKeyComponents.ContainsKey("msal.id_jag.audience"));
            if (idJag)
            {
                Assert.IsTrue(parameters.ScopeCaseSensitive);
                Assert.AreEqual(Audience, parameters.AccessTokenCacheKeyComponents["msal.id_jag.audience"]);
                Assert.AreEqual(Resource, parameters.AccessTokenCacheKeyComponents["msal.id_jag.resource"]);
            }
            if (hasCallerComponents)
            {
                Assert.AreEqual("value", parameters.AccessTokenCacheKeyComponents["caller"]);
            }

            // Act
            parameters.AssociateTokenWithCertificate(rotatedCertificate);

            // Assert
            Assert.AreEqual(rotatedCertificate.SerialNumber, parameters.CacheKeyComponents[Constants.CertSerialNumber]);
            Assert.AreEqual(rotatedCertificate.SerialNumber, parameters.AccessTokenCacheKeyComponents[Constants.CertSerialNumber]);
            Assert.AreSame(rotatedCertificate, parameters.CertificateForCacheAssociation);
            Assert.HasCount((hasCallerComponents ? 2 : 1) + (idJag ? 2 : 0), parameters.AccessTokenCacheKeyComponents);
        }

        [TestMethod]
        [DataRow(null, 300)]
        [DataRow(Resource, 900)]
        public async Task AuthorizationCodeCachesGrantAndBootstrapsSessionAsync(string resource, int lifetime)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("id-jag", "initial-rt", lifetime),
                new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = "authorization-code",
                    ["code_verifier"] = "pkce-verifier",
                    ["redirect_uri"] = "https://app.example/callback"
                }, resource: resource);
            var correlationId = Guid.NewGuid();
            var before = DateTimeOffset.UtcNow;

            // Act
            var result = await app.AcquireTokenByAuthorizationCode(s_scopes, "authorization-code")
                .WithPkceCodeVerifier("pkce-verifier")
                .WithCorrelationId(correlationId)
                .WithIdJag(Audience, resource)
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("id-jag", result.AccessToken);
            Assert.AreEqual("Bearer", result.TokenType);
            Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, result.AuthenticationResultMetadata.TelemetryTokenType);
            Assert.AreEqual(correlationId, result.CorrelationId);
            Assert.IsTrue(result.ExpiresOn >= before.AddSeconds(lifetime));
            Assert.IsTrue(result.ExpiresOn <= DateTimeOffset.UtcNow.AddSeconds(lifetime));
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(IdJagTokenType, result.AdditionalResponseParameters["issued_token_type"]);
            Assert.AreEqual("id-jag", app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single().Secret);
            Assert.AreEqual("initial-rt", app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single().Secret);
            Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllIdTokens());
            Assert.AreEqual(result.Account.HomeAccountId, (await app.GetAccountsAsync().ConfigureAwait(false)).Single().HomeAccountId);

            AddTokenResponse(httpManager, CreateResponse("second-id-jag", null, includeIdToken: false),
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = "initial-rt"
                });
            var refreshed = await app.AcquireTokenSilent(s_scopes, result.Account)
                .WithIdJag(Audience).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("second-id-jag", refreshed.AccessToken);
            Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, refreshed.AuthenticationResultMetadata.TelemetryTokenType);
            Assert.AreEqual("initial-rt", app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single().Secret);
            CollectionAssert.AreEquivalent(resource is null ? new[] { "second-id-jag" } : new[] { "id-jag", "second-id-jag" },
                app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Select(item => item.Secret).ToArray());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task IdJagScopeRemainsInResponseAndPersistedCacheMetadataAsync(bool idJag)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            byte[] serializedCache = null;
            AttachSerializedCache(app, () => serializedCache, data => serializedCache = data);
            string[] grantedScopes = idJag ? new[] { "agent.read" } : s_scopes;
            var response = CreateResponse("metadata-token", Guid.NewGuid().ToString("N"), scopes: grantedScopes);
            AddTokenResponse(httpManager, response,
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: idJag);
            var body = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            body["idjag_scope"] = JsonSerializer.SerializeToElement("agent.read");
            response.Content.Dispose();
            response.Content = new StringContent(JsonSerializer.Serialize(body));
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
            request.WithAdditionalCacheParameters(new[] { "idjag_scope" });
            if (idJag)
            {
                request.WithIdJag(Audience);
            }

            var result = await request.ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("agent.read", result.AdditionalResponseParameters["idjag_scope"]);
            CollectionAssert.AreEquivalent(grantedScopes, result.Scopes.ToArray());
            var restarted = BuildApp(httpManager);
            AttachSerializedCache(restarted, () => serializedCache, data => serializedCache = data);
            var cachedRequest = restarted.AcquireTokenSilent(grantedScopes, result.Account);
            cachedRequest.WithAdditionalCacheParameters(new[] { "idjag_scope" });
            if (idJag)
            {
                cachedRequest.WithIdJag(Audience);
            }

            var cached = await cachedRequest.ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("metadata-token", cached.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("agent.read", cached.AdditionalResponseParameters["idjag_scope"]);
            CollectionAssert.AreEquivalent(grantedScopes, cached.Scopes.ToArray());
        }

        [TestMethod]
        [DataRow("agent.read")]
        [DataRow("")]
        public async Task GrantedDownstreamScopesControlCacheMatchingAsync(string grantedScope)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            string[] grantedScopes = string.IsNullOrEmpty(grantedScope) ? Array.Empty<string>() : new[] { grantedScope };
            AddTokenResponse(httpManager, CreateResponse("limited-grant", "initial-rt", scopes: grantedScopes),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" });

            var grant = await app.AcquireTokenByAuthorizationCode(s_scopes, "code")
                .WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);

            CollectionAssert.AreEquivalent(grantedScopes, grant.Scopes.ToArray());
            if (grantedScopes.Length > 0)
            {
                var cached = await app.AcquireTokenSilent(grantedScopes, grant.Account)
                    .WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("limited-grant", cached.AccessToken);
            }

            AddTokenResponse(httpManager, CreateResponse("full-grant", null, includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" });
            var expanded = await app.AcquireTokenSilent(s_scopes, grant.Account)
                .WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual(TokenSource.IdentityProvider, expanded.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("full-grant", expanded.AccessToken);
            CollectionAssert.AreEquivalent(s_scopes, expanded.Scopes.ToArray());
        }

        [TestMethod]
        [DataRow(false, false, "openid")]
        [DataRow(false, false, "profile")]
        [DataRow(false, false, "offline_access")]
        [DataRow(false, false, "Agent.Read")]
        [DataRow(false, true, "openid")]
        [DataRow(false, true, "profile")]
        [DataRow(false, true, "offline_access")]
        [DataRow(false, true, "Agent.Read")]
        [DataRow(true, false, "openid")]
        [DataRow(true, false, "profile")]
        [DataRow(true, false, "offline_access")]
        [DataRow(true, false, "Agent.Read")]
        [DataRow(true, true, "openid")]
        [DataRow(true, true, "profile")]
        [DataRow(true, true, "offline_access")]
        [DataRow(true, true, "Agent.Read")]
        public async Task CachedGrantsRequireAllDownstreamScopesAsync(bool useObo, bool idJag, string additionalScope)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var assertion = new UserAssertion("validated-incoming-access-token");
            string[] grantedScopes = { "agent.read" };
            string[] requestedScopes = { "agent.read", additionalScope };
            AddTokenResponse(httpManager, CreateResponse("cached-token", Guid.NewGuid().ToString("N"), scopes: grantedScopes),
                new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "authorization_code"
                }, idJag: idJag, scopes: grantedScopes);
            AuthenticationResult session;
            if (useObo)
            {
                var request = app.AcquireTokenOnBehalfOf(grantedScopes, assertion);
                if (idJag)
                {
                    request.WithIdJag(Audience);
                }
                session = await request.ExecuteAsync().ConfigureAwait(false);
            }
            else
            {
                var request = app.AcquireTokenByAuthorizationCode(grantedScopes, "code");
                if (idJag)
                {
                    request.WithIdJag(Audience);
                }
                session = await request.ExecuteAsync().ConfigureAwait(false);
            }
            if (idJag)
            {
                AddTokenResponse(httpManager, CreateResponse("expanded-grant", null, includeIdToken: false, scopes: requestedScopes),
                    new Dictionary<string, string>
                    {
                        ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
                    }, scopes: requestedScopes);
            }

            AuthenticationResult result;
            if (useObo)
            {
                var request = app.AcquireTokenOnBehalfOf(requestedScopes, assertion);
                if (idJag)
                {
                    request.WithIdJag(Audience);
                }
                result = await request.ExecuteAsync().ConfigureAwait(false);
            }
            else
            {
                var request = app.AcquireTokenSilent(requestedScopes, session.Account);
                if (idJag)
                {
                    request.WithIdJag(Audience);
                }
                result = await request.ExecuteAsync().ConfigureAwait(false);
            }

            Assert.AreEqual(idJag ? "expanded-grant" : "cached-token", result.AccessToken);
            Assert.AreEqual(idJag ? TokenSource.IdentityProvider : TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
            CollectionAssert.AreEquivalent(idJag ? requestedScopes : grantedScopes, result.Scopes.ToArray());
            Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task SilentCachesGrantAndPreservesOrdinaryTokenAsync(bool forceRefresh)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "initial-rt", 3600),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var session = await app.AcquireTokenByAuthorizationCode(s_scopes, "code").ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single().Secret);

            AddTokenResponse(httpManager, CreateResponse("id-jag", "rotated-rt", includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" },
                resource: Resource);

            // Act
            var grant = await app.AcquireTokenSilent(s_scopes, session.Account)
                .WithIdJag(Audience, Resource).WithForceRefresh(forceRefresh).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("id-jag", grant.AccessToken);
            CollectionAssert.AreEquivalent(new[] { "ordinary-at", "id-jag" },
                app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Select(item => item.Secret).ToArray());
            Assert.AreEqual("rotated-rt", app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single().Secret);
            var ordinary = await app.AcquireTokenSilent(s_scopes, session.Account).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);

            AddTokenResponse(httpManager, CreateResponse("next-id-jag", null, includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "rotated-rt" },
                audience: Audience + "other");
            var next = await app.AcquireTokenSilent(s_scopes, session.Account)
                .WithIdJag(Audience + "other").ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("next-id-jag", next.AccessToken);
            Assert.AreEqual("rotated-rt", app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single().Secret);
            CollectionAssert.AreEquivalent(new[] { "ordinary-at", "id-jag", "next-id-jag" },
                app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Select(item => item.Secret).ToArray());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OboCachesGrantWithoutReplacingOrdinaryTokenAsync(bool forceRefresh)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var assertion = new UserAssertion("validated-incoming-access-token");
            AddTokenResponse(httpManager, CreateResponse("ordinary-obo-at", "ignored-rt", 3600),
                new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer" }, idJag: false);
            await app.AcquireTokenOnBehalfOf(s_scopes, assertion).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-obo-at", app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single().Secret);

            AddTokenResponse(httpManager, CreateResponse("obo-id-jag", "ignored-rt"),
                new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["requested_token_use"] = "on_behalf_of",
                    ["assertion"] = assertion.Assertion
                }, resource: Resource);

            // Act
            var result = await app.AcquireTokenOnBehalfOf(s_scopes, assertion)
                .WithForceRefresh(forceRefresh).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("obo-id-jag", result.AccessToken);
            CollectionAssert.AreEquivalent(new[] { "ordinary-obo-at", "obo-id-jag" },
                app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Select(item => item.Secret).ToArray());
            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());
            var ordinary = await app.AcquireTokenOnBehalfOf(s_scopes, assertion).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-obo-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow(" ")]
        public void InvalidAudienceIsRejectedOnAllBuilders(string audience)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);

            // Act / Assert
            Assert.Throws<ArgumentException>(() => app.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(audience));
            Assert.Throws<ArgumentException>(() => app.AcquireTokenOnBehalfOf(s_scopes, new UserAssertion("assertion")).WithIdJag(audience));
            Assert.Throws<ArgumentException>(() => app.AcquireTokenSilent(s_scopes, (IAccount)null).WithIdJag(audience));
            Assert.Throws<ArgumentException>(() => ((IByUsernameAndPassword)app)
                .AcquireTokenByUsernamePassword(s_scopes, "user@example.test", Guid.NewGuid().ToString("N")).WithIdJag(audience));
            Assert.Throws<ArgumentException>(() => ((IByUserFederatedIdentityCredential)app)
                .AcquireTokenByUserFederatedIdentityCredential(s_scopes, "user@example.test", "test-assertion").WithIdJag(audience));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task IdJagDoesNotAddAuthenticationSchemeRestrictionsAsync(bool idJagFirst)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var pop = new PoPAuthenticationConfiguration(new Uri(Resource));
            var handler = AddTokenResponse(httpManager, MockHelpers.CreateFailureTokenResponseMessage("invalid_request"),
                new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer" });
            var request = app.AcquireTokenOnBehalfOf(s_scopes, new UserAssertion("assertion"));
            if (idJagFirst)
            {
                request.WithIdJag(Audience).WithSignedHttpRequestProofOfPossession(pop);
            }
            else
            {
                request.WithSignedHttpRequestProofOfPossession(pop).WithIdJag(Audience);
            }

            // Act
            var error = await Assert.ThrowsAsync<MsalServiceException>(() => request.ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("invalid_request", error.ErrorCode);
            Assert.IsNotNull(handler.ActualRequestMessage);
        }

        [TestMethod]
        public async Task PublicClientsAreRejectedAndInputValidationIsPreservedAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);

            // Act / Assert
            var missingSession = await Assert.ThrowsAsync<MsalClientException>(() => ((ILongRunningWebApi)app)
                .AcquireTokenInLongRunningProcess(s_scopes, "session-key").WithIdJag(Audience).ExecuteAsync()).ConfigureAwait(false);
            Assert.AreEqual(MsalError.OboCacheKeyNotInCacheError, missingSession.ErrorCode);
            var publicApp = PublicClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithExperimentalFeatures().WithHttpManager(httpManager).Build();
            await Assert.ThrowsAsync<InvalidOperationException>(() => publicApp.AcquireTokenSilent(s_scopes, (IAccount)null)
                .WithIdJag(Audience).ExecuteAsync()).ConfigureAwait(false);
            Assert.Throws<ArgumentException>(() => app.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience, " "));
            var nonExperimental = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret).Build();
            var error = Assert.Throws<MsalClientException>(() => nonExperimental
                .AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience));
            Assert.AreEqual(MsalError.ExperimentalFeature, error.ErrorCode);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ConfidentialTestGrantsRequireOptInAndValidResource(bool userFic)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var nonExperimental = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret).Build();
            string credential = Guid.NewGuid().ToString("N");
            Action<IConfidentialClientApplication, string> configure = (client, resource) =>
            {
                if (userFic)
                {
                    ((IByUserFederatedIdentityCredential)client)
                        .AcquireTokenByUserFederatedIdentityCredential(s_scopes, "user@example.test", credential).WithIdJag(Audience, resource);
                }
                else
                {
                    ((IByUsernameAndPassword)client)
                        .AcquireTokenByUsernamePassword(s_scopes, "user@example.test", credential).WithIdJag(Audience, resource);
                }
            };

            Assert.Throws<ArgumentException>(() => configure(app, " "));
            var error = Assert.Throws<MsalClientException>(() => configure(nonExperimental, Resource));
            Assert.AreEqual(MsalError.ExperimentalFeature, error.ErrorCode);
        }

        [TestMethod]
        [DataRow("ordinary-session")]
        [DataRow(Constants.IdJagAudienceCacheKey)]
        public async Task LongRunningOboUsesIdJagSessionCacheAsync(string sessionKey)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("long-running-ordinary", Guid.NewGuid().ToString("N")),
                new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer" }, idJag: false);
            await ((ILongRunningWebApi)app).InitiateLongRunningProcessInWebApi(s_scopes, "user-assertion", ref sessionKey)
                .ExecuteAsync().ConfigureAwait(false);
            AddTokenResponse(httpManager, CreateResponse("long-running-grant", Guid.NewGuid().ToString("N")),
                new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = "user-assertion",
                    ["requested_token_use"] = "on_behalf_of"
                }, resource: Resource);

            var result = await ((ILongRunningWebApi)app)
                .InitiateLongRunningProcessInWebApi(s_scopes, "user-assertion", ref sessionKey)
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            var cached = await ((ILongRunningWebApi)app).AcquireTokenInLongRunningProcess(s_scopes, sessionKey)
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("long-running-grant", result.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(result.AccessToken, cached.AccessToken);
            Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, cached.AuthenticationResultMetadata.TelemetryTokenType);
            var ordinary = await ((ILongRunningWebApi)app).AcquireTokenInLongRunningProcess(s_scopes, sessionKey)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("long-running-ordinary", ordinary.AccessToken);
            Assert.HasCount(2, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens(sessionKey));
            await app.StopLongRunningProcessInWebApiAsync(sessionKey).ConfigureAwait(false);
            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens(sessionKey));
            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens(sessionKey));
        }

        [TestMethod]
        [DataRow("password")]
        [DataRow("user_fic")]
        [DataRow("user_fic_oid")]
        public async Task ConfidentialTestGrantsIssueAndCacheIdJagAsync(string grant)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            string credential = Guid.NewGuid().ToString("N");
            Guid userObjectId = Guid.NewGuid();
            var expected = new Dictionary<string, string>
            {
                ["grant_type"] = grant == "password" ? "password" : "user_fic"
            };
            expected[grant == "password" ? "password" : "user_federated_identity_credential"] = credential;
            expected[grant == "user_fic_oid" ? "user_id" : "username"] = grant == "user_fic_oid" ? userObjectId.ToString() : "user@example.test";
            AddTokenResponse(httpManager, CreateResponse("test-grant", Guid.NewGuid().ToString("N")), expected, resource: Resource);

            AuthenticationResult result;
            if (grant == "password")
            {
                result = await ((IByUsernameAndPassword)app).AcquireTokenByUsernamePassword(s_scopes, "user@example.test", credential)
                    .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            }
            else
            {
                var request = grant == "user_fic_oid"
                    ? ((IByUserFederatedIdentityCredential)app).AcquireTokenByUserFederatedIdentityCredential(s_scopes, userObjectId, credential)
                    : ((IByUserFederatedIdentityCredential)app).AcquireTokenByUserFederatedIdentityCredential(s_scopes, "user@example.test", credential);
                result = await request.WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            }

            Assert.AreEqual("test-grant", result.AccessToken);
            Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, result.AuthenticationResultMetadata.TelemetryTokenType);
            var cached = await app.AcquireTokenSilent(s_scopes, result.Account).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(result.AccessToken, cached.AccessToken);
        }

        [TestMethod]
        [DataRow("audience", false)]
        [DataRow("audience", true)]
        [DataRow("resource", false)]
        [DataRow("resource", true)]
        [DataRow("requested_token_type", false)]
        [DataRow("requested_token_type", true)]
        [DataRow("grant_type", false)]
        [DataRow("grant_type", true)]
        [DataRow("scope", false)]
        [DataRow("scope", true)]
        [DataRow("idjag_scope", false)]
        [DataRow("idjag_scope", true)]
        [DataRow("idjag_resource", false)]
        [DataRow("idjag_resource", true)]
        public async Task CallbackCanChangeGrantParametersAsync(string parameter, bool idJag)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var expectedPostData = new Dictionary<string, string> { ["grant_type"] = "authorization_code" };
            var handler = AddTokenResponse(httpManager, CreateResponse("callback-token", null), expectedPostData, idJag: idJag);
            expectedPostData[parameter] = "overridden-value";
            handler.UnExpectedPostData.Remove(parameter);
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
            if (idJag)
            {
                request.WithIdJag(Audience);
            }
            request.OnBeforeTokenRequest(data =>
            {
                data.BodyParameters[parameter] = "overridden-value";
                return Task.CompletedTask;
            });

            // Act
            var result = await request.ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("callback-token", result.AccessToken);
            Assert.AreEqual("overridden-value", handler.ActualRequestPostData[parameter]);
        }

        [TestMethod]
        [DataRow("grant_type", false)]
        [DataRow("grant_type", true)]
        [DataRow("scope", false)]
        [DataRow("scope", true)]
        public async Task DuplicateExtraBodyParametersUseSharedValidationAsync(string parameter, bool idJag)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
            if (idJag)
            {
                request.WithIdJag(Audience);
            }
            request.WithExtraBodyParameters(new Dictionary<string, string> { [parameter] = "duplicate-value" });

            await Assert.ThrowsAsync<ArgumentException>(() => request.ExecuteAsync()).ConfigureAwait(false);

            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task UnrelatedBodyParametersRemainAllowedAsync(bool useExtraBodyParameters)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("callback-token", null),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["diagnostic"] = "allowed" });
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience);
            if (useExtraBodyParameters)
            {
                request.WithExtraBodyParameters(new Dictionary<string, string> { ["DIAGNOSTIC"] = "allowed" });
            }
            else
            {
                request.OnBeforeTokenRequest(data =>
                {
                    data.BodyParameters["DIAGNOSTIC"] = "allowed";
                    return Task.CompletedTask;
                });
            }

            var result = await request.ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("callback-token", result.AccessToken);
        }

        [TestMethod]
        [DataRow("audience=conflict")]
        [DataRow("resource=conflict")]
        [DataRow("requested_token_type=conflict")]
        [DataRow("grant_type=conflict")]
        [DataRow("scope=conflict")]
        [DataRow("idjag_scope=conflict")]
        [DataRow("idjag_resource=conflict")]
        [DataRow("%73cope=conflict")]
        [DataRow("IDJAG%5FSCOPE=conflict")]
        [DataRow("diagnostic=allowed&scope=first&scope=second")]
        public async Task CallbackUriCanAddGrantParametersAsync(string query)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var handler = AddTokenResponse(httpManager, CreateResponse("callback-token", null),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" });
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience);
            request.OnBeforeTokenRequest(data =>
            {
                var builder = new UriBuilder(data.RequestUri);
                builder.Query = string.IsNullOrEmpty(builder.Query) ? query : builder.Query.TrimStart('?') + "&" + query;
                data.RequestUri = builder.Uri;
                return Task.CompletedTask;
            });

            var result = await request.ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("callback-token", result.AccessToken);
            Assert.AreEqual(new UriBuilder(handler.ExpectedUrl) { Query = query }.Uri.Query,
                handler.ActualRequestMessage.RequestUri.Query);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CallbackUriAllowsUnrelatedQueryParametersAsync(bool idJag)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var handler = AddTokenResponse(httpManager, CreateResponse("callback-token", null),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: idJag);
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
            if (idJag)
            {
                request.WithIdJag(Audience);
            }
            request.OnBeforeTokenRequest(data =>
            {
                var builder = new UriBuilder(data.RequestUri);
                builder.Query = string.IsNullOrEmpty(builder.Query)
                    ? "diagnostic=retained"
                    : builder.Query.TrimStart('?') + "&diagnostic=retained";
                data.RequestUri = builder.Uri;
                return Task.CompletedTask;
            });

            var result = await request.ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("callback-token", result.AccessToken);
            Assert.Contains("diagnostic=retained", handler.ActualRequestMessage.RequestUri.Query);
        }

        [TestMethod]
        [DataRow(false, false, false)]
        [DataRow(false, false, true)]
        [DataRow(false, true, false)]
        [DataRow(false, true, true)]
        [DataRow(true, false, false)]
        [DataRow(true, false, true)]
        [DataRow(true, true, false)]
        [DataRow(true, true, true)]
        public async Task ExtraQueryParametersUseNormalCacheBehaviorAsync(bool useObo, bool appLevel, bool forceRefresh)
        {
            using var httpManager = new MockHttpManager();
            var bootstrapApp = BuildApp(httpManager);
            var assertion = new UserAssertion("validated-incoming-access-token");
            byte[] serializedCache = null;
            AttachSerializedCache(bootstrapApp, () => serializedCache, data => serializedCache = data);
            AddTokenResponse(httpManager, CreateResponse("cached-grant", Guid.NewGuid().ToString("N")),
                new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "authorization_code"
                });
            var session = useObo
                ? await bootstrapApp.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false)
                : await bootstrapApp.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);
            Assert.IsNotNull(serializedCache);
            var extraParameters = new Dictionary<string, (string, bool)> { ["IdJaG_sCoPe"] = ("custom-scope", false) };
            var app = BuildApp(httpManager, appLevel ? extraParameters : null);
            int cacheReads = 0;
            app.UserTokenCache.SetBeforeAccess(args =>
            {
                cacheReads++;
                args.TokenCache.DeserializeMsalV3(serializedCache, shouldClearExistingCache: true);
            });
            var requestParameters = new Dictionary<string, (string, bool)>();
            if (!appLevel)
            {
                requestParameters["IdJaG_sCoPe"] = ("custom-scope", false);
            }
            MockHttpMessageHandler handler = null;
            if (forceRefresh)
            {
                handler = AddTokenResponse(httpManager, CreateResponse("refreshed-grant", null, includeIdToken: false),
                    new Dictionary<string, string>
                    {
                        ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
                    });
            }

            var result = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience)
                    .WithExtraQueryParameters(requestParameters).WithForceRefresh(forceRefresh).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience)
                    .WithExtraQueryParameters(requestParameters).WithForceRefresh(forceRefresh).ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual(forceRefresh ? "refreshed-grant" : "cached-grant", result.AccessToken);
            Assert.AreEqual(forceRefresh ? TokenSource.IdentityProvider : TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
            Assert.AreNotEqual(0, cacheReads);
            Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
            if (forceRefresh)
            {
                Assert.Contains("IdJaG_sCoPe=custom-scope", handler.ActualRequestMessage.RequestUri.Query);
            }
        }

        [TestMethod]
        public async Task MissingRefreshTokenDoesNotFallBackToOrdinaryAccessTokenAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", null, 3600),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var session = await app.AcquireTokenByAuthorizationCode(s_scopes, "code").ExecuteAsync().ConfigureAwait(false);

            // Act / Assert
            var error = await Assert.ThrowsAsync<MsalUiRequiredException>(() => app.AcquireTokenSilent(s_scopes, session.Account)
                .WithIdJag(Audience).ExecuteAsync()).ConfigureAwait(false);
            Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, error.AuthenticationResultMetadata.TelemetryTokenType);
            Assert.AreEqual("ordinary-at", app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single().Secret);
        }

        [TestMethod]
        public async Task ServiceErrorsAndCancellationPreserveCacheAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, MockHelpers.CreateFailureTokenResponseMessage("invalid_grant"),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" });

            // Act / Assert
            var error = await Assert.ThrowsAsync<MsalServiceException>(() => app.AcquireTokenByAuthorizationCode(s_scopes, "code")
                .WithIdJag(Audience).ExecuteAsync()).ConfigureAwait(false);
            Assert.AreEqual("invalid_grant", error.ErrorCode);
            Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, error.AuthenticationResultMetadata.TelemetryTokenType);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => app.AcquireTokenByAuthorizationCode(s_scopes, "code")
                .WithIdJag(Audience).ExecuteAsync(cancellation.Token)).ConfigureAwait(false);
            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
            Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        [DataRow(false)]
        [DataRow(true)]
        public async Task NonClearingCacheRoundTripPreservesMixedCaseKeysAsync(bool idJag)
        {
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                using var httpManager = new MockHttpManager();
                var app = BuildApp(httpManager);
                var components = new SortedList<string, Func<CancellationToken, Task<string>>>
                {
                    ["Z-partition"] = cancellationToken => Task.FromResult("partition"),
                    ["a-partition"] = cancellationToken => Task.FromResult("partition")
                };
                byte[] serializedCache = null;
                app.UserTokenCache.SetAfterAccess(args =>
                {
                    if (args.HasStateChanged)
                    {
                        serializedCache = args.TokenCache.SerializeMsalV3();
                    }
                });
                AddTokenResponse(httpManager, CreateResponse("cached-token", Guid.NewGuid().ToString("N")),
                    new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: idJag);
                var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
                request.WithAdditionalCacheKeyComponents(components);
                if (idJag)
                {
                    request.WithIdJag(Audience);
                }
                var session = await request.ExecuteAsync().ConfigureAwait(false);
                var originalKeys = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens()
                    .Select(item => item.CacheKey).ToArray();
                Assert.HasCount(1, originalKeys);
                Assert.IsNotNull(serializedCache);
                using var document = JsonDocument.Parse(serializedCache);
                CollectionAssert.AreEqual(originalKeys, document.RootElement.GetProperty("AccessToken")
                    .EnumerateObject().Select(entry => entry.Name).ToArray());
                app.UserTokenCache.SetBeforeAccess(args =>
                    args.TokenCache.DeserializeMsalV3(serializedCache, shouldClearExistingCache: false));

                var cachedRequest = app.AcquireTokenSilent(s_scopes, session.Account);
                cachedRequest.WithAdditionalCacheKeyComponents(components);
                if (idJag)
                {
                    cachedRequest.WithIdJag(Audience);
                }
                var cached = await cachedRequest.ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual("cached-token", cached.AccessToken);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                CollectionAssert.AreEqual(originalKeys, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens()
                    .Select(item => item.CacheKey).ToArray());
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task PreviewCaseSuffixRestoresWithoutDuplicateTokensAsync(bool clearExisting)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "ordinary-rt"),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var ordinary = await app.AcquireTokenByAuthorizationCode(s_scopes, "ordinary-code").ExecuteAsync().ConfigureAwait(false);
            AddTokenResponse(httpManager, CreateResponse("id-jag", "grant-rt"),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, resource: Resource);
            var grant = await app.AcquireTokenByAuthorizationCode(s_scopes, "grant-code")
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            var cachedGrant = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single(item => item.Secret == "id-jag");
            string currentKey = cachedGrant.CacheKey;
            string descriptor = cachedGrant.CredentialType.ToLowerInvariant();
            string previewKey = currentKey.Replace("-" + descriptor + "-", "-" + descriptor + "-cs-");
            Assert.AreNotEqual(currentKey, previewKey);
            var serializer = (ITokenCacheSerializer)app.UserTokenCache;
            var document = JsonNode.Parse(serializer.SerializeMsalV3()).AsObject();
            var accessTokens = document["AccessToken"].AsObject();
            var entry = accessTokens[currentKey];
            accessTokens.Remove(currentKey);
            accessTokens[previewKey] = entry;

            // Act
            serializer.DeserializeMsalV3(Encoding.UTF8.GetBytes(document.ToJsonString()), shouldClearExistingCache: clearExisting);

            // Assert
            Assert.HasCount(2, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
            CollectionAssert.AreEquivalent(new[] { "ordinary-at", "id-jag" },
                app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Select(item => item.Secret).ToArray());
            Assert.DoesNotContain(previewKey, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Select(item => item.CacheKey));
            var cached = await app.AcquireTokenSilent(s_scopes, grant.Account)
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(grant.AccessToken, cached.AccessToken);
            var ordinaryCached = await app.AcquireTokenSilent(s_scopes, ordinary.Account).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, ordinaryCached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(ordinary.AccessToken, ordinaryCached.AccessToken);
        }

        [TestMethod]
        public async Task ExpiredGrantUsesRefreshTokenWithoutEvictingOrdinaryTokenAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            byte[] serializedCache = null;
            AttachSerializedCache(app, () => serializedCache, data => serializedCache = data);
            AddTokenResponse(httpManager, CreateResponse("initial-grant", "initial-rt"),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, resource: Resource);
            var grant = await app.AcquireTokenByAuthorizationCode(s_scopes, "code")
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "ordinary-rt"),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" }, idJag: false);
            var ordinary = await app.AcquireTokenSilent(s_scopes, grant.Account).ExecuteAsync().ConfigureAwait(false);
            var cachedGrant = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single(item => item.Secret == "initial-grant");
            TokenCacheHelper.ExpireAccessToken(app.UserTokenCacheInternal, cachedGrant);
            var expired = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single(item => item.Secret == "initial-grant");
            Assert.AreEqual(cachedGrant.CacheKey, expired.CacheKey);
            Assert.IsTrue(expired.ExpiresOn <= DateTimeOffset.UtcNow);
            serializedCache = ((ITokenCacheSerializer)app.UserTokenCache).SerializeMsalV3();
            AddTokenResponse(httpManager, CreateResponse("refreshed-grant", "rotated-rt"),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "ordinary-rt" }, resource: Resource);

            // Act
            var refreshed = await app.AcquireTokenSilent(s_scopes, grant.Account)
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("refreshed-grant", refreshed.AccessToken);
            CollectionAssert.AreEquivalent(new[] { "ordinary-at", "refreshed-grant" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "rotated-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
            var ordinaryCached = await app.AcquireTokenSilent(ordinary.Scopes, ordinary.Account).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, ordinaryCached.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(ordinary.AccessToken, ordinaryCached.AccessToken);
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        public async Task SerializedSessionRestoresIsolatedGrantsAcrossApplicationRestartsAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            byte[] serializedCache = null;
            int cacheWrites = 0;
            IConfidentialClientApplication app = BuildApp(httpManager);
            AttachSerializedCache(app, () => serializedCache, data =>
            {
                serializedCache = data;
                cacheWrites++;
            });
            AddTokenResponse(httpManager, CreateResponse("bootstrap-grant", "initial-rt", 900),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, resource: Resource);

            // Act
            var bootstrap = await app.AcquireTokenByAuthorizationCode(s_scopes, "code")
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("bootstrap-grant", bootstrap.AccessToken);
            Assert.AreEqual(1, cacheWrites);
            CollectionAssert.AreEquivalent(new[] { "bootstrap-grant" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "initial-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
            Assert.HasCount(1, ReadCacheSecrets(serializedCache, "IdToken"));

            IConfidentialClientApplication restarted = BuildApp(httpManager);
            AttachSerializedCache(restarted, () => serializedCache, data =>
            {
                serializedCache = data;
                cacheWrites++;
            });
            var account = await restarted.GetAccountAsync(bootstrap.Account.HomeAccountId.Identifier).ConfigureAwait(false);
            Assert.IsNotNull(account);
            Assert.AreEqual(bootstrap.Account.HomeAccountId.Identifier, account.HomeAccountId.Identifier);
            var cachedGrant = await restarted.AcquireTokenSilent(s_scopes, account)
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("bootstrap-grant", cachedGrant.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cachedGrant.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(1, cacheWrites);
            AddTokenResponse(httpManager, CreateResponse("refreshed-grant", "rotated-rt", includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" },
                resource: Resource);
            var refreshed = await restarted.AcquireTokenSilent(s_scopes, account)
                .WithIdJag(Audience, Resource).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("refreshed-grant", refreshed.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(2, cacheWrites);
            CollectionAssert.AreEquivalent(new[] { "refreshed-grant" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "rotated-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
            Assert.HasCount(1, ReadCacheSecrets(serializedCache, "IdToken"));

            IConfidentialClientApplication ordinaryApp = BuildApp(httpManager);
            AttachSerializedCache(ordinaryApp, () => serializedCache, data => serializedCache = data);
            var restoredAccount = await ordinaryApp.GetAccountAsync(bootstrap.Account.HomeAccountId.Identifier).ConfigureAwait(false);
            Assert.IsNotNull(restoredAccount);
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", null, 3600, includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "rotated-rt" },
                idJag: false);
            var ordinary = await ordinaryApp.AcquireTokenSilent(s_scopes, restoredAccount)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, ordinary.AuthenticationResultMetadata.TokenSource);
            CollectionAssert.AreEquivalent(new[] { "ordinary-at", "refreshed-grant" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "rotated-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
            var cached = await ordinaryApp.AcquireTokenSilent(s_scopes, restoredAccount)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", cached.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            var stillCachedGrant = await ordinaryApp.AcquireTokenSilent(s_scopes, restoredAccount)
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("refreshed-grant", stillCachedGrant.AccessToken);
            Assert.AreEqual(TokenSource.Cache, stillCachedGrant.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RepeatedGrantsPreserveSerializedOrdinaryTokensAsync(bool useObo)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            byte[] serializedCache = null;
            IConfidentialClientApplication app = BuildApp(httpManager);
            AttachSerializedCache(app, () => serializedCache, data => serializedCache = data);
            var assertion = new UserAssertion("validated-incoming-access-token");
            string refreshToken = Guid.NewGuid().ToString("N");
            string grantType = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "authorization_code";
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", refreshToken, 3600),
                new Dictionary<string, string> { ["grant_type"] = grantType }, idJag: false);
            var ordinary = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenByAuthorizationCode(s_scopes, "code").ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TelemetryTokenTypeConstants.Bearer, ordinary.AuthenticationResultMetadata.TelemetryTokenType);
            CollectionAssert.AreEquivalent(new[] { "ordinary-at" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(useObo ? Array.Empty<string>() : new[] { refreshToken },
                ReadCacheSecrets(serializedCache, "RefreshToken"));
            var requests = new[]
            {
                (Audience, Resource, Scopes: s_scopes),
                (Audience, Resource, Scopes: s_scopes),
                (Audience, Resource, Scopes: s_scopes.Select(scope => scope.ToUpperInvariant()).ToArray()),
                (Audience: Audience + "other", Resource, Scopes: s_scopes),
                (Audience, Resource: Resource + "other", Scopes: s_scopes),
                (Audience, Resource, Scopes: new[] { "agent.admin" }),
                (Audience, Resource: (string)null, Scopes: s_scopes)
            };
            var expectedTokens = new List<string> { "ordinary-at" };
            int requestIndex = 0;

            // Act / Assert
            foreach (var request in requests)
            {
                IConfidentialClientApplication restarted = BuildApp(httpManager);
                AttachSerializedCache(restarted, () => serializedCache, data => serializedCache = data);
                IAccount account = null;
                if (!useObo)
                {
                    account = await restarted.GetAccountAsync(ordinary.Account.HomeAccountId.Identifier).ConfigureAwait(false);
                    Assert.IsNotNull(account);
                }
                bool cacheHit = requestIndex++ == 1;
                string nextRefreshToken = cacheHit ? refreshToken : refreshToken + "-rotated";
                var expected = new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
                };
                if (useObo)
                {
                    expected["assertion"] = assertion.Assertion;
                    expected["requested_token_use"] = "on_behalf_of";
                }
                else
                {
                    expected["refresh_token"] = refreshToken;
                }
                string grantToken = "grant-for-" + nextRefreshToken;
                if (!cacheHit)
                {
                    AddTokenResponse(httpManager, CreateResponse(grantToken, nextRefreshToken, 900, scopes: request.Scopes),
                        expected, resource: request.Resource, audience: request.Audience, scopes: request.Scopes);
                    expectedTokens.Add(grantToken);
                }
                var grant = useObo
                    ? await restarted.AcquireTokenOnBehalfOf(request.Scopes, assertion)
                        .WithIdJag(request.Audience, request.Resource).ExecuteAsync().ConfigureAwait(false)
                    : await restarted.AcquireTokenSilent(request.Scopes, account)
                        .WithIdJag(request.Audience, request.Resource).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(grantToken, grant.AccessToken);
                Assert.AreEqual(cacheHit ? TokenSource.Cache : TokenSource.IdentityProvider, grant.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TelemetryTokenTypeConstants.IdJag, grant.AuthenticationResultMetadata.TelemetryTokenType);
                CollectionAssert.AreEquivalent(expectedTokens, ReadCacheSecrets(serializedCache, "AccessToken"));
                CollectionAssert.AreEquivalent(useObo ? Array.Empty<string>() : new[] { nextRefreshToken },
                    ReadCacheSecrets(serializedCache, "RefreshToken"));

                var cached = useObo
                    ? await restarted.AcquireTokenOnBehalfOf(s_scopes, assertion).ExecuteAsync().ConfigureAwait(false)
                    : await restarted.AcquireTokenSilent(s_scopes, account).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual("ordinary-at", cached.AccessToken);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TelemetryTokenTypeConstants.Bearer, cached.AuthenticationResultMetadata.TelemetryTokenType);
                CollectionAssert.AreEquivalent(expectedTokens, ReadCacheSecrets(serializedCache, "AccessToken"));
                refreshToken = nextRefreshToken;
            }
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        public async Task SerializedAccountsKeepRefreshTokensIsolatedAndRespectRemovalAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            byte[] serializedCache = null;
            IConfidentialClientApplication app = BuildApp(httpManager);
            AttachSerializedCache(app, () => serializedCache, data => serializedCache = data);
            var accounts = new List<IAccount>();
            foreach (string user in new[] { "first-user", "second-user" })
            {
                AddTokenResponse(httpManager, CreateResponse(user + "-at", user + "-rt", 3600, uid: user),
                    new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
                var session = await app.AcquireTokenByAuthorizationCode(s_scopes, user + "-code")
                    .ExecuteAsync().ConfigureAwait(false);
                accounts.Add(session.Account);
                Assert.HasCount(accounts.Count, ReadCacheSecrets(serializedCache, "AccessToken"));
                Assert.HasCount(accounts.Count, ReadCacheSecrets(serializedCache, "RefreshToken"));
            }
            CollectionAssert.AreEquivalent(new[] { "first-user-at", "second-user-at" },
                ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "first-user-rt", "second-user-rt" },
                ReadCacheSecrets(serializedCache, "RefreshToken"));

            // Act
            IConfidentialClientApplication restarted = BuildApp(httpManager);
            AttachSerializedCache(restarted, () => serializedCache, data => serializedCache = data);
            var first = await restarted.GetAccountAsync(accounts[0].HomeAccountId.Identifier).ConfigureAwait(false);
            var second = await restarted.GetAccountAsync(accounts[1].HomeAccountId.Identifier).ConfigureAwait(false);
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
            AddTokenResponse(httpManager, CreateResponse("first-user-grant", "first-user-rotated-rt", uid: "first-user"),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "first-user-rt" });
            var firstGrant = await restarted.AcquireTokenSilent(s_scopes, first)
                .WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(first.HomeAccountId.Identifier, firstGrant.Account.HomeAccountId.Identifier);
            CollectionAssert.AreEquivalent(new[] { "first-user-at", "second-user-at", "first-user-grant" },
                ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "first-user-rotated-rt", "second-user-rt" },
                ReadCacheSecrets(serializedCache, "RefreshToken"));
            await restarted.RemoveAsync(first).ConfigureAwait(false);
            Assert.IsNull(await restarted.GetAccountAsync(first.HomeAccountId.Identifier).ConfigureAwait(false));
            CollectionAssert.AreEquivalent(new[] { "second-user-at" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "second-user-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
            await Assert.ThrowsAsync<MsalUiRequiredException>(() => restarted.AcquireTokenSilent(s_scopes, first)
                .WithIdJag(Audience).ExecuteAsync()).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(new[] { "second-user-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));

            AddTokenResponse(httpManager, CreateResponse("second-user-grant", null, includeIdToken: false, uid: "second-user"),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "second-user-rt" });
            var secondGrant = await restarted.AcquireTokenSilent(s_scopes, second)
                .WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(second.HomeAccountId.Identifier, secondGrant.Account.HomeAccountId.Identifier);
            CollectionAssert.AreEquivalent(new[] { "second-user-at", "second-user-grant" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "second-user-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
            var ordinary = await restarted.AcquireTokenSilent(s_scopes, second).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("second-user-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        public async Task FailedSilentGrantPreservesSerializedSessionAndCanRecoverAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            byte[] serializedCache = null;
            int cacheWrites = 0;
            IConfidentialClientApplication app = BuildApp(httpManager);
            AttachSerializedCache(app, () => serializedCache, data =>
            {
                serializedCache = data;
                cacheWrites++;
            });
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "initial-rt", 3600),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var session = await app.AcquireTokenByAuthorizationCode(s_scopes, "code").ExecuteAsync().ConfigureAwait(false);
            byte[] beforeFailure = serializedCache.ToArray();
            int writesBeforeFailure = cacheWrites;
            AddTokenResponse(httpManager, MockHelpers.CreateFailureTokenResponseMessage("invalid_grant"),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" });

            // Act
            var error = await Assert.ThrowsAsync<MsalUiRequiredException>(() => app.AcquireTokenSilent(s_scopes, session.Account)
                .WithIdJag(Audience).ExecuteAsync()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("invalid_grant", error.ErrorCode);
            Assert.AreEqual(writesBeforeFailure, cacheWrites);
            CollectionAssert.AreEqual(beforeFailure, serializedCache);
            var ordinary = await app.AcquireTokenSilent(s_scopes, session.Account).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
            CollectionAssert.AreEqual(beforeFailure, serializedCache);

            IConfidentialClientApplication restarted = BuildApp(httpManager);
            AttachSerializedCache(restarted, () => serializedCache, data => serializedCache = data);
            var account = await restarted.GetAccountAsync(session.Account.HomeAccountId.Identifier).ConfigureAwait(false);
            Assert.IsNotNull(account);
            AddTokenResponse(httpManager, CreateResponse("recovered-grant", "recovered-rt", includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" });
            var recovered = await restarted.AcquireTokenSilent(s_scopes, account)
                .WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("recovered-grant", recovered.AccessToken);
            CollectionAssert.AreEquivalent(new[] { "ordinary-at", "recovered-grant" }, ReadCacheSecrets(serializedCache, "AccessToken"));
            CollectionAssert.AreEquivalent(new[] { "recovered-rt" }, ReadCacheSecrets(serializedCache, "RefreshToken"));
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public async Task CachedGrantsAreReusedWithoutMatchingOrdinaryTokensAsync(bool useObo, bool sharedCache)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            IConfidentialClientApplication app = BuildApp(httpManager);
            if (sharedCache)
            {
                app.UserTokenCache.SetCacheOptions(CacheOptions.EnableSharedCacheOptions);
                ((ConfidentialClientApplication)app).UserTokenCacheInternal.Accessor.Clear();
            }
            var assertion = new UserAssertion("validated-incoming-access-token");
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "initial-rt", 3600),
                new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "authorization_code"
                }, idJag: false);
            var session = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenByAuthorizationCode(s_scopes, "code").ExecuteAsync().ConfigureAwait(false);
            AddTokenResponse(httpManager, CreateResponse("cached-grant", "rotated-rt", 900),
                new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
                }, resource: Resource);

            // Act
            var first = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            var cached = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("cached-grant", first.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("cached-grant", cached.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            var accessor = (Microsoft.Identity.Client.PlatformsCommon.Shared.InMemoryPartitionedUserTokenCacheAccessor)
                ((ConfidentialClientApplication)app).UserTokenCacheInternal.Accessor;
            Assert.AreEqual(1, accessor.AccessTokenCacheDictionary.Sum(partition => partition.Value.Count),
                "ID-JAG entries must not populate ordinary access-token partitions.");
            string partitionKey = useObo ? assertion.AssertionHash : session.Account.HomeAccountId.Identifier;
            Assert.HasCount(1, accessor.GetAllAccessTokens(partitionKey, partitionDiscriminator: string.Empty));
            Assert.HasCount(1, accessor.GetAllAccessTokens(partitionKey, partitionDiscriminator: Constants.IdJagAudienceCacheKey));
            Assert.HasCount(2, accessor.GetAllAccessTokens(partitionKey));
            Assert.HasCount(2, accessor.GetAllAccessTokens());
            var ordinary = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);

            var expectedRefresh = new Dictionary<string, string>
            {
                ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
            };
            if (!useObo)
            {
                expectedRefresh["refresh_token"] = "rotated-rt";
            }
            AddTokenResponse(httpManager, CreateResponse("replacement-grant", "replacement-rt"), expectedRefresh, resource: Resource);
            var refreshed = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience, Resource).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience, Resource).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("replacement-grant", refreshed.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);

            var expectedOrdinary = new Dictionary<string, string>
            {
                ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
            };
            if (!useObo)
            {
                expectedOrdinary["refresh_token"] = "replacement-rt";
            }
            AddTokenResponse(httpManager, CreateResponse("replacement-at", null, 3600), expectedOrdinary, idJag: false);
            var refreshedOrdinary = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("replacement-at", refreshedOrdinary.AccessToken);
            var retainedGrant = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("replacement-grant", retainedGrant.AccessToken);
            Assert.AreEqual(TokenSource.Cache, retainedGrant.AuthenticationResultMetadata.TokenSource);
            if (sharedCache)
            {
                accessor.Clear();
                Assert.IsEmpty(accessor.GetAllAccessTokens());
                Assert.AreEqual(0, accessor.EntryCount);
            }
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        public async Task IdJagPartitionsPreservePersistenceSnapshotsAndRemovalAsync()
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var externalKeys = new List<string>();
            app.UserTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    externalKeys.Add(args.SuggestedCacheKey);
                }
            });
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", Guid.NewGuid().ToString("N")),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var ordinary = await app.AcquireTokenByAuthorizationCode(s_scopes, "ordinary-code").ExecuteAsync().ConfigureAwait(false);
            AddTokenResponse(httpManager, CreateResponse("id-jag", null),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, resource: Resource);
            await app.AcquireTokenByAuthorizationCode(s_scopes, "grant-code")
                .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
            Assert.HasCount(2, externalKeys);
            Assert.IsTrue(externalKeys.All(key => key == ordinary.Account.HomeAccountId.Identifier));

            byte[] serialized = ((ITokenCacheSerializer)app.UserTokenCache).SerializeMsalV3();
            var snapshot = ((ITokenCacheSnapshotProvider)app.UserTokenCache).CreateSnapshot();
            foreach (bool useSnapshot in new[] { false, true })
            {
                var restored = BuildApp(httpManager);
                if (useSnapshot)
                {
                    ((ITokenCacheSnapshotProvider)restored.UserTokenCache).RestoreSnapshot(snapshot);
                }
                else
                {
                    ((ITokenCacheSerializer)restored.UserTokenCache).DeserializeMsalV3(serialized, shouldClearExistingCache: true);
                }
                var accessor = (Microsoft.Identity.Client.PlatformsCommon.Shared.InMemoryPartitionedUserTokenCacheAccessor)
                    restored.UserTokenCacheInternal.Accessor;
                string partitionKey = ordinary.Account.HomeAccountId.Identifier;
                Assert.HasCount(1, accessor.GetAllAccessTokens(partitionKey, partitionDiscriminator: string.Empty));
                Assert.HasCount(1, accessor.GetAllAccessTokens(partitionKey, partitionDiscriminator: Constants.IdJagAudienceCacheKey));
                Assert.HasCount(1, accessor.GetAllRefreshTokens(partitionKey));
                Assert.AreEqual(2, accessor.EntryCount);
                var cached = await restored.AcquireTokenSilent(s_scopes, ordinary.Account)
                    .WithIdJag(Audience, Resource).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual("id-jag", cached.AccessToken);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                await restored.RemoveAsync(ordinary.Account).ConfigureAwait(false);
                Assert.IsEmpty(accessor.GetAllAccessTokens());
                Assert.IsEmpty(accessor.GetAllRefreshTokens());
                Assert.AreEqual(0, accessor.EntryCount);

                ((ITokenCacheSnapshotProvider)restored.UserTokenCache).RestoreSnapshot(snapshot);
                accessor.DeleteAccessToken(accessor.GetAllAccessTokens(partitionKey, partitionDiscriminator: string.Empty).Single());
                foreach (var refreshToken in accessor.GetAllRefreshTokens())
                {
                    accessor.DeleteRefreshToken(refreshToken);
                }
                Assert.IsTrue(accessor.HasAccessOrRefreshTokens());
                accessor.Clear();
                Assert.IsFalse(accessor.HasAccessOrRefreshTokens());
                Assert.IsEmpty(accessor.GetAllAccessTokens());
                Assert.AreEqual(0, accessor.EntryCount);
            }
        }

        [TestMethod]
        [TestCategory("IdJagFunctional")]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public async Task CachedGrantsRespectExpiryAndClaimsAsync(bool useObo, bool useClaims)
        {
            using var httpManager = new MockHttpManager();
            IConfidentialClientApplication app = BuildApp(httpManager);
            var assertion = new UserAssertion("validated-incoming-access-token");
            AddTokenResponse(httpManager, CreateResponse("initial-grant", "initial-rt", useClaims ? 900 : 1),
                new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "authorization_code"
                });
            var session = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience).ExecuteAsync().ConfigureAwait(false);
            string claims = useClaims ? "{\"access_token\":{\"acrs\":{\"essential\":true,\"value\":\"c1\"}}}" : null;
            var expected = new Dictionary<string, string>
            {
                ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "refresh_token"
            };
            if (useClaims)
            {
                expected["claims"] = claims;
            }
            AddTokenResponse(httpManager, CreateResponse("refreshed-grant", "rotated-rt"), expected);
            var refreshed = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience).WithClaims(claims).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience).WithClaims(claims).ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("refreshed-grant", refreshed.AccessToken);
            Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task CallerSdkMetadataDoesNotPartitionIdJagCacheAsync(bool useObo, bool omitMetadata)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var assertion = new UserAssertion("validated-incoming-access-token");
            var initialParameters = new Dictionary<string, (string, bool)>
            {
                ["CALLER-SDK-ID"] = ("first-sdk", true),
                ["Caller-Sdk-Ver"] = ("1.0", true)
            };
            AddTokenResponse(httpManager, CreateResponse("cached-grant", Guid.NewGuid().ToString("N")),
                new Dictionary<string, string>
                {
                    ["grant_type"] = useObo ? "urn:ietf:params:oauth:grant-type:jwt-bearer" : "authorization_code"
                });
            var session = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience)
                    .WithExtraQueryParameters(initialParameters).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenByAuthorizationCode(s_scopes, "code").WithIdJag(Audience)
                    .WithExtraQueryParameters(initialParameters).ExecuteAsync().ConfigureAwait(false);
            string originalKey = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single().CacheKey;
            var changedParameters = new Dictionary<string, (string, bool)>();
            if (!omitMetadata)
            {
                changedParameters["caller-sdk-id"] = ("second-sdk", true);
                changedParameters["caller-sdk-ver"] = ("2.0", true);
            }

            var cached = useObo
                ? await app.AcquireTokenOnBehalfOf(s_scopes, assertion).WithIdJag(Audience)
                    .WithExtraQueryParameters(changedParameters).ExecuteAsync().ConfigureAwait(false)
                : await app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience)
                    .WithExtraQueryParameters(changedParameters).ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual("cached-grant", cached.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            var cachedToken = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single();
            Assert.AreEqual(originalKey, cachedToken.CacheKey);
            CollectionAssert.AreEquivalent(
                new[] { "msal.id_jag.audience" },
                cachedToken.AdditionalCacheKeyComponents.Keys.ToArray());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CallerCacheKeyNamesDoNotRequireNamespaceValidationAsync(bool idJag)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            AddTokenResponse(httpManager, CreateResponse("partitioned-token", null),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: idJag);
            var request = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
            request.WithAdditionalCacheKeyComponents(new SortedList<string, Func<CancellationToken, Task<string>>>
                {
                    ["msal.id_jag.custom"] = cancellationToken => Task.FromResult("caller-value"),
                    ["msal.id_jag.resource"] = cancellationToken => Task.FromResult("caller-resource")
                });
            if (idJag)
            {
                request.WithIdJag(Audience);
            }
            var result = await request.ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("partitioned-token", result.AccessToken);
            var components = app.UserTokenCacheInternal.Accessor.GetAllAccessTokens().Single().AdditionalCacheKeyComponents;
            Assert.AreEqual("caller-value", components["msal.id_jag.custom"]);
            Assert.AreEqual(!idJag, components.ContainsKey("msal.id_jag.resource"));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task CallerCacheKeysPreserveRefreshTokenPartitioningAsync(bool partitionRefreshToken)
        {
            using var httpManager = new MockHttpManager();
            var app = BuildApp(httpManager);
            var components = new SortedList<string, Func<CancellationToken, Task<string>>>
            {
                ["caller-partition"] = cancellationToken => Task.FromResult("first-partition")
            };
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "initial-rt", 3600),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var bootstrapRequest = app.AcquireTokenByAuthorizationCode(s_scopes, "code");
            bootstrapRequest.WithAdditionalCacheKeyComponents(components);
            bootstrapRequest.CommonParameters.PartitionRefreshToken = partitionRefreshToken;
            var session = await bootstrapRequest.ExecuteAsync().ConfigureAwait(false);
            AddTokenResponse(httpManager, CreateResponse("grant", "rotated-rt"),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" });
            var grantRequest = app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience);
            grantRequest.WithAdditionalCacheKeyComponents(components);
            grantRequest.CommonParameters.PartitionRefreshToken = partitionRefreshToken;
            var grant = await grantRequest.ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("grant", grant.AccessToken);
            var cachedRequest = app.AcquireTokenSilent(s_scopes, session.Account).WithIdJag(Audience);
            cachedRequest.WithAdditionalCacheKeyComponents(components);
            cachedRequest.CommonParameters.PartitionRefreshToken = partitionRefreshToken;
            var cached = await cachedRequest.ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("grant", cached.AccessToken);
            Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
            var ordinaryRequest = app.AcquireTokenSilent(s_scopes, session.Account);
            ordinaryRequest.WithAdditionalCacheKeyComponents(components);
            ordinaryRequest.CommonParameters.PartitionRefreshToken = partitionRefreshToken;
            var ordinary = await ordinaryRequest.ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual("ordinary-at", ordinary.AccessToken);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
            var refreshToken = app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single();
            Assert.AreEqual("rotated-rt", refreshToken.Secret);
            if (partitionRefreshToken)
            {
                Assert.HasCount(1, refreshToken.AdditionalCacheKeyComponents);
                Assert.AreEqual("first-partition", refreshToken.AdditionalCacheKeyComponents["caller-partition"]);
            }
            else
            {
                Assert.IsTrue(refreshToken.AdditionalCacheKeyComponents is null || refreshToken.AdditionalCacheKeyComponents.Count == 0);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task IdJagRefreshPreservesExistingPublicCachePartitionKeysAsync(bool fullRefreshTokenPartition)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            byte[] serializedCache = null;
            var bootstrap = BuildApp(httpManager);
            AttachSerializedCache(bootstrap, () => serializedCache, data => serializedCache = data);
            AddTokenResponse(httpManager, CreateResponse("ordinary-at", "initial-rt", 3600),
                new Dictionary<string, string> { ["grant_type"] = "authorization_code" }, idJag: false);
            var session = await bootstrap.AcquireTokenByAuthorizationCode(s_scopes, "code")
                .WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                .WithCachePartitionKey("other", "B", partitionRefreshToken: fullRefreshTokenPartition)
                .ExecuteAsync().ConfigureAwait(false);
            var originalRefreshToken = bootstrap.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single();
            Assert.HasCount(fullRefreshTokenPartition ? 2 : 1, originalRefreshToken.AdditionalCacheKeyComponents);

            var restarted = BuildApp(httpManager);
            AttachSerializedCache(restarted, () => serializedCache, data => serializedCache = data);
            AddTokenResponse(httpManager, CreateResponse("partitioned-grant", "rotated-rt", includeIdToken: false),
                new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "initial-rt" },
                resource: Resource);

            // Act
            var grant = await restarted.AcquireTokenSilent(s_scopes, session.Account)
                .WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                .WithCachePartitionKey("other", "B")
                .WithIdJag(Audience, Resource)
                .ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual("partitioned-grant", grant.AccessToken);
            var refreshToken = restarted.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single();
            Assert.AreEqual(originalRefreshToken.CacheKey, refreshToken.CacheKey);
            Assert.AreEqual("rotated-rt", refreshToken.Secret);
            CollectionAssert.AreEquivalent(fullRefreshTokenPartition ? new[] { "session", "other" } : new[] { "session" },
                refreshToken.AdditionalCacheKeyComponents.Keys.ToArray());

            var cachedGrant = await restarted.AcquireTokenSilent(s_scopes, session.Account)
                .WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                .WithCachePartitionKey("other", "B")
                .WithIdJag(Audience, Resource)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, cachedGrant.AuthenticationResultMetadata.TokenSource);
            var ordinary = await restarted.AcquireTokenSilent(s_scopes, session.Account)
                .WithCachePartitionKey("session", "A", partitionRefreshToken: true)
                .WithCachePartitionKey("other", "B", partitionRefreshToken: fullRefreshTokenPartition)
                .ExecuteAsync().ConfigureAwait(false);
            Assert.AreEqual(TokenSource.Cache, ordinary.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual("ordinary-at", ordinary.AccessToken);
            Assert.AreEqual(originalRefreshToken.CacheKey, restarted.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single().CacheKey);
        }

        private static void AttachSerializedCache(
            IConfidentialClientApplication app, Func<byte[]> read, Action<byte[]> write)
        {
            app.UserTokenCache.SetBeforeAccess(args =>
            {
                byte[] serializedCache = read();
                if (serializedCache is not null)
                {
                    args.TokenCache.DeserializeMsalV3(serializedCache, shouldClearExistingCache: true);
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

        private static string[] ReadCacheSecrets(byte[] serializedCache, string credentialType)
        {
            Assert.IsNotNull(serializedCache);
            using var document = JsonDocument.Parse(serializedCache);
            return document.RootElement.TryGetProperty(credentialType, out var credentials)
                ? credentials.EnumerateObject().Select(item => item.Value.GetProperty("secret").GetString()).ToArray()
                : Array.Empty<string>();
        }

        private static ConfidentialClientApplication BuildApp(
            MockHttpManager httpManager, IDictionary<string, (string, bool)> extraQueryParameters = null)
        {
            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithAuthority(TestConstants.AuthorityHomeTenant)
                .WithRedirectUri("https://app.example/callback")
                .WithInstanceDiscovery(false)
                .WithExperimentalFeatures()
                .WithHttpManager(httpManager);
            if (extraQueryParameters is not null)
            {
                builder.WithExtraQueryParameters(extraQueryParameters);
            }
            return builder.BuildConcrete();
        }

        private static HttpResponseMessage CreateResponse(
            string token, string refreshToken, int lifetime = 900, bool includeIdToken = true,
            string[] scopes = null, string uid = TestConstants.Uid)
        {
            return MockHelpers.CreateSuccessResponseMessage(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["access_token"] = token,
                ["token_type"] = "Bearer",
                ["expires_in"] = lifetime,
                ["scope"] = string.Join(" ", scopes ?? s_scopes),
                ["refresh_token"] = refreshToken,
                ["client_info"] = MockHelpers.CreateClientInfo(uid),
                ["id_token"] = includeIdToken ? MockHelpers.CreateIdToken(uid, uid + "@example.com") : null,
                ["issued_token_type"] = IdJagTokenType
            }));
        }

        private static MockHttpMessageHandler AddTokenResponse(
            MockHttpManager httpManager,
            HttpResponseMessage response,
            Dictionary<string, string> expectedPostData,
            bool idJag = true,
            string resource = null,
            string audience = Audience,
            string[] scopes = null)
        {
            expectedPostData["client_id"] = TestConstants.ClientId;
            expectedPostData["client_secret"] = TestConstants.ClientSecret;
            expectedPostData["scope"] = (idJag ? audience + "/.default" : string.Join(" ", scopes ?? s_scopes))
                + " openid profile offline_access";
            if (idJag)
            {
                expectedPostData["requested_token_type"] = IdJagTokenType;
                expectedPostData["idjag_scope"] = string.Join(" ", scopes ?? s_scopes);
                if (resource is not null)
                {
                    expectedPostData["idjag_resource"] = resource;
                }

                if (response.IsSuccessStatusCode)
                {
                    var body = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                        response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                    body["idjag_scope"] = body["scope"];
                    body["scope"] = JsonSerializer.SerializeToElement(expectedPostData["scope"]);
                    response.Content.Dispose();
                    response.Content = new StringContent(JsonSerializer.Serialize(body));
                }
            }

            var unexpected = new Dictionary<string, string>
            {
                ["subject_token"] = null,
                ["subject_token_type"] = null,
                ["audience"] = null,
                ["resource"] = null
            };
            if (!idJag)
            {
                unexpected["requested_token_type"] = null;
                unexpected["idjag_scope"] = null;
                unexpected["idjag_resource"] = null;
            }
            if (resource is null)
            {
                unexpected["idjag_resource"] = null;
            }

            var handler = new MockHttpMessageHandler
            {
                ExpectedUrl = TestConstants.AuthorityHomeTenant + "oauth2/v2.0/token",
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = expectedPostData,
                UnExpectedPostData = unexpected,
                AdditionalRequestValidation = request =>
                {
                    string[] telemetry = request.Headers.GetValues("x-client-current-telemetry").Single().Split('|');
                    Assert.HasCount(3, telemetry);
                    string[] platformConfiguration = telemetry[2].Split(',');
                    Assert.AreEqual(
                        idJag ? TelemetryTokenTypeConstants.IdJag : TelemetryTokenTypeConstants.Bearer,
                        int.Parse(platformConfiguration[2], CultureInfo.InvariantCulture));
                },
                ResponseMessage = response
            };
            httpManager.AddMockHandler(handler);
            return handler;
        }
    }
}