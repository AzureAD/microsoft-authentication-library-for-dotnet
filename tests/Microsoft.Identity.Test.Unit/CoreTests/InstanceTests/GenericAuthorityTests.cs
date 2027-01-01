// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CoreTests.InstanceTests
{
    [TestClass]
    public class GenericAuthorityTests : TestBase
    {
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        /// AAD doesn't returns the "scope" in the response
        /// Duende does return the "scope" in the response
        public async Task ClientCredential_Success_Async(bool includeScopeInResponse)
        {
            using (var httpManager = new MockHttpManager())
            {
                string authority = "https://demo.duendesoftware.com";
                IConfidentialClientApplication app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(authority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();

                httpManager.AddMockHandler(
                    CreateOidcHttpHandler(authority + @"/" + Constants.WellKnownOpenIdConfigurationPath));

                httpManager.AddMockHandler(
                    CreateTokenResponseHttpHandler(
                        authority + "/connect/token",
                        scopesInRequest: "api",
                        scopesInResponse: includeScopeInResponse ? "api" : null, 
                        grant: "client_credentials"));

                Assert.AreEqual(authority + "/", app.Authority);
                var confidentailClientApp = (ConfidentialClientApplication)app;
                Assert.AreEqual(AuthorityType.Generic, confidentailClientApp.AuthorityInfo.AuthorityType);

                AuthenticationResult result = await app
                    .AcquireTokenForClient(new[] { "api" })
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(result);
                Assert.IsNotNull(result.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);

                result = await app
                    .AcquireTokenForClient(new[] { "api" })
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(result);
                Assert.IsNotNull(result.AccessToken);
                Assert.AreEqual(TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
                var cachedToken = ((ConfidentialClientApplication)app)
                    .AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single();
                Assert.AreEqual("https://demo.duendesoftware.com/", cachedToken.Environment);
                Assert.AreEqual(string.Empty, cachedToken.TenantId);
                Assert.AreEqual(
                    $"-https://demo.duendesoftware.com/-accesstoken-{TestConstants.ClientId}--api",
                    cachedToken.CacheKey);
            }
        }
      
        [TestMethod]
        [DataRow(true, "https://identity.example/realm-b")]
        [DataRow(false, "https://identity.example/realm-b")]
        [DataRow(true, "https://other-identity.example/realm-b")]
        [DataRow(false, "https://other-identity.example/realm-b")]
        [DataRow(true, "https://identity.example/Realm-a")]
        [DataRow(false, "https://identity.example/Realm-a")]
        [DataRow(true, "https://identity.example:8443/realm-a")]
        [DataRow(false, "https://identity.example:8443/realm-a")]
        [DataRow(true, "https://identity.example/realm-a/nested")]
        [DataRow(false, "https://identity.example/realm-a/nested")]
        public async Task ClientCredential_DifferentOidcIssuers_DoNotShareTokens_Async(
            bool useSharedCache,
            string authorityB)
        {
            // Arrange
            using (var httpManager = new MockHttpManager())
            {
                const string AuthorityA = "https://identity.example/realm-a";
                const string TokenA = "synthetic-token-from-realm-a";
                const string TokenB = "synthetic-token-from-realm-b";
                var scopes = new[] { "api" };
                byte[] serializedCache = null;

                ConfidentialClientApplication CreateApp(string authority, string clientSecret)
                {
                    var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                        .WithHttpManager(httpManager)
                        .WithOidcAuthority(authority)
                        .WithClientSecret(clientSecret);

                    if (useSharedCache)
                    {
                        builder.WithCacheOptions(CacheOptions.EnableSharedCacheOptions);
                    }

                    var app = builder.BuildConcrete();
                    if (!useSharedCache)
                    {
                        app.AppTokenCache.SetBeforeAccess(args =>
                        {
                            Assert.AreEqual($"{TestConstants.ClientId}__AppTokenCache", args.SuggestedCacheKey);
                            args.TokenCache.DeserializeMsalV3(serializedCache, shouldClearExistingCache: true);
                        });
                        app.AppTokenCache.SetAfterAccess(args =>
                        {
                            if (args.HasStateChanged)
                            {
                                serializedCache = args.TokenCache.SerializeMsalV3();
                            }
                        });
                    }

                    return app;
                }

                void AddIssuerResponses(string authority, string clientSecret, string token)
                {
                    httpManager.AddMockHandler(CreateOidcHttpHandler(
                        $"{authority}/{Constants.WellKnownOpenIdConfigurationPath}", authority));
                    httpManager.AddMockHandler(new MockHttpMessageHandler
                    {
                        ExpectedMethod = HttpMethod.Post,
                        ExpectedUrl = $"{authority}/connect/token",
                        ExpectedPostData = new Dictionary<string, string>
                        {
                            { "client_id", TestConstants.ClientId },
                            { "client_secret", clientSecret },
                            { "grant_type", "client_credentials" },
                            { "scope", "api" }
                        },
                        ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(token)
                    });
                }

                var appA = CreateApp(AuthorityA, "synthetic-secret-a");
                var appB = CreateApp(authorityB, "synthetic-secret-b");

                try
                {
                    // Act
                    AddIssuerResponses(AuthorityA, "synthetic-secret-a", TokenA);
                    var resultA = await appA.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                    // Assert
                    Assert.AreEqual(TokenA, resultA.AccessToken);
                    Assert.AreEqual(TokenSource.IdentityProvider, resultA.AuthenticationResultMetadata.TokenSource);
                    Assert.HasCount(1, appA.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                    Assert.AreEqual(TokenA, appA.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single().Secret);
                    var entryA = appA.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single();
                    Assert.AreEqual(AuthorityA, entryA.Environment);
                    Assert.AreEqual(string.Empty, entryA.TenantId);
                    Assert.AreEqual(string.Empty, resultA.TenantId);
                    Assert.IsNull(appA.AuthorityInfo.CreateAuthority().TenantId);
                    Assert.AreEqual(
                        $"-{AuthorityA.Replace("-", "%2D")}-accesstoken-{TestConstants.ClientId}--api",
                        entryA.CacheKey);
                    Assert.AreEqual(0, httpManager.QueueSize);

                    // Act
                    AddIssuerResponses(authorityB, "synthetic-secret-b", TokenB);
                    var resultB = await appB.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                    // Assert
                    Assert.AreEqual(TokenB, resultB.AccessToken,
                        "A request for issuer B must not return issuer A's cached token.");
                    Assert.AreEqual(TokenSource.IdentityProvider, resultB.AuthenticationResultMetadata.TokenSource);
                    Assert.AreEqual(0, httpManager.QueueSize, "Issuer B's discovery and token responses must be consumed.");
                    Assert.IsTrue(appB.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Any(item => item.Secret == TokenB));
                    Assert.HasCount(2, appB.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                    var entryB = appB.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single(item => item.Secret == TokenB);
                    Assert.AreEqual(authorityB, entryB.Environment);
                    Assert.AreEqual(string.Empty, entryB.TenantId);
                    Assert.AreEqual(string.Empty, resultB.TenantId);
                    Assert.AreEqual(
                        $"-{authorityB.Replace("-", "%2D")}-accesstoken-{TestConstants.ClientId}--api",
                        entryB.CacheKey);
                    entryA = appB.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single(item => item.Secret == TokenA);
                    Assert.AreEqual(AuthorityA, entryA.Environment);
                    Assert.AreEqual(string.Empty, entryA.TenantId);

                    // Act
                    var cachedA = await appA.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                    // Assert
                    Assert.AreEqual(TokenA, cachedA.AccessToken);
                    Assert.AreEqual(TokenSource.Cache, cachedA.AuthenticationResultMetadata.TokenSource,
                        "Saving B's token must not evict A's token.");
                    Assert.IsTrue(appA.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Any(item => item.Secret == TokenA));
                    Assert.HasCount(2, appA.AppTokenCacheInternal.Accessor.GetAllAccessTokens());

                    // Act
                    var cachedB = await appB.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                    // Assert
                    Assert.AreEqual(TokenB, cachedB.AccessToken);
                    Assert.AreEqual(TokenSource.Cache, cachedB.AuthenticationResultMetadata.TokenSource);
                    Assert.IsTrue(appB.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Any(item => item.Secret == TokenB));
                    Assert.HasCount(2, appB.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                }
                finally
                {
                    // Preserve the isolation assertion if the defect leaves B's HTTP responses unused.
                    httpManager.ClearQueue();
                }
            }
        }

        [TestMethod]
        [DataRow("identity.example", null)]
        [DataRow("identity.example", "realm-a")]
        [DataRow("https://identity.example/realm-b", null)]
        [DataRow("https://identity.example/Realm-a", null)]
        [DataRow("https://identity.example:8443/realm-a", null)]
        public async Task ClientCredential_LegacyOrDifferentAuthorityToken_IsNotReused_Async(
            string cachedEnvironment, string cachedRealm)
        {
            // Arrange
            const string Authority = "https://identity.example/realm-a";
            using (var httpManager = new MockHttpManager())
            {
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(Authority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .BuildConcrete();
                var scopes = new[] { "api" };
                httpManager.AddMockHandler(CreateOidcHttpHandler(
                    $"{Authority}/{Constants.WellKnownOpenIdConfigurationPath}", Authority));
                httpManager.AddMockHandler(CreateTokenResponseHttpHandler(
                    $"{Authority}/connect/token", "api", "api", "client_credentials"));
                await app.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                var cachedToken = app.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single();
                app.AppTokenCacheInternal.Accessor.Clear();
                cachedToken = new MsalAccessTokenCacheItem(
                    cachedEnvironment,
                    cachedToken.ClientId,
                    cachedToken.ScopeString,
                    cachedRealm,
                    cachedToken.Secret,
                    cachedToken.CachedAt,
                    cachedToken.ExpiresOn,
                    cachedToken.ExtendedExpiresOn,
                    cachedToken.RawClientInfo,
                    cachedToken.HomeAccountId);
                app.AppTokenCacheInternal.Accessor.SaveAccessToken(
                    MsalAccessTokenCacheItem.FromJsonString(cachedToken.ToJsonString()));
                httpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Post,
                    ExpectedUrl = $"{Authority}/connect/token",
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage("synthetic-refreshed-token")
                });

                // Act
                var refreshed = await app.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, refreshed.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("synthetic-refreshed-token", refreshed.AccessToken);
                var refreshedEntry = app.AppTokenCacheInternal.Accessor.GetAllAccessTokens()
                    .Single(item => item.Secret == refreshed.AccessToken);
                Assert.AreEqual(Authority, refreshedEntry.Environment);
                Assert.AreEqual(string.Empty, refreshedEntry.TenantId);
                Assert.AreEqual(
                    $"-{Authority.Replace("-", "%2D")}-accesstoken-{TestConstants.ClientId}--api",
                    refreshedEntry.CacheKey);

                // Act
                var cached = await app.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(refreshed.AccessToken, cached.AccessToken);
            }
        }

        [TestMethod]
        [DataRow("https://IDENTITY.example:443/realm-a/")]
        [DataRow("https://identity.example/realm-a")]
        public async Task ClientCredential_EquivalentOidcAuthorities_ReuseToken_Async(string equivalentAuthority)
        {
            // Arrange
            const string Authority = "https://identity.example/realm-a";
            using (var httpManager = new MockHttpManager())
            {
                ConfidentialClientApplication CreateApp(string authority) =>
                    ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                        .WithHttpManager(httpManager)
                        .WithOidcAuthority(authority)
                        .WithClientSecret(TestConstants.ClientSecret)
                        .WithCacheOptions(CacheOptions.EnableSharedCacheOptions)
                        .BuildConcrete();

                var app = CreateApp(Authority);
                var equivalentApp = CreateApp(equivalentAuthority);
                var scopes = new[] { "api" };
                httpManager.AddMockHandler(CreateOidcHttpHandler(
                    $"{Authority}/{Constants.WellKnownOpenIdConfigurationPath}", Authority));
                httpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Post,
                    ExpectedUrl = $"{Authority}/connect/token",
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseWithClientInfoMessage()
                });
                var first = await app.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("identity.example", first.Account.Environment);
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.AreEqual(Authority, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single().Environment);
                Assert.AreEqual(string.Empty, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single().TenantId);
                Assert.AreEqual(string.Empty, first.TenantId);

                // Act
                var cached = await equivalentApp.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(first.AccessToken, cached.AccessToken);
                Assert.AreEqual("identity.example", cached.Account.Environment);
                Assert.AreEqual(string.Empty, cached.TenantId);
                Assert.HasCount(1, equivalentApp.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
            }
        }

        [TestMethod]
        public async Task UserAuth_HappyPath_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                string authority = "https://demo.duendesoftware.com";
                var requestedScopes = new[] { "all:catchreport", "email" };

                var cca = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithRedirectUri("http://some_redirect_uri")
                    .WithClientSecret(TestConstants.ClientSecret)
                    .WithHttpManager(httpManager)
                    .WithLegacyCacheCompatibility(false)
                    .WithOidcAuthority(authority)
                    .Build();

                httpManager.AddMockHandler(
                    CreateOidcHttpHandler(authority + @"/" + Constants.WellKnownOpenIdConfigurationPath));

                httpManager.AddMockHandler(
                     CreateTokenResponseHttpHandler(
                         authority + "/connect/token",
                         scopesInRequest: string.Join(" ", requestedScopes),
                         scopesInResponse: "openid profile email all:catchreport offline_access",
                         grant: "authorization_code"));

                Debug.WriteLine("Scopes returned: openid profile email all:catchreport offline_access");
                var result = await cca.AcquireTokenByAuthorizationCode(requestedScopes, "auth_code")
                                        .ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);

                var result2 = await cca.AcquireTokenSilent(requestedScopes, result.Account)                
                    .ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(TokenSource.Cache, result2.AuthenticationResultMetadata.TokenSource);

                CoreAssert.AreAccountsEqual(
                    TestConstants.Email,
                    (new Uri(authority)).Host,
                    "sub",
                    null,
                    "sub",
                    result.Account, 
                    result2.Account);

            }
        }

        [TestMethod]
        public async Task ExtraQueryParametersArePresevedTest()
        {
            using (var httpManager = new MockHttpManager())
            {
                const string QP = "key1=val1&key2=val2";
                const string Authority = "https://demo.duendesoftware.com";
                const string AuthorityWithQP = $"{Authority}?{QP}";

                var requestedScopes = new[] { "all:catchreport", "email" };

                var cca = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithRedirectUri("http://some_redirect_uri")
                    .WithClientSecret(TestConstants.ClientSecret)
                    .WithHttpManager(httpManager)
                    .WithLegacyCacheCompatibility(false)
                    .WithOidcAuthority(AuthorityWithQP)
                    .Build();

                string oidcDocument = TestConstants.GenericOidcResponse;
                oidcDocument = oidcDocument.Replace(
                    "https://demo.duendesoftware.com/connect/authorize", 
                    $"https://demo.duendesoftware.com/connect/authorize?{QP}");

                oidcDocument = oidcDocument.Replace(
                   "https://demo.duendesoftware.com/connect/token",
                   $"https://demo.duendesoftware.com/connect/token?{QP}");

                var oidcHandler = new MockHttpMessageHandler()
                {
                    ExpectedMethod = HttpMethod.Get,                    
                    ResponseMessage = MockHelpers.CreateSuccessResponseMessage(oidcDocument)
                };

                var oidcHttpResult = httpManager.AddMockHandler(oidcHandler);

                var tokenHttpResult = httpManager.AddMockHandler(
                     CreateTokenResponseHttpHandler(
                          $"{Authority}/connect/token?{QP}",  // notice the QP
                         scopesInRequest: string.Join(" ", requestedScopes),
                         scopesInResponse: "openid profile email all:catchreport offline_access",
                         grant: "authorization_code"));

                Debug.WriteLine("Scopes returned: openid profile email all:catchreport offline_access");
                var result = await cca.AcquireTokenByAuthorizationCode(requestedScopes, "auth_code")
                                        .ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(
                    $"{Authority}/connect/token?{QP}", 
                    tokenHttpResult.ActualRequestMessage.RequestUri.ToString());
                Assert.AreEqual(
                    $"{Authority}/.well-known/openid-configuration?{QP}",
                    oidcHttpResult.ActualRequestMessage.RequestUri.ToString());
            }
        }

        // Test for https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/4474
        [TestMethod]
        public async Task UserAuth_ScopeOrder_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                string authority = "https://demo.duendesoftware.com";
                var requestedScopes = new[] { "all:catchreport", "email" };

                var cca = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithRedirectUri("http://some_redirect_uri")
                    .WithClientSecret(TestConstants.ClientSecret)
                    .WithHttpManager(httpManager)
                    .WithLegacyCacheCompatibility(false)
                    .WithOidcAuthority(authority)
                    .Build();

                httpManager.AddMockHandler(
                    CreateOidcHttpHandler(authority + @"/" + Constants.WellKnownOpenIdConfigurationPath));

                httpManager.AddMockHandler(
                     CreateTokenResponseHttpHandler(
                         authority + "/connect/token",
                         scopesInRequest: string.Join(" ", requestedScopes),
                         scopesInResponse: "openid profile email all:catchreport offline_access",
                         grant: "authorization_code"));

                Debug.WriteLine("Scopes returned: openid profile email all:catchreport offline_access");
                var result = await cca.AcquireTokenByAuthorizationCode(requestedScopes, "auth_code")
                                        .ExecuteAsync().ConfigureAwait(false);

#pragma warning disable CS0618 // Type or member is obsolete
                var accounts = (await cca.GetAccountsAsync().ConfigureAwait(false));
#pragma warning restore CS0618 // Type or member is obsolete

                var account1 = accounts.First();
                Assert.AreEqual("sub", account1.HomeAccountId.Identifier);
                Assert.IsNull(account1.HomeAccountId.TenantId);

                // This is because of how we've done it in ADFS. Probably doesn't matter what value is used here, as it is not defined for non-Microsoft.
                Assert.AreEqual("sub", account1.HomeAccountId.ObjectId);

                // the account id is based only on the sub claim
                var account2 = await cca.GetAccountAsync("sub").ConfigureAwait(false);

                CoreAssert.AreAccountsEqual(
                    TestConstants.Email,
                    (new Uri(authority)).Host,
                    "sub",
                    null,
                    "sub",
                    account1,
                    account2,
                    result.Account);

                Debug.WriteLine("STS scopes returned in a different order ");
                httpManager.AddMockHandler(
                    CreateTokenResponseHttpHandler(
                        authority + "/connect/token",
                        scopesInRequest: string.Join(" ", requestedScopes),
                        scopesInResponse: "email openid profile all:catchreport offline_access", // this is different from above!
                        grant: "refresh_token"));

                var result2 = await cca.AcquireTokenSilent(requestedScopes, result.Account)
                    .WithForceRefresh(true)
                    .ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(TokenSource.IdentityProvider, result2.AuthenticationResultMetadata.TokenSource);

                Debug.WriteLine("This would result in multiple matching tokens error");
                var result3 = await cca.AcquireTokenSilent(requestedScopes, result.Account)
                    .ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(TokenSource.Cache, result3.AuthenticationResultMetadata.TokenSource);
            }
        }

        [TestMethod]
        [DataRow("https://demo.duend esoftware.com")]
        public void MalformedAuthority_ThrowsException(string malformedAuthority)
        {
            // Tenant and authority modifiers
            Assert.Throws<ArgumentException>(() =>
                ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithOidcAuthority(malformedAuthority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build());
        }

        [TestMethod]
        [DataRow("oidc_response_not_json")]
        [DataRow("oidc_response_http_error")]
        public async Task BadOidcResponse_ThrowsException_Async(string badOidcResponseType)
        {
            using (var httpManager = new MockHttpManager())
            {
                string authority = "https://demo.duendesoftware.com";
                IConfidentialClientApplication app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(authority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();

                string oidcEndpoint = authority + @"/" + Constants.WellKnownOpenIdConfigurationPath;

                HttpResponseMessage responseMessage;
                switch (badOidcResponseType)
                {
                    case "oidc_response_not_json":
                        responseMessage = MockHelpers.CreateSuccessResponseMessage("bad_response_no_json");
                        break;
                    case "oidc_response_http_error":
                        responseMessage = MockHelpers.CreateFailureMessage(System.Net.HttpStatusCode.BadRequest, "");
                        break;
                    default:
                        throw new NotImplementedException();
                }

                var oidcMock = new MockHttpMessageHandler()
                {
                    ExpectedMethod = HttpMethod.Get,
                    ExpectedUrl = oidcEndpoint,
                    ResponseMessage = responseMessage
                };

                httpManager.AddMockHandler(oidcMock);

                Assert.AreEqual(authority + "/", app.Authority);
                var confidentailClientApp = (ConfidentialClientApplication)app;
                Assert.AreEqual(AuthorityType.Generic, confidentailClientApp.AuthorityInfo.AuthorityType);

                var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(() =>
                         app.AcquireTokenForClient(new[] { "api" })
                             .ExecuteAsync())
                             .ConfigureAwait(false);

                switch (badOidcResponseType)
                {
                    case "oidc_response_not_json":
                        Assert.AreEqual("oidc_failure", ex.ErrorCode);
                        break;
                    case "oidc_response_http_error":
                        Assert.AreEqual("http_status_not_200", ex.ErrorCode);
                        Assert.AreEqual(400, ex.StatusCode);
                        break;
                    default:
                        throw new NotImplementedException();
                }
            }
        }

        [TestMethod]
        public async Task Oidc_Malformed_Failure_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                string authority = TestConstants.CiamCUDAuthorityMalformed;
                IConfidentialClientApplication app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(authority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();

                httpManager.AddMockHandler(
                    CreateOidcHttpHandler($"{authority}/{Constants.WellKnownOpenIdConfigurationPath}", authority));

                httpManager.AddFailureTokenEndpointResponse(
                                error: "error",
                                AadErrorCode: Constants.AadAccountTypeAndResourceIncompatibleErrorCode,
                                expectedUrl: $"{TestConstants.CiamCUDAuthorityMalformed}/connect/token");

                Assert.AreEqual(authority, app.Authority);
                var confidentailClientApp = (ConfidentialClientApplication)app;
                Assert.AreEqual(AuthorityType.Generic, confidentailClientApp.AuthorityInfo.AuthorityType);

                var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(() =>
                         app.AcquireTokenForClient(new[] { "api" })
                             .ExecuteAsync())
                             .ConfigureAwait(false);

                Assert.Contains(string.Format( CultureInfo.InvariantCulture, MsalErrorMessage.MalformedOidcAuthorityFormat, TestConstants.CiamCUDAuthorityMalformed), ex.Message);

                httpManager.AddFailureTokenEndpointResponse(
                error: "error",
                AadErrorCode: Constants.AadMissingScopeErrorCode,
                expectedUrl: $"{TestConstants.CiamCUDAuthorityMalformed}/connect/token");

                ex = await AssertException.TaskThrowsAsync<MsalServiceException>(() =>
                         app.AcquireTokenForClient(new[] { "api" })
                             .ExecuteAsync())
                             .ConfigureAwait(false);

                Assert.Contains(string.Format( CultureInfo.InvariantCulture, MsalErrorMessage.MalformedOidcAuthorityFormat, TestConstants.CiamCUDAuthorityMalformed), ex.Message);
            }
        }

        [TestMethod]
        public async Task OidcIssuerValidation_AcceptsDifferentPath_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                // This test was made to cover an issue that realistically would only happen with Microsoft authorities in multi-tenant scenarios,
                // so it uses a Microsoft host instead of the custom domain used in other tests.
                string microsoftHost = "login.microsoftonline.com";
                string authority = $"https://{microsoftHost}/organizations/2.0/";
                string issuerWithDifferentPath = $"https://{microsoftHost}/someTenant/2.0/";

                IConfidentialClientApplication app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(authority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();

                // Create OIDC document with a Microsoft host and an issuer that has matching host but different path
                string oidcDocumentWithDifferentPath = TestConstants.GenericOidcResponse.Replace(
                        $"\"issuer\":\"{TestConstants.GenericAuthority}\"",
                        $"\"issuer\":\"{issuerWithDifferentPath}\"");
                oidcDocumentWithDifferentPath = oidcDocumentWithDifferentPath.Replace(
                        "demo.duendesoftware.com",
                        microsoftHost);

                // Mock OIDC endpoint response
                httpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Get,
                    ExpectedUrl = $"{authority}{Constants.WellKnownOpenIdConfigurationPath}",
                    ResponseMessage = MockHelpers.CreateSuccessResponseMessage(oidcDocumentWithDifferentPath)
                });

                // Mock token endpoint response
                httpManager.AddMockHandler(
                    CreateTokenResponseHttpHandler(
                        $"https://{microsoftHost}/connect/token",
                        scopesInRequest: "api",
                        scopesInResponse: "api", 
                        grant: "client_credentials"));

                // Should not throw an exception with our updated validation
                var result = await app.AcquireTokenForClient(new[] { "api" }).ExecuteAsync().ConfigureAwait(false);
                
                Assert.IsNotNull(result);
                Assert.IsNotNull(result.AccessToken);
            }
        }

        [TestMethod]
        public async Task OidcIssuerValidation_ThrowsForNonMatchingIssuer_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                string wrongIssuer = "https://wrong.issuer.com";

                IConfidentialClientApplication app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(TestConstants.GenericAuthority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();

                // Create OIDC document with non-matching issuer
                string validOidcDocumentWithWrongIssuer = TestConstants.GenericOidcResponse.Replace(
                        $"\"issuer\":\"{TestConstants.GenericAuthority}\"",
                        $"\"issuer\":\"{wrongIssuer}\"");

                // Mock OIDC endpoint response
                httpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Get,
                    ExpectedUrl = $"{TestConstants.GenericAuthority}/{Constants.WellKnownOpenIdConfigurationPath}",
                    ResponseMessage = MockHelpers.CreateSuccessResponseMessage(validOidcDocumentWithWrongIssuer)
                });

                var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(() =>
                    app.AcquireTokenForClient(new[] { "api" }).ExecuteAsync()
                ).ConfigureAwait(false);

                string expectedErrorMessage = string.Format(MsalErrorMessage.IssuerValidationFailed, app.Authority, wrongIssuer);

                Assert.AreEqual(MsalError.AuthorityValidationFailed, ex.ErrorCode);
                Assert.AreEqual(expectedErrorMessage, ex.Message, 
                    "Error message should match the expected error message.");
            }
        }

        public static IEnumerable<object[]> GetIssuerValidationScenariosWithMetadata()
        {
            var rootedAuthorityScenarios = new[]
            {
                new object[] { "RootDot_KnownAuthority_RegionalIssuer", "https://login.microsoftonline.com./tenant", "https://eastus.login.microsoftonline.com/tenant", true },
                new object[] { "RootDot_KnownAuthority_CiamIssuer", "https://login.microsoftonline.com./mytenantid", "https://mytenantid.ciamlogin.com/mytenantid/v2.0", false },
                new object[] { "RootDot_CustomAuthority_RegionalIssuer", "https://custom.example.com./tenant", "https://eastus.login.microsoftonline.com/tenant", false },
                new object[] { "RootDot_CustomAuthority_CiamIssuer", "https://custom.example.com./mytenantid", "https://mytenantid.ciamlogin.com/mytenantid/v2.0", true }
            };
            foreach (object[] scenario in OidcIssuerValidationTests.GetIssuerValidationScenarios().Concat(rootedAuthorityScenarios))
            {
                yield return scenario.Concat(new object[] { false }).ToArray();
                yield return scenario.Concat(new object[] { true }).ToArray();
            }
        }

        [TestMethod]
        [DynamicData(nameof(GetIssuerValidationScenariosWithMetadata))]
        public async Task OidcIssuerValidation_SharedScenarios_Async(
            string scenario, string authority, string issuer, bool expectedValid, bool useCustomInstanceMetadata)
        {
            // Arrange
            using (var httpManager = new MockHttpManager())
            {
                var builder = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(authority)
                    .WithRedirectUri(TestConstants.RedirectUri)
                    .WithClientSecret(TestConstants.ClientSecret);

                if (useCustomInstanceMetadata)
                {
                    string authorityHost = new Uri(authority).Host;
                    string issuerHost = new Uri(issuer).Host;
                    string aliases = string.Join(",", new[] { authorityHost, issuerHost }
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(host => $"\"{host}\""));
                    builder.WithInstanceDiscoveryMetadata(
                        $@"{{""metadata"":[{{""preferred_network"":""{authorityHost}"",""preferred_cache"":""{authorityHost}"",""aliases"":[{aliases}]}}]}}");
                }

                var app = builder.Build();

                string discoveryEndpoint = authority.TrimEnd('/') + "/" + Constants.WellKnownOpenIdConfigurationPath;
                const string tokenEndpoint = TestConstants.GenericAuthority + "/connect/token";
                const string authorizationEndpoint = TestConstants.GenericAuthority + "/connect/authorize";
                var scopes = new[] { "api" };

                for (int attempt = 0; !expectedValid && attempt < 2; attempt++)
                {
                    var rejectedDiscovery = httpManager.AddMockHandler(
                        CreateOidcHttpHandler(discoveryEndpoint, issuer: issuer));
                    var blockedTokenRequest = httpManager.AddMockHandler(
                        CreateTokenResponseHttpHandler(tokenEndpoint, "api", "api", "client_credentials"));
                    Func<Task> operation = attempt == 0
                        ? () => app.AcquireTokenForClient(scopes).ExecuteAsync()
                        : () => app.GetAuthorizationRequestUrl(scopes).ExecuteAsync();

                    // Act
                    var exception = await AssertException.TaskThrowsAsync<MsalServiceException>(operation)
                        .ConfigureAwait(false);

                    // Assert
                    Assert.AreEqual(MsalError.AuthorityValidationFailed, exception.ErrorCode, scenario);
                    Assert.IsNotNull(rejectedDiscovery.ActualRequestMessage, scenario);
                    Assert.IsNull(blockedTokenRequest.ActualRequestMessage, scenario);
                    Assert.AreEqual(1, httpManager.QueueSize, scenario);
                    httpManager.ClearQueue();
                }

                var acceptedDiscovery = httpManager.AddMockHandler(
                    CreateOidcHttpHandler(discoveryEndpoint, issuer: expectedValid ? issuer : authority));

                // Act
                Uri authorizationUri = await app.GetAuthorizationRequestUrl(scopes)
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(authorizationEndpoint, authorizationUri.GetLeftPart(UriPartial.Path), scenario);
                Assert.IsNotNull(acceptedDiscovery.ActualRequestMessage, scenario);
                Assert.AreEqual(0, httpManager.QueueSize, scenario);

                var tokenRequest = httpManager.AddMockHandler(
                    CreateTokenResponseHttpHandler(tokenEndpoint, "api", "api", "client_credentials"));

                // Act
                AuthenticationResult result = await app.AcquireTokenForClient(scopes)
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource, scenario);
                Assert.IsNotNull(tokenRequest.ActualRequestMessage, scenario);
                Assert.AreEqual(0, httpManager.QueueSize, scenario);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OidcDiscovery_TransportFailureAndCancellation_PreserveErrorAndAllowRecovery_Async(bool cancelRequest)
        {
            // Arrange
            using (var httpManager = new MockHttpManager(disableInternalRetries: true))
            using (var cancellation = new CancellationTokenSource())
            {
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithOidcAuthority(TestConstants.GenericAuthority)
                    .WithClientSecret(TestConstants.ClientSecret)
                    .Build();
                string discoveryEndpoint = TestConstants.GenericAuthority + "/" + Constants.WellKnownOpenIdConfigurationPath;
                var failedDiscovery = CreateOidcHttpHandler(discoveryEndpoint);
                if (cancelRequest)
                {
                    failedDiscovery.AdditionalRequestValidation = _ => cancellation.Cancel();
                }
                else
                {
                    failedDiscovery.ExceptionToThrow = new HttpRequestException("Synthetic discovery transport failure");
                }
                httpManager.AddMockHandler(failedDiscovery);

                // Act
                var exception = await AssertException.TaskThrowsAsync<MsalServiceException>(() =>
                    app.AcquireTokenForClient(new[] { "api" }).ExecuteAsync(cancellation.Token))
                    .ConfigureAwait(false);

                // Assert
                Assert.AreEqual("oidc_failure", exception.ErrorCode);
                if (cancelRequest)
                {
                    Assert.IsInstanceOfType<OperationCanceledException>(exception.InnerException);
                    Assert.IsTrue(cancellation.IsCancellationRequested);
                }
                else
                {
                    Assert.AreSame(failedDiscovery.ExceptionToThrow, exception.InnerException);
                }
                Assert.IsNotNull(failedDiscovery.ActualRequestMessage);
                Assert.AreEqual(0, httpManager.QueueSize);

                var validDiscovery = httpManager.AddMockHandler(CreateOidcHttpHandler(discoveryEndpoint));
                httpManager.AddMockHandler(CreateTokenResponseHttpHandler(
                    TestConstants.GenericAuthority + "/connect/token", "api", "api", "client_credentials"));

                // Act
                AuthenticationResult result = await app.AcquireTokenForClient(new[] { "api" })
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
                Assert.IsNotNull(validDiscovery.ActualRequestMessage);
                Assert.AreEqual(0, httpManager.QueueSize);
            }
        }

        private static MockHttpMessageHandler CreateTokenResponseHttpHandler(
            string tokenEndpoint,
            string scopesInRequest,
            string scopesInResponse, 
            string grant)
        {
            IDictionary<string, string> expectedRequestBody = new Dictionary<string, string>
            {
                { "scope", scopesInRequest },
                { "grant_type", grant },
                { "client_id", TestConstants.ClientId },
                { "client_secret", TestConstants.ClientSecret }
            };

            string responseWithScopes = @"{ ""access_token"":""secret"", ""expires_in"":3600, ""token_type"":""Bearer"", ""scope"":""scope_placeholder"" }";
            string responseWithoutScopes = @"{ ""access_token"":""secret"", ""expires_in"":3600, ""token_type"":""Bearer"" }";

            string response = scopesInResponse != null ?
                responseWithScopes.Replace("scope_placeholder", scopesInResponse)
                : responseWithoutScopes;

            // user flows have ID token - inject it into the response
            if (grant != "client_credentials")
            {
                response = response.Insert(response.Length - 1, ",\"id_token\":\"" + CreateIdToken() + "\"");

                // insert a fake refresh token with key refresh_token
                response = response.Insert(response.Length - 1, ",\"refresh_token\":\"secret\"");

                expectedRequestBody["scope"] = scopesInRequest + " openid profile offline_access";
            }

            return new MockHttpMessageHandler()
            {
                ExpectedUrl = tokenEndpoint,
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = expectedRequestBody,
                ResponseMessage = MockHelpers.CreateSuccessResponseMessage(response)
            };
        }        

        private static string CreateIdToken()
        {
            // as per https://openid.net/specs/openid-connect-core-1_0.html#StandardClaims
            // but not all claims are required. Adding only a few that MSAL uses.
            string id = "{\"aud\": \"e854a4a7-6c34-449c-b237-fc7a28093d84\"," +
                       "\"iss\": \"https://demo.duendesoftware.com\"," +
                       "\"iat\": 1455833828," +
                       "\"exp\": 1455837728," +
                       "\"name\": \""+ TestConstants.Email + "\"," +
                       "\"email\": \""+ TestConstants.Email + "\"," +
                       "\"sub\": \"sub\"" +
                "}";

            return string.Format(CultureInfo.InvariantCulture, "someheader.{0}.somesignature", Base64UrlHelpers.Encode(id));
        }

        private static MockHttpMessageHandler CreateOidcHttpHandler(
            string oidcEndpoint, string authority = null, string issuer = null)
        {
            string response = issuer is null
                ? TestConstants.GetOidcResponse(authority)
                : TestConstants.GenericOidcResponse.Replace(
                    $"\"issuer\":\"{TestConstants.GenericAuthority}\"", $"\"issuer\":\"{issuer}\"");

            return new MockHttpMessageHandler()
            {
                ExpectedMethod = HttpMethod.Get,
                ExpectedUrl = oidcEndpoint,
                ResponseMessage = MockHelpers.CreateSuccessResponseMessage(response)
            };
        }
    }
}
