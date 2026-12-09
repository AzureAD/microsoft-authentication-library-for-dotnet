// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.RP;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Microsoft.Identity.Client.Extensibility;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.Identity.Test.Unit.PublicApiTests
{
    [TestClass]
    [DeploymentItem(@"Resources\valid.crtfile")]
    [DeploymentItem("Resources\\OpenidConfiguration-QueryParams-B2C.json")]
    public class ConfidentialClientApplicationTests : TestBase
    {

        private byte[] _serializedCache;        

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task ClientSecretDeprecation_PreservesRequestsAndCacheAsync(bool fromJsonOptions)
        {
            // Arrange
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();
                ConfidentialClientApplicationBuilder builder;
                if (fromJsonOptions)
                {
                    var options = System.Text.Json.JsonSerializer.Deserialize<ConfidentialClientApplicationOptions>(
                        "{\"ClientId\":\"" + TestConstants.ClientId + "\",\"ClientSecret\":\"legacy-secret\"}");
                    builder = ConfidentialClientApplicationBuilder.CreateWithApplicationOptions(options);
                }
                else
                {
#pragma warning disable CS0618 // Exercise the legacy secret configuration contract.
                    builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId).WithClientSecret("legacy-secret");
#pragma warning restore CS0618
                }

                var app = builder.WithHttpManager(httpManager).BuildConcrete();
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(
                    expectedPostData: new Dictionary<string, string>
                    {
                        { "client_id", TestConstants.ClientId },
                        { "client_secret", "legacy-secret" },
                        { "grant_type", "client_credentials" },
                        { "scope", TestConstants.s_scope.AsSingleString() }
                    });

                // Act
                var first = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
                var cached = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual("legacy-secret", app.AppConfig.ClientSecret);
                Assert.AreEqual(TokenSource.IdentityProvider, first.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(TokenSource.Cache, cached.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual(first.AccessToken, cached.AccessToken);
            }
        }

        [TestMethod]
        [Description("Tests the public interfaces can be mocked")]
        public void MockConfidentialClientApplication_Users()
        {
            // Setup up a confidential client application with mocked users
            var mockApp = Substitute.For<IConfidentialClientApplication>();
            IList<IAccount> users = new List<IAccount>();

            var mockUser1 = Substitute.For<IAccount>();
            mockUser1.Username.Returns("DisplayableId_1");

            var mockUser2 = Substitute.For<IAccount>();
            mockUser2.Username.Returns("DisplayableId_2");

            users.Add(mockUser1);
            users.Add(mockUser2);
#pragma warning disable CS0618 // Type or member is obsolete
            mockApp.GetAccountsAsync().Returns(users);

            // Now call the substitute
            IEnumerable<IAccount> actualUsers = mockApp.GetAccountsAsync().Result;
#pragma warning restore CS0618 // Type or member is obsolete

            // Check the users property
            Assert.IsNotNull(actualUsers);
            Assert.AreEqual(2, actualUsers.Count());

            Assert.AreEqual("DisplayableId_1", users.First().Username);
            Assert.AreEqual("DisplayableId_2", users.Last().Username);
        }

        [TestMethod]
        public void ConstructorsTest()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithAuthority(AadAuthorityAudience.AzureAdAndPersonalMicrosoftAccount)
                .WithRedirectUri(TestConstants.RedirectUri)
                .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                .BuildConcrete();

            Assert.IsNotNull(app);
            Assert.IsNotNull(app.UserTokenCache);
            Assert.IsNotNull(app.AppTokenCache);
            Assert.AreEqual("https://login.microsoftonline.com/common/", app.Authority);
            Assert.AreEqual(TestConstants.ClientId, app.AppConfig.ClientId);
            Assert.AreEqual(TestConstants.RedirectUri, app.AppConfig.RedirectUri);
            Assert.AreEqual("https://login.microsoftonline.com/common/", app.Authority);
            Assert.IsNotNull((app.AppConfig as ApplicationConfiguration).ClientCredential);
            Assert.IsNotNull(app.AppConfig.ClientSecret);
            Assert.AreEqual(TestConstants.ClientSecret, app.AppConfig.ClientSecret);
            Assert.IsNull(app.AppConfig.ClientCredentialCertificate);

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithAuthority(new Uri(TestConstants.AuthorityGuestTenant), true)
                .WithRedirectUri(TestConstants.RedirectUri).WithClientSecret("secret")
#pragma warning restore CS0618
                .BuildConcrete();

            Assert.AreEqual(TestConstants.AuthorityGuestTenant, app.Authority);

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                      .WithAdfsAuthority(TestConstants.OnPremiseAuthority, true)
                                                      .WithRedirectUri(TestConstants.RedirectUri)
                                                      .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                      .BuildConcrete();

            Assert.AreEqual(TestConstants.OnPremiseAuthority, app.Authority);
        }

        [TestMethod]
        public void TestConstructorWithNullRedirectUri()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithAuthority(ClientApplicationBase.DefaultAuthority)
                .WithRedirectUri(null)
                .WithClientSecret("the_secret")
#pragma warning restore CS0618
                .BuildConcrete();

            Assert.AreEqual(Constants.DefaultConfidentialClientRedirectUri, app.AppConfig.RedirectUri);
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSecretNoCacheProvidedTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                Assert.IsNotNull(app.UserTokenCache);
                Assert.IsNotNull(app.AppTokenCache);

                appCacheAccess.AssertAccessCounts(1, 1);
                userCacheAccess.AssertAccessCounts(0, 0);
            }
        }        

        [TestMethod]
        [TestCategory(TestCategories.Regression)]
        [WorkItem(1365)] // https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/1365
        public async Task ClientCreds_MustFilterByTenantId_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                ConfidentialClientApplication app =
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                    ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .WithTenantId(TestConstants.Utid)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                Assert.AreEqual(TestConstants.Utid, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single().TenantId);
                string partitionKey = CacheKeyFactory.GetAppTokenCacheItemKey(TestConstants.ClientId, TestConstants.Utid, null);
                Assert.AreEqual(
                    partitionKey,
                    ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary.Keys.Single());

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .WithTenantId(TestConstants.Utid2)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                Assert.IsNotNull(app.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single(at => at.TenantId == TestConstants.Utid2));
                Assert.HasCount(2, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary);
                string partitionKey2 = CacheKeyFactory.GetAppTokenCacheItemKey(TestConstants.ClientId, TestConstants.Utid2, null);

                Assert.IsTrue(((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary.Keys.Any(k => k.Equals(partitionKey)));
                Assert.IsTrue(((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary.Keys.Any(k => k.Equals(partitionKey2)));
            }
        }

        [TestMethod]
        [TestCategory(TestCategories.Regression)]
        [WorkItem(5951)] // https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/5951
        public async Task ClientCreds_WithTenantId_MsaGuid_UsesCorrectTokenEndpoint_Async()
        {
            // Regression test: the MSA tenant GUID (9188040d-...) is a real tenant.
            // App is configured with the MSA GUID authority at app level. A request-level
            // .WithTenantId() override with a different tenant must be honored — the token
            // request must target the override tenant endpoint, not silently use the MSA GUID.
            string expectedTokenEndpoint =
                $"https://login.microsoftonline.com/{TestConstants.Utid}/oauth2/v2.0/token";

            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                var tokenHandler = new MockHttpMessageHandler
                {
                    ExpectedUrl = expectedTokenEndpoint,
                    ExpectedMethod = HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage()
                };
                httpManager.AddMockHandler(tokenHandler);

                ConfidentialClientApplication app =
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                    ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                        .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                        .WithAuthority(TestConstants.AuthorityConsumerTidTenant)
                        .WithHttpManager(httpManager)
                        .BuildConcrete();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .WithTenantId(TestConstants.Utid)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                Assert.IsNotNull(result.AccessToken);
                // The cache entry should be keyed on the override tenant, not the MSA GUID
                Assert.AreEqual(TestConstants.Utid,
                    app.AppTokenCacheInternal.Accessor.GetAllAccessTokens().Single().TenantId,
                    StringComparer.OrdinalIgnoreCase);
            }
        }

        [TestMethod]
        public async Task ClientCreds_UsesDefaultPartitionedCacheCorrectly_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                ConfidentialClientApplication app =
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                    ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var result = await app.AcquireTokenForClient(new[] { "scope1" })
                    .WithTenantId(TestConstants.Utid)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                // One tenant partition with one token
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.HasCount(1, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary);
                string partitionKey = CacheKeyFactory.GetAppTokenCacheItemKey(TestConstants.ClientId, TestConstants.Utid, null);

                Assert.IsNotNull(((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary[partitionKey]);
                Assert.HasCount(1, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary[partitionKey]);

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                result = await app.AcquireTokenForClient(new[] { "scope2" })
                    .WithTenantId(TestConstants.Utid)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                // One tenant partition with two tokens
                Assert.HasCount(2, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.HasCount(1, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary);
                Assert.IsNotNull(((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary[partitionKey]);
                Assert.HasCount(2, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary[partitionKey]);

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                result = await app.AcquireTokenForClient(new[] { "scope1" })
                    .WithTenantId(TestConstants.Utid2)
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);

                // Two tenant partitions with three tokens total
                Assert.HasCount(3, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                string partitionKey2 = CacheKeyFactory.GetAppTokenCacheItemKey(TestConstants.ClientId, TestConstants.Utid2, null);

                Assert.HasCount(2, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary);
                Assert.IsNotNull(((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary[partitionKey2]);
                Assert.HasCount(1, ((InMemoryPartitionedAppTokenCacheAccessor)app.AppTokenCacheInternal.Accessor).AccessTokenCacheDictionary[partitionKey2]);

            }
        }

        [TestMethod]
        [WorkItem(1403)] // https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/1403
        public async Task DefaultScopesForS2SAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                var handler = httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                handler.ExpectedPostData = new Dictionary<string, string>()
                {
                    // Bug 1403: Do not add reserved scopes profile, offline_access and openid to Confidential Client request
                    { "scope", TestConstants.s_scope.AsSingleString() }
                };

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .WithTenantId(TestConstants.Utid)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSecretTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.AreEqual("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens());

                appCacheAccess.AssertAccessCounts(1, 1);
                userCacheAccess.AssertAccessCounts(0, 0);

                // call AcquireTokenForClientAsync again to get result back from the cache
                result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.AreEqual("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens());

                appCacheAccess.AssertAccessCounts(2, 1);
                userCacheAccess.AssertAccessCounts(0, 0);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingAdfsAsync()
        {
            using (var httpManager = new MockHttpManager())
            {

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(TestConstants.OnPremiseAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();
                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                httpManager.AddMockHandler(
                new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Get,
                    ExpectedUrl = "https://fs.contoso.com/.well-known/webfinger",
                    ExpectedQueryParams = new Dictionary<string, string>
                    {
                                            {"resource", "https://fs.contoso.com"},
                                            {"rel", "http://schemas.microsoft.com/rel/trusted-realm"}
                    },
                    ResponseMessage = MockHelpers.CreateSuccessWebFingerResponseMessage("https://fs.contoso.com")
                });

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync().ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());
                appCacheAccess.AssertAccessCounts(1, 1);
                userCacheAccess.AssertAccessCounts(0, 0);

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens()); // no refresh tokens are returned

                // call AcquireTokenForClientAsync again to get result back from the cache
                result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync().ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens()); // no refresh tokens are returned
                appCacheAccess.AssertAccessCounts(2, 1);
                userCacheAccess.AssertAccessCounts(0, 0);

            }
        }

        [TestMethod]
        public async Task ClientCreds_And_AAD_LogRequestUri_OnServerError_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .WithExtraQueryParameters(TestConstants.ExtraQueryParametersNoAffectOnCacheKeys)
                                                              .BuildConcrete();
                var appCacheAccess = cca.AppTokenCache.RecordAccess();
                var userCacheAccess = cca.UserTokenCache.RecordAccess();

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddResiliencyMessageMockHandler(HttpMethod.Post, HttpStatusCode.InternalServerError, retryAfter: 0);

                // Acquire Token
                var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(
                    () => cca.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync())
                    .ConfigureAwait(false);

                //Assert
                Assert.AreEqual(MsalError.ServiceNotAvailable, ex.ErrorCode);
                Assert.Contains(ClientApplicationBase.DefaultAuthority + "oauth2/v2.0/token", ex.Message);
            }
        }

        [TestMethod]
        public async Task ClientCreds_FailedRequest_CarriesFailureMetadata_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddMockHandler(new MockHttpMessageHandler
                {
                    ExpectedMethod = HttpMethod.Post,
                    ResponseMessage = MockHelpers.CreateInvalidClientResponseMessage()
                });

                // Act
                var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(
                    () => cca.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync())
                    .ConfigureAwait(false);

                // Assert - the failed attempt still surfaces metadata on the exception. The token endpoint
                // was resolved; RegionDetails is populated with RegionOutcome.None (no region configured),
                // consistent with the success path.
                Assert.IsNotNull(ex.AuthenticationResultMetadata);
                Assert.IsNotNull(ex.AuthenticationResultMetadata.TokenEndpoint);
                Assert.IsNotNull(ex.AuthenticationResultMetadata.RegionDetails);
                Assert.AreEqual(Microsoft.Identity.Client.Region.RegionOutcome.None, ex.AuthenticationResultMetadata.RegionDetails!.RegionOutcome);
            }
        }

        [TestMethod]
        public async Task ClientCreds_And_ADFS_LogRequestUri_OnServerError_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(TestConstants.OnPremiseAuthority), false)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .WithExtraQueryParameters(TestConstants.ExtraQueryParametersNoAffectOnCacheKeys)
                                                              .BuildConcrete();
                var appCacheAccess = cca.AppTokenCache.RecordAccess();
                var userCacheAccess = cca.UserTokenCache.RecordAccess();

                httpManager.AddResiliencyMessageMockHandler(HttpMethod.Post, HttpStatusCode.InternalServerError, retryAfter: 0);

                // Acquire Token
                var ex = await AssertException.TaskThrowsAsync<MsalServiceException>(
                    () => cca.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync())
                    .ConfigureAwait(false);

                //Assert
                Assert.AreEqual(MsalError.ServiceNotAvailable, ex.ErrorCode);
                Assert.Contains(TestConstants.OnPremiseAuthority + "oauth2/token", ex.Message);
            }
        }

        private enum CredentialType
        {
            Certificate,
            CertificateAndClaims,
            SignedAssertion,
            SignedAssertionDelegate,
            SignedAssertionAsyncDelegate,
            SignedAssertionWithAssertionRequestOptionsAsyncDelegate,

        }

        private (ConfidentialClientApplication app, MockHttpMessageHandler handler) CreateConfidentialClient(
            MockHttpManager httpManager,
            X509Certificate2 cert,
            CredentialType credentialType = CredentialType.Certificate,
            bool withClientCapability = false)
        {
            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                              .WithRedirectUri(TestConstants.RedirectUri)
                              .WithHttpManager(httpManager);

            if (withClientCapability)
            { 
                builder.WithClientCapabilities(TestConstants.s_clientCapabilities);
            }

            ConfidentialClientApplication app;

            switch (credentialType)
            {
                case CredentialType.CertificateAndClaims:
#pragma warning disable CS0618 // Type or member is obsolete
                    builder = builder.WithClientClaims(cert, TestConstants.s_clientAssertionClaims);
#pragma warning restore CS0618 // Type or member is obsolete
                    app = builder.BuildConcrete();
                    Assert.AreEqual(cert, app.Certificate);
                    break;
                case CredentialType.SignedAssertion:
#pragma warning disable CS0618 // Type or member is soft obsolete
                    builder = builder.WithClientAssertion(TestConstants.DefaultClientAssertion);
#pragma warning restore CS0618 // Type or member is soft obsolete
                    app = builder.BuildConcrete();
                    Assert.IsNull(app.Certificate);
                    break;
                case CredentialType.SignedAssertionDelegate:
                    builder = builder.WithClientAssertion(() => { return TestConstants.DefaultClientAssertion; });
                    app = builder.BuildConcrete();
                    Assert.IsNull(app.Certificate);
                    break;
                case CredentialType.SignedAssertionAsyncDelegate:
                    builder = builder.WithClientAssertion(async (CancellationToken _) => await Task.FromResult(TestConstants.DefaultClientAssertion).ConfigureAwait(false));
                    app = builder.BuildConcrete();
                    Assert.IsNull(app.Certificate);
                    break;
                case CredentialType.SignedAssertionWithAssertionRequestOptionsAsyncDelegate:
                    {
                        bool localWithClientCapability = withClientCapability;

                        builder = builder.WithClientAssertion((options) =>
                        {
                            // Basic checks
                            Assert.IsNotNull(options.ClientID);
                            Assert.IsNotNull(options.TokenEndpoint);

                            // Conditionally check ClientCapabilities
                            if (localWithClientCapability)
                            {
                                Assert.IsNotNull(options.ClientCapabilities, "Expected ClientCapabilities to be set.");
                                CollectionAssert.AreEqual(
                                    TestConstants.s_clientCapabilities,
                                    options.ClientCapabilities.ToList(),
                                    "ClientCapabilities should match what was configured."
                                );
                            }
                            else
                            {
                                Assert.IsNull(options.ClientCapabilities, "ClientCapabilities should not be set if not requested.");
                            }

                            return Task.FromResult(TestConstants.DefaultClientAssertion);
                        });

                        app = builder.BuildConcrete();
                        Assert.IsNull(app.Certificate);

                        break;
                    }
                case CredentialType.Certificate:
                    builder = builder.WithCertificate(cert);
                    app = builder.BuildConcrete();
                    Assert.AreEqual(cert, app.Certificate);
                    break;
                default:
                    throw new NotImplementedException();
            }

            MockHttpMessageHandler handler = httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

            return (app, handler);
        }

        [TestMethod]
        public async Task ConfidentialClientUsingCertificateTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                var cert = new X509Certificate2(ResourceHelper.GetTestResourceRelativePath("valid.crtfile"));
                var (app, _) = CreateConfidentialClient(httpManager, cert);
                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());
                appCacheAccess.AssertAccessCounts(1, 1);
                userCacheAccess.AssertAccessCounts(0, 0);

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens()); // no RTs are returned
            }
        }

        [TestMethod]
        public async Task ClientCreds_And_Obo_DoNotAllow_EmptyScopes_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var cca = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithClientSecret("secret")
#pragma warning restore CS0618
                    .Build();

                // OBO
                var ex = await AssertException.TaskThrowsAsync<MsalClientException>(
                    () => cca.AcquireTokenOnBehalfOf(null, new UserAssertion("assertion", "assertiontype")).ExecuteAsync())
                    .ConfigureAwait(false);

                Assert.AreEqual(MsalError.ScopesRequired, ex.ErrorCode);

                // Client Creds
                ex = await AssertException.TaskThrowsAsync<MsalClientException>(
                    () => cca.AcquireTokenForClient(null).ExecuteAsync())
                    .ConfigureAwait(false);

                Assert.AreEqual(MsalError.ScopesRequired, ex.ErrorCode);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingClientAssertionClaimsTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                var cert = new X509Certificate2(ResourceHelper.GetTestResourceRelativePath("valid.crtfile"));
                (ConfidentialClientApplication App, MockHttpMessageHandler Handler) setup = CreateConfidentialClient(httpManager, cert, CredentialType.CertificateAndClaims);
                var app = setup.App;
                var tokenHttpHandler = setup.Handler;

                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());
                appCacheAccess.AssertAccessCounts(1, 1);
                userCacheAccess.AssertAccessCounts(0, 0);

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens()); // no RTs are returned

                var actualAssertion = tokenHttpHandler.ActualRequestPostData["client_assertion"];

                // assert client credential

                var handler = new JwtSecurityTokenHandler();
                var jsonToken = handler.ReadJwtToken(actualAssertion);
                var claims = jsonToken.Claims;
                //checked if additional claim is in signed assertion
                var audclaim = TestConstants.s_clientAssertionClaims.FirstOrDefault(x => x.Key == "aud");
                var validClaim = claims.FirstOrDefault(x => x.Type == audclaim.Key && x.Value == audclaim.Value);
                Assert.IsNotNull(validClaim);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSignedClientAssertionTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                var cert = new X509Certificate2(ResourceHelper.GetTestResourceRelativePath("valid.crtfile"));
                (ConfidentialClientApplication App, MockHttpMessageHandler Handler) setup
                    = CreateConfidentialClient(httpManager, cert, CredentialType.SignedAssertion);
                var app = setup.App;

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens()); // no RTs are returned

                // assert client credential

                Assert.IsTrue((app.AppConfig as ApplicationConfiguration).ClientCredential is SignedAssertionClientCredential);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSignedClientAssertion_SyncDelegateTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                (ConfidentialClientApplication App, MockHttpMessageHandler Handler) setup =
                    CreateConfidentialClient(httpManager, null, CredentialType.SignedAssertionDelegate);

                var app = setup.App;

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens()); // no RTs are returned

                // assert client credential
                Assert.AreEqual(
                                    TestConstants.DefaultClientAssertion,
                                    setup.Handler.ActualRequestPostData["client_assertion"]);

                Assert.AreEqual(
                    "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    setup.Handler.ActualRequestPostData["client_assertion_type"]);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSignedClientAssertion_AsyncDelegateTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                (ConfidentialClientApplication App, MockHttpMessageHandler Handler) setup =
                    CreateConfidentialClient(httpManager, null, CredentialType.SignedAssertionAsyncDelegate);

                var result = await setup.App.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                Assert.AreEqual(
                    TestConstants.DefaultClientAssertion,
                    setup.Handler.ActualRequestPostData["client_assertion"]);

                Assert.AreEqual(
                    "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    setup.Handler.ActualRequestPostData["client_assertion_type"]);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSignedClientAssertion_AsyncDelegateWithRequestOptionsTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                (ConfidentialClientApplication App, MockHttpMessageHandler Handler) setup =
                    CreateConfidentialClient(httpManager, null, CredentialType.SignedAssertionWithAssertionRequestOptionsAsyncDelegate);

                var result = await setup.App.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                Assert.AreEqual(
                    TestConstants.DefaultClientAssertion,
                    setup.Handler.ActualRequestPostData["client_assertion"]);

                Assert.AreEqual(
                    "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    setup.Handler.ActualRequestPostData["client_assertion_type"]);
            }
        }

        [TestMethod]
        public async Task SignedAssertionWithClientCapabilitiesTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                (ConfidentialClientApplication App, MockHttpMessageHandler Handler) setup =
                    CreateConfidentialClient(httpManager, 
                    null, 
                    CredentialType.SignedAssertionWithAssertionRequestOptionsAsyncDelegate,
                    true);

                var result = await setup.App.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.IsNotNull("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());

                Assert.AreEqual(
                    TestConstants.DefaultClientAssertion,
                    setup.Handler.ActualRequestPostData["client_assertion"]);

                Assert.AreEqual(
                    "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    setup.Handler.ActualRequestPostData["client_assertion_type"]);
            }
        }

        [TestMethod]
        public async Task ConfidentialClientUsingSignedClientAssertion_AsyncDelegate_CancellationTestAsync()
        {
            CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();

            var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                        .WithClientAssertion(
                        async ct =>
                        {
                            // make sure that the cancellation token given to AcquireToken method
                            // is propagated to here
                            cancellationTokenSource.Cancel();
                            ct.ThrowIfCancellationRequested();
                            return await Task.FromResult(TestConstants.DefaultClientAssertion)
                            .ConfigureAwait(false);
                        });

            var app = builder.BuildConcrete();
            Assert.IsNull(app.Certificate);

            await AssertException.TaskThrowsAsync<OperationCanceledException>(
                () => app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                .ExecuteAsync(cancellationTokenSource.Token)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task AcquireToken_WhenCallerCancels_LogsInfoAndNotErrorAsync()
        {
            // Arrange
            var logs = new List<(LogLevel Level, string Message)>();
            using var cts = new CancellationTokenSource();

            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientAssertion(
                    async ct =>
                    {
                        // the caller cancels while the token acquisition is in progress
                        cts.Cancel();
                        ct.ThrowIfCancellationRequested();
                        return await Task.FromResult(TestConstants.DefaultClientAssertion).ConfigureAwait(false);
                    })
                .WithInstanceDiscovery(false)
                .WithLogging(
                    (level, message, _) =>
                    {
                        lock (logs)
                        {
                            logs.Add((level, message));
                        }
                    },
                    LogLevel.Info)
                .BuildConcrete();

            // Act
            await AssertException.TaskThrowsAsync<OperationCanceledException>(
                () => app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .ExecuteAsync(cts.Token)).ConfigureAwait(false);

            // Assert
            // Note: the default /common authority logs an unrelated Error for client credentials,
            // so look specifically for the exception being logged at Error level.
            lock (logs)
            {
                Assert.IsFalse(
                    logs.Any(l => l.Level == LogLevel.Error && l.Message.Contains(nameof(OperationCanceledException))),
                    "A cancellation requested by the caller should not be logged as an error.");
                Assert.IsTrue(
                    logs.Any(l => l.Level == LogLevel.Info && l.Message.Contains("Token acquisition was canceled.")),
                    "A cancellation requested by the caller should be logged at Info level.");
            }
        }

        [TestMethod]
        public async Task AcquireToken_WhenCancellationNotRequestedByCaller_StillLogsErrorAsync()
        {
            // Arrange
            var logs = new List<(LogLevel Level, string Message)>();
            using var cts = new CancellationTokenSource();

            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientAssertion(
                    async ct =>
                    {
                        await Task.Yield();

                        // an OperationCanceledException that the caller did NOT request
                        // (e.g. an internal timeout) must still be treated as a failure
                        if (!ct.IsCancellationRequested)
                        {
                            throw new OperationCanceledException("Canceled by something other than the caller.");
                        }

                        return TestConstants.DefaultClientAssertion;
                    })
                .WithInstanceDiscovery(false)
                .WithLogging(
                    (level, message, _) =>
                    {
                        lock (logs)
                        {
                            logs.Add((level, message));
                        }
                    },
                    LogLevel.Info)
                .BuildConcrete();

            // Act
            await AssertException.TaskThrowsAsync<OperationCanceledException>(
                () => app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .ExecuteAsync(cts.Token)).ConfigureAwait(false);

            // Assert
            lock (logs)
            {
                Assert.IsTrue(
                    logs.Any(l => l.Level == LogLevel.Error && l.Message.Contains(nameof(OperationCanceledException))),
                    "A cancellation that was not requested by the caller should still be logged as an error.");
                Assert.IsFalse(
                    logs.Any(l => l.Message.Contains("Token acquisition was canceled.")),
                    "The Info-level cancellation message should only be used when the caller requested cancellation.");
            }
        }

        [TestMethod]
        public async Task SignedAssertionWithSingleClientCapabilityTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // 1. Instance discovery
                httpManager.AddInstanceDiscoveryMockHandler();

                // 2. Mock the token endpoint response
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                var builder = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithClientCapabilities(new[] { "cp1" }) // Single capability
                    .WithClientAssertion((options) =>
                    {
                        // Assert - only one capability
                        Assert.IsNotNull(options.ClientCapabilities);
                        CollectionAssert.AreEquivalent(
                            new[] { "cp1" },
                            options.ClientCapabilities.ToList());

                        return Task.FromResult(TestConstants.DefaultClientAssertion);
                    });

                var app = builder.BuildConcrete();

                // Act - calls the token endpoint
                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray())
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Basic validations
                Assert.IsNotNull(result);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());
            }
        }

        [TestMethod]
        public void Constructor_NullDelegate_ThrowsArgumentNullException()
        {
            // Arrange 
            Func<AssertionRequestOptions, CancellationToken, Task<ClientSignedAssertion>> nullDelegate = null;

            // Act &  Assert
            Assert.Throws<ArgumentNullException>(() =>
                new ClientAssertionDelegateCredential(nullDelegate));
        }

        [TestMethod]
        [DataRow(false)] // bearer (no cert)
        [DataRow(true)]  // PoP (with cert)
        public void Constructor_ValidDelegate_DoesNotThrow(bool withCert)
        {
            // Arrange
            X509Certificate2 cert = withCert ? CertHelper.GetOrCreateTestCert() : null;

            Func<AssertionRequestOptions, CancellationToken, Task<ClientSignedAssertion>> validDelegate =
                (options, ct) => Task.FromResult(new ClientSignedAssertion
                {
                    Assertion = "fake_assertion",
                    TokenBindingCertificate = cert
                });

            // Act
            var credential = new ClientAssertionDelegateCredential(validDelegate);

            // Assert
            Assert.IsNotNull(credential);
        }

        [TestMethod]
        public async Task AcquireTokenForClient_EmptyAssertion_ThrowsArgumentExceptionAsync()
        {
            // Build a CCA whose assertion‑delegate returns NO JWT (error case)
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                        .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                        .WithClientAssertion(
                            (opts, ct) => Task.FromResult(new ClientSignedAssertion
                            {
                                Assertion = string.Empty,          // <-- invalid: must be non‑empty
                                TokenBindingCertificate = null     // no cert => jwt-bearer
                            }))
                        .BuildConcrete();

            // Act & Assert – the first token request will execute the delegate
            // and should surface ArgumentException from the credential layer.
            await AssertException.TaskThrowsAsync<MsalClientException>(() =>
                cca.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync())
                    .ConfigureAwait(false);            
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlNoRedirectUriTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithLoginHint(TestConstants.DisplayableId)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(uri);
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);
                ValidateCommonQueryParams(qp);
                CollectionAssert.AreEquivalent(
                    "offline_access openid profile r1/scope1 r1/scope2".Split(' '),
                    qp["scope"].Split(' '));
            }
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrl_IgnoreLoginHint_UseCcsRoutingHint_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                ConfidentialClientApplication app = CreateCca(httpManager);

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithLoginHint(TestConstants.DisplayableId)
                    .WithCcsRoutingHint("oid", "tid")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                AssertCcsHint(uri, "oid:oid@tid");
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);
                ValidateCommonQueryParams(qp);
            }
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrl_UseCcsRoutingHint_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                ConfidentialClientApplication app = CreateCca(httpManager);

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithCcsRoutingHint("oid", "tid")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                AssertCcsHint(uri, "oid:oid@tid");
            }
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrl_WithLoginHint_UseLoginHintForCcsRoutingHint_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                ConfidentialClientApplication app = CreateCca(httpManager);

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithLoginHint(TestConstants.DisplayableId)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                AssertCcsHint(uri, $"upn:{TestConstants.DisplayableId}");
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);
                ValidateCommonQueryParams(qp);
            }
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrl_NoHint_NoCcsRoutingHint_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                ConfidentialClientApplication app = CreateCca(httpManager);

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(uri);
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);
                Assert.IsFalse(qp.ContainsKey(Constants.CcsRoutingHintHeader));
            }
        }

        [TestMethod]
        public void GetAuthorizationRequestUrl_WithConsumerInCreate_ReturnsConsumers()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                ConfidentialClientApplicationOptions applicationOptions;
                applicationOptions = new ConfidentialClientApplicationOptions();
                applicationOptions.ClientId = "fakeId";
                applicationOptions.RedirectUri = "https://example.com";
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                applicationOptions.ClientSecret = "rwerewrwe";
#pragma warning restore CS0618

                var confidentialClientApplicationBuilder =
                    ConfidentialClientApplicationBuilder
                        .CreateWithApplicationOptions(applicationOptions)
                        .WithHttpManager(httpManager);

                var confidentialClientApplication = confidentialClientApplicationBuilder.Build();

#pragma warning disable CS0618 // Type or member is obsolete
                Uri authorizationRequestUrl = confidentialClientApplication
                    .GetAuthorizationRequestUrl(new List<string> { "" })
                    .WithAuthority(AzureCloudInstance.AzurePublic, Constants.Consumers)
                    .ExecuteAsync()
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();
#pragma warning restore CS0618 // Type or member is obsolete

                Assert.StartsWith(Constants.Consumers, authorizationRequestUrl.Segments[1]);
            }
        }

        [TestMethod]
        public async Task DoNotUseNullCcsRoutingHint_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                ConfidentialClientApplication app = CreateCca(httpManager);

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithCcsRoutingHint("", "")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                AssertCcsHint(uri, "");
            }
        }

        private static void AssertCcsHint(Uri uri, string ccsHint)
        {
            Assert.IsNotNull(uri);
            Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);

            if (!string.IsNullOrEmpty(ccsHint))
            {
                Assert.IsTrue(qp.ContainsKey(Constants.CcsRoutingHintHeader));
                Assert.AreEqual(ccsHint, qp[Constants.CcsRoutingHintHeader]);
            }
            else
            {
                Assert.IsFalse(qp.ContainsKey(Constants.CcsRoutingHintHeader));
            }
        }

        private static ConfidentialClientApplication CreateCca(MockHttpManager httpManager)
        {
            httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                          .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                          .WithRedirectUri(TestConstants.RedirectUri)
                                                          .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                          .WithHttpManager(httpManager)
                                                          .BuildConcrete();
            return app;
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlWithPKCETestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithLoginHint(TestConstants.DisplayableId)
                    .WithPkce(out string codeVerifier)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(uri);
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);
                ValidateCommonQueryParams(qp);
                CollectionAssert.AreEquivalent(
                    "offline_access openid profile r1/scope1 r1/scope2".Split(' '),
                    qp["scope"].Split(' '));

                httpManager.AddInstanceDiscoveryMockHandler();
                var handler = httpManager.AddSuccessTokenResponseMockHandlerForPost();
                handler.ExpectedPostData = new Dictionary<string, string>()
                {
                    //Ensure that the code verifier is sent along with the auth code request
                    { "code_verifier", codeVerifier }
                };

                //Ensure that the code verifier returned matches the codeChallenge returned in the URL
                var codeChallenge = TestCommon.CreateDefaultServiceBundle().PlatformProxy.CryptographyManager.CreateBase64UrlEncodedSha256Hash(codeVerifier);
                Assert.AreEqual(codeChallenge, qp[OAuth2Parameter.CodeChallenge]);

                await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                    .WithPkceCodeVerifier(codeVerifier)
                    .ExecuteAsync()
                    .ConfigureAwait(false);
            }
        }

        [TestMethod]
        // regression test for https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/4140
        public async Task IdTokenHasNoOid_ADALSerialization_Async()
        {
            // Arrange
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler("https://login.windows-ppe.net/98ecb0ef-bb8d-4216-b45a-70df950dc6e3/");

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority("https://login.windows-ppe.net/98ecb0ef-bb8d-4216-b45a-70df950dc6e3/")
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .Build();

                byte[] tokenCacheInAdalFormat = null;
                app.UserTokenCache.SetAfterAccess(
                    (args) =>
                    {
                        if (args.HasStateChanged)
                        {
                            tokenCacheInAdalFormat = args.TokenCache.SerializeAdalV3();
                        };
                    });

                var handler = httpManager.AddMockHandler(
                       new MockHttpMessageHandler()
                       {
                           ExpectedMethod = HttpMethod.Post,
                           ResponseMessage = MockHelpers.CreateSuccessResponseMessage(MockHelpers.GetTokenResponseWithNoOidClaim())
                       });
                

                // Act
                var result = await app.AcquireTokenByAuthorizationCode(new[] { "https://management.core.windows.net//.default" }, "code")                    
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert
                Assert.IsNotNull(tokenCacheInAdalFormat);

                Assert.AreEqual("AujLDQp5yRMRcGpPcDBft9Nb5uFSKYxDZq65-ebfHls", result.UniqueId);
                Assert.AreEqual("AujLDQp5yRMRcGpPcDBft9Nb5uFSKYxDZq65-ebfHls", result.ClaimsPrincipal.FindFirst("sub").Value);
                Assert.IsNull(result.ClaimsPrincipal.FindFirst("oid"));
            }
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task AcquireTokenByAuthorizationCode_IgnoresRegion_Async(bool autodetectRegion)
        {
            using (var httpManager = new MockHttpManager())
            {
                // MSAL should not auto-detect, but if it does, this test should fail because a call to IMDS is configured
                string region = autodetectRegion ? ConfidentialClientApplication.AttemptRegionDiscovery : TestConstants.Region;

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithAzureRegion(region)
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddSuccessTokenResponseMockHandlerForPost();

                var result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
                Assert.AreEqual("https://login.microsoftonline.com/common/oauth2/v2.0/token", result.AuthenticationResultMetadata.TokenEndpoint);
            }
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlDuplicateParamsTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                try
                {
                    var uri = await app
                        .GetAuthorizationRequestUrl(TestConstants.s_scope)
                        .WithLoginHint(TestConstants.DisplayableId)
                        .WithExtraQueryParameters(new Dictionary<string, (string value, bool includeInCacheKey)> { { "login_hint", ("some@value.com", false) } })
                        .ExecuteAsync(CancellationToken.None)
                        .ConfigureAwait(false);

                    Assert.Fail("MSALException should be thrown here");
                }
                catch (MsalException exc)
                {
                    string expectedError = string.Format(CultureInfo.InvariantCulture,
                        MsalErrorMessage.DuplicateQueryParameterTemplate,
                        TestConstants.LoginHintParam);
                    Assert.AreEqual(MsalError.DuplicateQueryParameterError, exc.ErrorCode);
                    Assert.AreEqual(expectedError, exc.Message);
                }
                catch (Exception ex)
                {
                    Assert.Fail("Wrong type of exception thrown: " + ex);
                }
            }
        }

        [TestMethod]
        public void GetAuthorizationRequestUrlCustomRedirectUriTest()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();
                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                const string CustomRedirectUri = "custom://redirect-uri";
#pragma warning disable CS0618 // Type or member is obsolete
                Task<Uri> task = app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithRedirectUri(CustomRedirectUri)
                    .WithLoginHint(TestConstants.DisplayableId)
                    .WithExtraQueryParameters("extra=qp")
                    .WithExtraScopesToConsent(TestConstants.s_scopeForAnotherResource)
                    .WithAuthority(TestConstants.AuthorityGuestTenant)
                    .ExecuteAsync(CancellationToken.None);
#pragma warning restore CS0618 // Type or member is obsolete

                var uri = task.Result;
                Assert.IsNotNull(uri);
                appCacheAccess.AssertAccessCounts(0, 0);
                userCacheAccess.AssertAccessCounts(0, 0);

                Assert.IsTrue(
                    uri.AbsoluteUri.StartsWith(TestConstants.AuthorityGuestTenant, StringComparison.CurrentCulture));
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);
                ValidateCommonQueryParams(qp, CustomRedirectUri);
                CollectionAssert.AreEquivalent(
                    "offline_access openid profile r1/scope1 r1/scope2 r2/scope1 r2/scope2".Split(' '),
                    qp["scope"].Split(' '));
                Assert.IsFalse(qp.ContainsKey("client_secret"));
                Assert.AreEqual("qp", qp["extra"]);
            }
        }

        private static void ValidateCommonQueryParams(
            Dictionary<string, string> qp,
            string redirectUri = TestConstants.RedirectUri)
        {
            Assert.IsNotNull(qp);

            Assert.IsTrue(qp.ContainsKey("client-request-id"));
            Assert.AreEqual(TestConstants.ClientId, qp["client_id"]);
            Assert.AreEqual("code", qp["response_type"]);
            Assert.AreEqual(redirectUri, qp["redirect_uri"]);
            Assert.AreEqual(TestConstants.DisplayableId, qp["login_hint"]);
            Assert.AreEqual(Prompt.SelectAccount.PromptValue, qp["prompt"]);
            Assert.AreEqual(TestCommon.CreateDefaultServiceBundle().PlatformProxy.GetProductName(), qp["x-client-sku"]);
            Assert.IsFalse(string.IsNullOrEmpty(qp["x-client-ver"]));
            Assert.IsFalse(qp.ContainsKey("x-client-os"));
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlValidateDefaultPromptTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(uri);
                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);

                Assert.IsTrue(qp.ContainsKey(TestConstants.PromptParam));
                Assert.AreEqual(Prompt.SelectAccount.PromptValue, qp[TestConstants.PromptParam]);
            }
        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlValidatePromptSelectAccountTestAsync()
        {
            Dictionary<string, string> qp = await GetAuthorizationRequestUrlQueryParamsWithPromptAsync(Prompt.SelectAccount).ConfigureAwait(false);

            Assert.IsTrue(qp.ContainsKey(TestConstants.PromptParam));
            Assert.AreEqual(Prompt.SelectAccount.PromptValue, qp[TestConstants.PromptParam]);

        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlValidateNoPromptTestAsync()
        {
            Dictionary<string, string> qp = await GetAuthorizationRequestUrlQueryParamsWithPromptAsync(Prompt.NoPrompt).ConfigureAwait(false);

            Assert.IsFalse(qp.ContainsKey(TestConstants.PromptParam));

        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlValidatePromptNotSpecifiedTestAsync()
        {
            Dictionary<string, string> qp = await GetAuthorizationRequestUrlQueryParamsWithPromptAsync(Prompt.NotSpecified).ConfigureAwait(false);

            Assert.IsTrue(qp.ContainsKey(TestConstants.PromptParam));
            Assert.AreEqual(Prompt.SelectAccount.PromptValue, qp[TestConstants.PromptParam]);

        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlValidatePromptCreateTestAsync()
        {
            Dictionary<string, string> qp = await GetAuthorizationRequestUrlQueryParamsWithPromptAsync(Prompt.Create).ConfigureAwait(false);

            Assert.IsTrue(qp.ContainsKey(TestConstants.PromptParam));
            Assert.AreEqual(Prompt.Create.PromptValue, qp[TestConstants.PromptParam]);

        }

        [TestMethod]
        public async Task GetAuthorizationRequestUrlValidatePromptForceLoginTestAsync()
        {
            Dictionary<string, string> qp = await GetAuthorizationRequestUrlQueryParamsWithPromptAsync(Prompt.ForceLogin).ConfigureAwait(false);

            Assert.IsTrue(qp.ContainsKey(TestConstants.PromptParam));
            Assert.AreEqual(Prompt.ForceLogin.PromptValue, qp[TestConstants.PromptParam]);

        }

        private async Task<Dictionary<string, string>> GetAuthorizationRequestUrlQueryParamsWithPromptAsync(Prompt prompt)
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                var uri = await app
                    .GetAuthorizationRequestUrl(TestConstants.s_scope)
                    .WithPrompt(prompt)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Dictionary<string, string> qp = CoreHelpers.ParseKeyValueList(uri.Query.Substring(1), '&', true, null);

                return qp;
            }
        }

        [TestMethod]
        public async Task HttpRequestExceptionIsNotSuppressedAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                // add mock response bigger than 1MB for HTTP Client
                httpManager.AddFailingRequest(new InvalidOperationException());

                await AssertException.TaskThrowsAsync<InvalidOperationException>(
                    () => app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None)).ConfigureAwait(false);
            }
        }

        [TestMethod]
        public async Task ForceRefreshParameterFalseTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithAuthority(new Uri(TestConstants.AuthorityTestTenant), true)
                    .WithRedirectUri(TestConstants.RedirectUri)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                TokenCacheHelper.PopulateCache(app.AppTokenCacheInternal.Accessor);

                // Don't add mock to fail in case of network call
                // If there's a network call by mistake, then there won't be a proper number
                // of mock web request/response objects in the queue and we'll fail.

                var result = await app
                    .AcquireTokenForClient(TestConstants.s_scope)
                    .WithForceRefresh(false)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                var accessTokens = app.AppTokenCacheInternal.Accessor.GetAllAccessTokens();
                var accessTokenInCache = accessTokens
                                         .Where(item => ScopeHelper.ScopeContains(item.ScopeSet, TestConstants.s_scope))
                                         .ToList().FirstOrDefault();

                Assert.AreEqual(accessTokenInCache.Secret, result.AccessToken);
            }
        }

        [TestMethod]
        public async Task ForceRefreshParameterTrueTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithAuthority(new Uri(TestConstants.AuthorityTestTenant), true)
                    .WithRedirectUri(TestConstants.RedirectUri)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                TokenCacheHelper.PopulateCache(app.AppTokenCacheInternal.Accessor);

                // add mock response for successful token retrieval
                const string TokenRetrievedFromNetCall = "token retrieved from network call";
                httpManager.AddMockHandler(
                    new MockHttpMessageHandler
                    {
                        ExpectedMethod = HttpMethod.Post,
                        ResponseMessage =
                            MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage(TokenRetrievedFromNetCall)
                    });

                var result = await app
                    .AcquireTokenForClient(TestConstants.s_scope)
                    .WithForceRefresh(true)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.AreEqual(TokenRetrievedFromNetCall, result.AccessToken);

                // make sure token in Cache was updated
                var accessTokens = app.AppTokenCacheInternal.Accessor.GetAllAccessTokens();
                var accessTokenInCache = accessTokens
                                         .Where(item => ScopeHelper.ScopeContains(item.ScopeSet, TestConstants.s_scope))
                                         .ToList().FirstOrDefault();

                Assert.AreEqual(TokenRetrievedFromNetCall, accessTokenInCache.Secret);
            }
        }

        [TestMethod]
        [Ignore] // This B2C scenario needs some rethinking
        public async Task AuthorizationCodeRequestTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithAuthority(new Uri("https://" + TestConstants.ProductionPrefNetworkEnvironment + "/tfp/home/policy"), true)
                    .WithRedirectUri(TestConstants.RedirectUri)
                    .WithClientSecret("secret")
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                app.UserTokenCache.SetBeforeAccess(BeforeCacheAccess);
                app.UserTokenCache.SetAfterAccess(AfterCacheAccess);

                httpManager.AddSuccessTokenResponseMockHandlerForPost("https://" + TestConstants.ProductionPrefNetworkEnvironment + "/tfp/home/policy/");

                var result = await app
                    .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "some-code")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(result);
                Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                          .WithAuthority(new Uri("https://" + TestConstants.ProductionPrefNetworkEnvironment + "/tfp/home/policy"), true)
                                                          .WithRedirectUri(TestConstants.RedirectUri)
                                                          .WithClientSecret("secret")
#pragma warning restore CS0618
                                                          .WithHttpManager(httpManager)
                                                          .BuildConcrete();

                app.UserTokenCache.SetBeforeAccess(BeforeCacheAccess);
                app.UserTokenCache.SetAfterAccess(AfterCacheAccess);

                IEnumerable<IAccount> users = await app.GetAccountsAsync().ConfigureAwait(false);
                Assert.AreEqual(1, users.Count());
            }
        }

        [TestMethod]
        public async Task GetAuthCode_HybridSpa_Async()
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithRedirectUri(TestConstants.RedirectUri)
                .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                .WithHttpManager(httpManager)
                .BuildConcrete();

                string expectedSpaCode = "my_spa_code";
                httpManager.AddInstanceDiscoveryMockHandler();
                var handler = httpManager.AddSuccessTokenResponseMockHandlerForPost(
                responseMessage: MockHelpers.CreateSuccessResponseMessage(MockHelpers.GetHybridSpaTokenResponse(expectedSpaCode)));

                var result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                .WithSpaAuthorizationCode(true)
                .ExecuteAsync()
                .ConfigureAwait(false);

                Assert.AreEqual(expectedSpaCode, result.SpaAuthCode);
                Assert.IsFalse(result.AdditionalResponseParameters.ContainsKey("spa_accountid"));
                Assert.AreEqual("1", handler.ActualRequestPostData["return_spa_code"]);

                handler = httpManager.AddSuccessTokenResponseMockHandlerForPost(
                responseMessage: MockHelpers.CreateSuccessResponseMessage(MockHelpers.GetHybridSpaTokenResponse(expectedSpaCode)));

                result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                .WithSpaAuthorizationCode()
                .ExecuteAsync()
                .ConfigureAwait(false);

                Assert.AreEqual(expectedSpaCode, result.SpaAuthCode);
                Assert.AreEqual("1", handler.ActualRequestPostData["return_spa_code"]);

                handler = httpManager.AddSuccessTokenResponseMockHandlerForPost(
                responseMessage: MockHelpers.CreateSuccessResponseMessage(MockHelpers.GetHybridSpaTokenResponse(null)));

                result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                .WithSpaAuthorizationCode(false)
                .ExecuteAsync()
                .ConfigureAwait(false);

                Assert.IsTrue(string.IsNullOrEmpty(result.SpaAuthCode));

            }
        }

        [TestMethod]
        public async Task BridgedHybridSpa_Async()
        {
            var wamAccountId = "wam_account_id_1234";

            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                httpManager.AddInstanceDiscoveryMockHandler();
                var handler = httpManager.AddSuccessTokenResponseMockHandlerForPost(
                    responseMessage: MockHelpers.CreateSuccessResponseMessage(MockHelpers.GetBridgedHybridSpaTokenResponse(wamAccountId)));

                var result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                    .WithSpaAuthorizationCode(true)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                Assert.AreEqual(wamAccountId, result.AdditionalResponseParameters["spa_Accountid"]);

                Assert.IsNull(result.SpaAuthCode);
                Assert.AreEqual("1", handler.ActualRequestPostData["return_spa_code"]);
            }
        }

        [TestMethod]
        public async Task AcquireTokenByRefreshTokenTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityCommonTenant);

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithAuthority(new Uri(TestConstants.AuthorityCommonTenant), true)
                    .WithRedirectUri(TestConstants.RedirectUri)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                var result = await (app as IByRefreshToken)
                    .AcquireTokenByRefreshToken(null, "SomeRefreshToken")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());
                Assert.IsNotNull(result.AccessToken);
                Assert.AreEqual("some-access-token", result.AccessToken);

                app.UserTokenCacheInternal.Accessor.Clear();
                httpManager.AddSuccessTokenResponseMockHandlerForPost(TestConstants.AuthorityCommonTenant);
                result = await ((IByRefreshToken)app)
                    .AcquireTokenByRefreshToken(TestConstants.s_scope, "SomeRefreshToken")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.HasCount(1, app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());
                Assert.IsNotNull(result.AccessToken);
                Assert.AreEqual("some-access-token", result.AccessToken);
            }
        }

        [TestMethod]
        // Regression test for https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/1193
        public async Task GetAuthorizationRequestUrl_ReturnsUri_Async()
        {
            using (var harness = base.CreateTestHarness())
            {
                harness.HttpManager.AddInstanceDiscoveryMockHandler();

                string[] s_userReadScope = { "User.Read" };

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var cca = ConfidentialClientApplicationBuilder
                       .Create(TestConstants.ClientId)
                       .WithHttpManager(harness.HttpManager)
                       .WithClientSecret("secret")
#pragma warning restore CS0618
                       .WithRedirectUri(TestConstants.RedirectUri)
                       .Build();

                var uri1 = await cca.GetAuthorizationRequestUrl(s_userReadScope).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                var uri2 = await cca.GetAuthorizationRequestUrl(s_userReadScope).ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(uri1.Host, uri2.Host);
                Assert.AreEqual(uri1.LocalPath, uri2.LocalPath);

                var uriParams1 = uri1.ParseQueryString();
                var uriParams2 = uri2.ParseQueryString();

                CollectionAssert.AreEquivalent(
                    "offline_access openid profile User.Read".Split(' '),
                    uriParams1["scope"].Split(' '));
                CollectionAssert.AreEquivalent(
                    "offline_access openid profile User.Read".Split(' '),
                    uriParams2["scope"].Split(' '));
                CoreAssert.AreEqual("code", uriParams1["response_type"], uriParams2["response_type"]);
                CoreAssert.AreEqual(TestConstants.ClientId, uriParams1["client_id"], uriParams2["client_id"]);
                CoreAssert.AreEqual(TestConstants.RedirectUri, uriParams1["redirect_uri"], uriParams2["redirect_uri"]);
                CoreAssert.AreEqual("select_account", uriParams1["prompt"], uriParams2["prompt"]);

                Assert.AreEqual(uriParams1["x-client-OS"], uriParams2["x-client-OS"]);
                Assert.AreEqual(uriParams1["x-client-Ver"], uriParams2["x-client-Ver"]);
                Assert.AreEqual(uriParams1["x-client-SKU"], uriParams2["x-client-SKU"]);
            }
        }

        [TestMethod]
        public void EnsurePublicApiSurfaceExistsOnInterface()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            IConfidentialClientApplication app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                                                     .WithClientSecret("cats")
#pragma warning restore CS0618
                                                                                     .Build();

            // This test is to ensure that the methods we want/need on the IConfidentialClientApplication exist and compile.  This isn't testing functionality, that's done elsewhere.
            // It's solely to ensure we know that the methods we want/need are available where we expect them since we tend to do most testing on the concrete types.

            var authCodeBuilder = app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "authorizationcode");
            PublicClientApplicationTests.CheckBuilderCommonMethods(authCodeBuilder);

            var clientBuilder = app.AcquireTokenForClient(TestConstants.s_scope)
               .WithForceRefresh(true)
               .WithSendX5C(true);
            PublicClientApplicationTests.CheckBuilderCommonMethods(clientBuilder);

            var onBehalfOfBuilder = app.AcquireTokenOnBehalfOf(
                                           TestConstants.s_scope,
                                           new UserAssertion("assertion", "assertiontype"))
                                       .WithSendX5C(true);
            PublicClientApplicationTests.CheckBuilderCommonMethods(onBehalfOfBuilder);

            var oboCacheKey = "oboCacheKey";
            var longRunningOboBuilder = ((ILongRunningWebApi)app).InitiateLongRunningProcessInWebApi(
                               TestConstants.s_scope.ToArray(),
                               TestConstants.DefaultClientAssertion,
                               ref oboCacheKey)
                .WithSearchInCacheForLongRunningProcess();
            PublicClientApplicationTests.CheckBuilderCommonMethods(longRunningOboBuilder);

            longRunningOboBuilder = ((ILongRunningWebApi)app).AcquireTokenInLongRunningProcess(
                               TestConstants.s_scope.ToArray(),
                               oboCacheKey);
            PublicClientApplicationTests.CheckBuilderCommonMethods(longRunningOboBuilder);

            var silentBuilder = app.AcquireTokenSilent(TestConstants.s_scope, TestConstants.s_user)
               .WithForceRefresh(true);
            PublicClientApplicationTests.CheckBuilderCommonMethods(silentBuilder);

            var requestUrlBuilder = app.GetAuthorizationRequestUrl(TestConstants.s_scope)
                                       .WithAccount(TestConstants.s_user)
                                       .WithLoginHint(TestConstants.LoginHint)
                                       .WithExtraScopesToConsent(TestConstants.s_scope)
                                       .WithRedirectUri(TestConstants.RedirectUri);
            PublicClientApplicationTests.CheckBuilderCommonMethods(requestUrlBuilder);

            var byRefreshTokenBuilder = ((IByRefreshToken)app).AcquireTokenByRefreshToken(TestConstants.s_scope, "refreshtoken")
                                                              .WithRefreshToken("refreshtoken");
            PublicClientApplicationTests.CheckBuilderCommonMethods(byRefreshTokenBuilder);
        }

        [TestMethod]
        public async Task ConfidentialClientSuggestedExpiryAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                InMemoryTokenCache cache = new InMemoryTokenCache();
                cache.Bind(app.AppTokenCache);

                var cacheRecorder = app.AppTokenCache.RecordAccess();

                (app.AppTokenCache as TokenCache).AfterAccess += (args) =>
                {
                    if (args.HasStateChanged == true)
                    {
                        Assert.IsTrue(args.SuggestedCacheExpiry.HasValue);

                        var allAts = app.AppTokenCacheInternal.Accessor.GetAllAccessTokens();
                        var maxAtExpiration = allAts.Max(at => at.ExpiresOn);
                        Assert.AreEqual(maxAtExpiration, args.SuggestedCacheExpiry);

                        switch (cacheRecorder.AfterAccessWriteCount)
                        {
                            case 1:
                            case 2:
                                CoreAssert.IsWithinRange(
                                 DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3600),
                                 args.SuggestedCacheExpiry.Value,
                                 TimeSpan.FromSeconds(5));
                                break;
                            case 3:
                                CoreAssert.IsWithinRange(
                                    DateTimeOffset.UtcNow + TimeSpan.FromSeconds(7200),
                                    args.SuggestedCacheExpiry.Value,
                                    TimeSpan.FromSeconds(5));
                                break;
                            default:
                                Assert.Fail("Not expecting more than 3 calls");
                                break;
                        }
                    }
                };

                // Add first token into the cache
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(expiresIn: "3600");
                var result = await app.AcquireTokenForClient(new string[] { "scope1" }.ToArray())
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                CoreAssert.IsWithinRange(
                            DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3600),
                            result.ExpiresOn,
                            TimeSpan.FromSeconds(5));

                // Add second token with shorter expiration time
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(expiresIn: "1800");
                result = await app.AcquireTokenForClient(new string[] { "scope2" }.ToArray())
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                CoreAssert.IsWithinRange(
                          DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1800),
                          result.ExpiresOn,
                          TimeSpan.FromSeconds(5));

                // Add third token with the largest expiration time
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(expiresIn: "7200");
                result = await app.AcquireTokenForClient(new string[] { "scope3" }.ToArray())
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                CoreAssert.IsWithinRange(
                            DateTimeOffset.UtcNow + TimeSpan.FromSeconds(7200),
                            result.ExpiresOn,
                            TimeSpan.FromSeconds(5));

            }
        }

        private void BeforeCacheAccess(TokenCacheNotificationArgs args)
        {
            args.TokenCache.DeserializeMsalV3(_serializedCache);
        }

        private void AfterCacheAccess(TokenCacheNotificationArgs args)
        {
            _serializedCache = args.TokenCache.SerializeMsalV3();
        }

        [TestMethod]
        [DataRow(TestConstants.AuthorityCommonTenant)]
        [DataRow(TestConstants.AuthorityOrganizationsTenant)]
        [DataRow(TestConstants.AuthorityConsumersTenant)]
        public async Task AcquireTokenForClientAuthorityCheckTestAsync(string tenant)
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                string log = string.Empty;

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .WithLogging((LogLevel _, string message, bool _) => log += message)
                    .WithAuthority(tenant, true)
                    .BuildConcrete();

                var result = await app
                    .AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                if (tenant.Equals(TestConstants.AuthorityConsumersTenant))
                {
                    Assert.DoesNotContain(MsalErrorMessage.ClientCredentialWrongAuthority, log);
                }
                else
                {
                    Assert.Contains(MsalErrorMessage.ClientCredentialWrongAuthority, log);
                }
            }
        }

        [TestMethod]
        [DataRow(TestConstants.AuthorityCommonTenant)]
        [DataRow(TestConstants.AuthorityOrganizationsTenant)]
        [DataRow(TestConstants.AuthorityConsumersTenant)]
        public async Task AcquireTokenOboAuthorityCheckTestAsync(string tenant)
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();

                string log = string.Empty;

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithAuthority(tenant, true)
                    .WithHttpManager(httpManager)
                    .WithLogging((LogLevel _, string message, bool _) => log += message)
                    .BuildConcrete();

                var result = await app
                    .AcquireTokenOnBehalfOf(TestConstants.s_scope, new UserAssertion(TestConstants.UserAssertion))
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                if (tenant.Equals(TestConstants.AuthorityConsumersTenant))
                {
                    Assert.DoesNotContain(MsalErrorMessage.OnBehalfOfWrongAuthority, log);
                }
                else
                {
                    Assert.Contains(MsalErrorMessage.OnBehalfOfWrongAuthority, log);
                }
            }
        }

        [TestMethod]
        [DataRow("")]
        [DataRow(null)]
        public async Task ValidateGetAccountAsyncWithNullEmptyAccountIdAsync(string accountId)
        {
            using (var httpManager = new MockHttpManager())
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddSuccessTokenResponseMockHandlerForPost();

                var result = await app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, TestConstants.DefaultAuthorizationCode)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                var acc = await app.GetAccountAsync(accountId).ConfigureAwait(false);

                Assert.IsNull(acc);
            }
        }

        [TestMethod]
        public void AssertionInputIsMutable()
        {
            AssertionRequestOptions options = new AssertionRequestOptions();
            options.ClientID = "clientid";
            options.TokenEndpoint = "https://login.microsoft.com/v2.0/token";
            options.CancellationToken = CancellationToken.None;
            options.Claims = TestConstants.Claims;
            options.CorrelationId = Guid.NewGuid();
        }

        [TestMethod]
        public void ConfidentialClient_WithEmptyClientSecret_ThrowsException()
        {
            Assert.Throws<ArgumentNullException>(() =>
            {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithClientSecret(string.Empty) // or null
#pragma warning restore CS0618
                    .Build();
            });
        }

        [TestMethod]
        public async Task ConfidentialClient_WithClaims_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                // Mock success with verifying we got the extra claims in the request
                var handler = httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                handler.ExpectedPostData = new Dictionary<string, string>()
                {
                    { "claims", "{\"extra_claim\":\"value\"}" }
                };

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithClaims("{\"extra_claim\":\"value\"}")
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                Assert.IsNotNull(result);
            }
        }

        [TestMethod]
        public async Task SignedAssertionDelegateClientCredential_Claims_TestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                // Mock the expected response and ensure the claims parameter is included in the request
                var handler = httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage();
                handler.ExpectedPostData = new Dictionary<string, string>()
                {
                    { "claims", "{\"extra_claim\":\"value\"}" }
                };

                // Create ConfidentialClientApplication with a SignedAssertion delegate
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithHttpManager(httpManager)
                    .WithClientAssertion(async (AssertionRequestOptions options) =>
                    {
                        // Ensure that the claims were properly passed to the assertion options
                        Assert.AreEqual("{\"extra_claim\":\"value\"}", options.Claims);
                        return await Task.FromResult("dummy_assertion").ConfigureAwait(false);
                    })
                    .BuildConcrete();

                // Act: Acquire token with claims
                var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithClaims("{\"extra_claim\":\"value\"}")
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert: Ensure we got a valid token
                Assert.IsNotNull(result);
            }
        }

      

        [TestMethod]
        public async Task AcquireTokenByAuthorizationCode_NullOrEmptyCode_ThrowsAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                // Act & Assert
                await AssertException.TaskThrowsAsync<ArgumentException>(
                    () => app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, null).ExecuteAsync()
                ).ConfigureAwait(false);

                await AssertException.TaskThrowsAsync<ArgumentException>(
                    () => app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, string.Empty).ExecuteAsync()
                ).ConfigureAwait(false);
            }
        }

        [TestMethod]
        public void ConfidentialClient_WithInvalidAuthority_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentException>(() =>
            {
                ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithAuthority("NotAValidAuthority")
                    .Build();
            });
        }

        [TestMethod]
        public async Task WithAccessTokenSha256ToRefresh_MatchingHash_GetsTokenFromIdp_Async()
        {
            const string accessToken = "test_token";
            const string accessTokenHash = "cc0af97287543b65da2c7e1476426021826cab166f1e063ed012b855ff819656";

            // Arrange
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                // Build the app and request a token to populate the cache
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ConfidentialClientApplication app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                // 1) First network call: populates the cache with "access-token"
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: accessToken);
                AuthenticationResult initialResult = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(accessToken, initialResult.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, initialResult.AuthenticationResultMetadata.TokenSource);

                // 2) Second call: re-check the cache. Should see the same token from cache
                AuthenticationResult secondResult = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
                Assert.AreEqual(accessToken, secondResult.AccessToken);
                Assert.AreEqual(TokenSource.Cache, secondResult.AuthenticationResultMetadata.TokenSource);

                // 3) Now specify the same token's hash as "bad" => expect a new token from IdP
                // Add another network response to simulate fetching a new token
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "new-access-token");

                // Act: Use matching hash => triggers new token request
                AuthenticationResult result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithAccessTokenSha256ToRefresh(accessTokenHash)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert
                Assert.AreEqual("new-access-token", result.AccessToken, "Should fetch a new token if hash matches the 'bad' token in the cache.");
                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            }
        }

        [TestMethod]
        public async Task WithAccessTokenSha256ToRefresh_MismatchedHash_UsesCache_Async()
        {
            // Arrange
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ConfidentialClientApplication app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                // 1) Populate the cache with "access-token"
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: "access-token");
                AuthenticationResult initialResult = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                Assert.AreEqual("access-token", initialResult.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, initialResult.AuthenticationResultMetadata.TokenSource);

                // 2) Mismatched hash => we expect to keep using the cached token
                // Act
                var mismatchHash = ComputeSHA256Hex("some-other-token");
                AuthenticationResult result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithAccessTokenSha256ToRefresh(mismatchHash)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert
                // We expect to reuse the cached token
                Assert.AreEqual("access-token", result.AccessToken,
                    "Should reuse cached token if the hash does not match the 'bad' token's hash.");
                Assert.AreEqual(TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
            }
        }

        [TestMethod]
        public async Task ForceRefreshAndAccessTokenHash_ThrowsException_Async()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            ConfidentialClientApplication cca = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                            .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                            .BuildConcrete();

            // Attempt to create a request that sets both ForceRefresh and an AccessTokenHash
            AcquireTokenForClientParameterBuilder builder = cca.AcquireTokenForClient(TestConstants.s_scope)
                                .WithForceRefresh(true)
                                .WithAccessTokenSha256ToRefresh("dummyHash");

            // Act & Assert
            MsalClientException ex = await AssertException.TaskThrowsAsync<MsalClientException>(() =>
                builder.ExecuteAsync()
            ).ConfigureAwait(false);

            Assert.AreEqual(MsalError.ForceRefreshNotCompatibleWithTokenHash, ex.ErrorCode);
            Assert.Contains(MsalErrorMessage.ForceRefreshAndTokenHasNotCompatible, ex.Message);            
        }

        [TestMethod]
        public async Task AcquireTokenForClient_WithClaims_And_MatchingHash_SkipsCache_Async()
        {
            const string oldToken = "old-token";
            const string freshToken = "fresh-token";

            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                // 1) Create app & fetch an initial token
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: oldToken);
                AuthenticationResult firstResult = await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);

                Assert.AreEqual(oldToken, firstResult.AccessToken);

                // 2) We do matching hash => a new token is returned
                string tokenHash = ComputeSHA256Hex(oldToken);

                // Add second network response for the new token
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: freshToken);

                // Act
                AuthenticationResult result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithClaims("{\"extra_claim\":\"value\"}")
                    .WithAccessTokenSha256ToRefresh(tokenHash)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert => new token from the IDP
                Assert.AreEqual(freshToken, result.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            }
        }

        [TestMethod]
        public async Task AcquireTokenForClient_WithClaims_And_MismatchedHash_UsesCache_Async()
        {
            const string cacheToken = "cache-token";

            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

                // 1) Create app & fetch an initial token
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                // First network call: populates the cache with "cache-token"
                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(token: cacheToken);

                var initialResult = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                Assert.AreEqual(cacheToken, initialResult.AccessToken);
                Assert.AreEqual(TokenSource.IdentityProvider, initialResult.AuthenticationResultMetadata.TokenSource);

                // 2) We'll do a mismatched hash => expect to keep using the cached token
                string mismatchedHash = ComputeSHA256Hex("some-other-token");

                // Act
                var result = await app.AcquireTokenForClient(TestConstants.s_scope)
                    .WithClaims("{\"extra_claim\":\"value\"}")
                    .WithAccessTokenSha256ToRefresh(mismatchedHash)
                    .ExecuteAsync()
                    .ConfigureAwait(false);

                // Assert => we keep using the cached token
                Assert.AreEqual(cacheToken, result.AccessToken,
                    "We reuse the cache if the hash does not match the 'bad' token’s hash.");
                Assert.AreEqual(TokenSource.Cache, result.AuthenticationResultMetadata.TokenSource);
            }
        }

        [TestMethod]
        public async Task ConfidentialClient_acquireTokenForClient_ReturnsAuthZTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                httpManager.AddInstanceDiscoveryMockHandler();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                                                              .WithAuthority(new Uri(ClientApplicationBase.DefaultAuthority), true)
                                                              .WithRedirectUri(TestConstants.RedirectUri)
                                                              .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                                                              .WithHttpManager(httpManager)
                                                              .BuildConcrete();

                httpManager.AddMockHandlerSuccessfulClientCredentialTokenResponseMessage(addClientInfo: true);
                var appCacheAccess = app.AppTokenCache.RecordAccess();
                var userCacheAccess = app.UserTokenCache.RecordAccess();

                var result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.AreEqual("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());
                Assert.IsTrue(result.AdditionalResponseParameters.ContainsKey("authz"));
#if SUPPORTS_SYSTEM_TEXT_JSON
                Assert.AreEqual("[\"value1\",\"value2\"]", result.AdditionalResponseParameters["authz"]);
#else
                Assert.AreEqual("[\r\n  \"value1\",\r\n  \"value2\"\r\n]", result.AdditionalResponseParameters["authz"]);
#endif
                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens());

                appCacheAccess.AssertAccessCounts(1, 1);
                userCacheAccess.AssertAccessCounts(0, 0);

                // call AcquireTokenForClientAsync again to get result back from the cache
                result = await app.AcquireTokenForClient(TestConstants.s_scope.ToArray()).ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsNotNull(result);
                Assert.AreEqual("header.payload.signature", result.AccessToken);
                Assert.AreEqual(TestConstants.s_scope.AsSingleString(), result.Scopes.AsSingleString());
                Assert.IsTrue(result.AdditionalResponseParameters.ContainsKey("authz"));
#if SUPPORTS_SYSTEM_TEXT_JSON
                Assert.AreEqual("[\"value1\",\"value2\"]", result.AdditionalResponseParameters["authz"]);
#else
                Assert.AreEqual("[\r\n  \"value1\",\r\n  \"value2\"\r\n]", result.AdditionalResponseParameters["authz"]);
#endif
                // make sure user token cache is empty
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.UserTokenCacheInternal.Accessor.GetAllRefreshTokens());

                // check app token cache count to be 1
                Assert.HasCount(1, app.AppTokenCacheInternal.Accessor.GetAllAccessTokens());
                Assert.IsEmpty(app.AppTokenCacheInternal.Accessor.GetAllRefreshTokens());

                appCacheAccess.AssertAccessCounts(2, 1);
                userCacheAccess.AssertAccessCounts(0, 0);
            }
        }

        private static string ComputeSHA256Hex(string token)
        {
            var cryptoMgr = new CommonCryptographyManager();
            return cryptoMgr.CreateSha256HashHex(token);
        }
    }
}
