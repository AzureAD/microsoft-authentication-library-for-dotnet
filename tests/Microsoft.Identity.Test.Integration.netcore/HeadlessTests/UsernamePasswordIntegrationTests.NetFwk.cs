// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.AuthScheme.PoP;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.Identity.Test.LabInfrastructure;
using Microsoft.Identity.Test.Unit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.Infrastructure
{
    // Unattended setup requires matching per-user FIC bindings and delegated application consent.
    // ID4SLAB1 uses the MISE non-agentic CCA assertion; other tenants require CI-issued assertions.
    internal static class UserFicTestHelper
    {
        internal const string TenantId = UserFicLabAuthentication.TenantId;

        internal static ConfidentialClientApplicationBuilder CreateClientBuilder(string clientId)
        {
            return UserFicLabAuthentication.CreateCertificateClientBuilder(clientId)
                .WithExtraQueryParameters(new Dictionary<string, (string value, bool includeInCacheKey)>
                {
                    { "slice", ("first", false) }
                });
        }

        internal static ConfidentialClientApplicationBuilder CreateClientBuilder(
            string clientId,
            UserConfig user,
            string authority,
            string clientSecret = null)
        {
            if (user is null)
            {
                throw new ArgumentNullException(nameof(user));
            }

            if (string.IsNullOrWhiteSpace(user.TenantId))
            {
                throw new ArgumentException("UserFIC requires the configured lab tenant.", nameof(user));
            }

            string authorityHost = new Uri(authority).GetLeftPart(UriPartial.Authority);
            var builder = clientSecret is null
                ? UserFicLabAuthentication.CreateCertificateClientBuilder(clientId, authorityHost, user.TenantId)
                : ConfidentialClientApplicationBuilder.Create(clientId)
                    .WithAuthority(authorityHost, user.TenantId)
                    .WithClientSecret(clientSecret)
                    .WithExperimentalFeatures(true);

            if (string.Equals(user.TenantId, TenantId, StringComparison.OrdinalIgnoreCase))
            {
                builder.WithExtraQueryParameters(new Dictionary<string, (string value, bool includeInCacheKey)>
                {
                    { "slice", ("first", false) }
                });
            }

            return builder;
        }

        internal static async Task<AcquireTokenByUserFederatedIdentityCredentialParameterBuilder> CreateRequestAsync(
            IConfidentialClientApplication client,
            IEnumerable<string> scopes,
            UserConfig user,
            Func<Task<string>> assertionProvider = null)
        {
            if (client is null)
            {
                throw new ArgumentNullException(nameof(client));
            }

            if (user is null)
            {
                throw new ArgumentNullException(nameof(user));
            }

            string authorityTenant = new Uri(client.Authority).AbsolutePath.Trim('/').Split('/')[0];
            if (!string.Equals(user.TenantId, authorityTenant, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The UserFIC client authority must target the configured lab user's tenant.", nameof(user));
            }

            if (string.IsNullOrWhiteSpace(user.Upn))
            {
                throw new ArgumentException("UserFIC requires the configured lab user's UPN.", nameof(user));
            }

            string assertion = await (assertionProvider ?? (() => UserFicLabAuthentication.GetUserAssertionAsync(user.TenantId)))()
                .ConfigureAwait(false);
            return ((IByUserFederatedIdentityCredential)client)
                .AcquireTokenByUserFederatedIdentityCredential(scopes, user.Upn, assertion);
        }

        internal static async Task<AuthenticationResult> AcquireTokenAsync(
            IConfidentialClientApplication client,
            IEnumerable<string> scopes,
            UserConfig user,
            CancellationToken cancellationToken = default)
        {
            var request = await CreateRequestAsync(client, scopes, user).ConfigureAwait(false);
            return await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

    }

    [TestClass]
    public class UserFicTestHelperTests
    {
        private const string Assertion = "fake.assertion.jwt";
        private const string Authority = "https://login.microsoftonline.com/" + UserFicTestHelper.TenantId + "/";

        [TestInitialize]
        public void TestInitialize()
        {
            ApplicationBase.ResetStateForTest();
        }

        [TestMethod]
        public void UserFicTestUser_UsesConfiguredIdentity()
        {
            var user = UserFicTestUser.Create();

            Assert.AreEqual("TestUserFic@id4slab1.onmicrosoft.com", user.Upn);
            Assert.AreEqual(user.Upn, user.HomeUPN);
            Assert.AreEqual(UserFicTestHelper.TenantId, user.TenantId);
            Assert.AreEqual(new Guid("575711ba-b13d-44e2-a650-f9d4ae8d1992"), user.ObjectId);
            Assert.AreNotSame(user, UserFicTestUser.Create());
        }

        [TestMethod]
        public async Task AcquireLabAssertionAsync_UsesMiseCcaWithoutFmiAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            httpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedUrl = Authority + "oauth2/v2.0/token",
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.ClientId, "16fa95ba-096b-45b6-b321-799f48c582e6" },
                    { OAuth2Parameter.GrantType, "client_credentials" },
                    { OAuth2Parameter.Scope, "api://AzureADTokenExchange/.default" }
                },
                UnExpectedPostData = new Dictionary<string, string>
                {
                    { "fmi_path", "" },
                    { OAuth2Parameter.Username, "" },
                    { OAuth2Parameter.Password, "" }
                },
                ResponseMessage = MockHelpers.CreateSuccessfulClientCredentialTokenResponseMessage()
            });
            var client = ConfidentialClientApplicationBuilder.Create(UserFicLabAuthentication.AssertionClientId)
                .WithAuthority(Authority)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithInstanceDiscovery(false)
                .WithHttpManager(httpManager)
                .Build();

            // Act
            string assertion = await UserFicLabAuthentication.AcquireLabAssertionAsync(client).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(string.IsNullOrWhiteSpace(assertion));
        }

        [TestMethod]
        public async Task GetUserAssertionAsync_LabTenant_AcquiresWithoutCiTokenOrClientSecretAsync()
        {
            // Arrange
            int calls = 0;
            Task<string> AcquireAssertionAsync() => Task.FromResult($"assertion-{++calls}");

            // Act
            string first = await UserFicLabAuthentication.GetUserAssertionAsync(
                UserFicTestHelper.TenantId, _ => null, AcquireAssertionAsync).ConfigureAwait(false);
            string second = await UserFicLabAuthentication.GetUserAssertionAsync(
                UserFicTestHelper.TenantId, _ => null, AcquireAssertionAsync).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, calls);
            Assert.AreEqual("assertion-1", first);
            Assert.AreEqual("assertion-2", second);
        }

        [TestMethod]
        [DataRow(UserFicTestHelper.TenantId)]
        [DataRow("45ff0c17-f8b5-489b-b7fd-2fedebbec0c4")]
        [DataRow("fe362aec-5d43-45d1-b730-9755e60dc3b9")]
        public async Task GetUserAssertionAsync_ConfiguredAssertion_DoesNotUseLabIdentityAsync(string tenantId)
        {
            // Arrange
            string requestedVariable = null;
            bool labAssertionRequested = false;

            // Act
            string result = await UserFicLabAuthentication.GetUserAssertionAsync(tenantId, variable =>
            {
                requestedVariable = variable;
                return Assertion;
            }, () =>
            {
                labAssertionRequested = true;
                return Task.FromResult("unexpected");
            }).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(Assertion, result);
            Assert.AreEqual($"MSAL_TEST_USER_FIC_ASSERTION_{Guid.Parse(tenantId):N}".ToUpperInvariant(), requestedVariable);
            Assert.IsFalse(labAssertionRequested);
        }

        [TestMethod]
        public async Task GetUserAssertionAsync_ForeignTenant_DoesNotUseLabIdentityAsync()
        {
            // Arrange
            bool labAssertionRequested = false;

            // Act
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UserFicLabAuthentication.GetUserAssertionAsync(
                    "45ff0c17-f8b5-489b-b7fd-2fedebbec0c4", _ => null, () =>
                    {
                        labAssertionRequested = true;
                        return Task.FromResult(Assertion);
                    })).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(labAssertionRequested);
            StringAssert.Contains(exception.Message, "MSAL_TEST_USER_FIC_ASSERTION_45FF0C17F8B5489BB7FD2FEDEBBEC0C4");
        }

        [TestMethod]
        public async Task GetUserAssertionAsync_LabAssertionFailure_IsPropagatedAsync()
        {
            // Arrange
            var expected = new InvalidOperationException("Lab assertion acquisition failed.");

            // Act
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UserFicLabAuthentication.GetUserAssertionAsync(UserFicTestHelper.TenantId, _ => null,
                    () => Task.FromException<string>(expected))).ConfigureAwait(false);

            // Assert
            Assert.AreSame(expected, actual);
        }

        [TestMethod]
        [DataRow("first@example.com")]
        [DataRow("second@example.com")]
        public async Task CreateRequestAsync_PreservesOriginalUserScopesAndRefreshTokenAsync(string username)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            httpManager.AddInstanceDiscoveryMockHandler();
            httpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedUrl = Authority + "oauth2/v2.0/token",
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.GrantType, OAuth2GrantType.UserFic },
                    { OAuth2Parameter.Username, username },
                    { OAuth2Parameter.UserFederatedIdentityCredential, Assertion },
                    { OAuth2Parameter.Scope, "openid profile offline_access User.Read" }
                },
                UnExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.Password, "" }
                },
                ResponseMessage = MockHelpers.CreateSuccessTokenResponseMessage()
            });
            var client = BuildClient(httpManager);
            var user = new UserConfig { TenantId = UserFicTestHelper.TenantId, Upn = username };
            int assertionCalls = 0;

            // Act
            var request = await UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user, () =>
            {
                assertionCalls++;
                return Task.FromResult(Assertion);
            }).ConfigureAwait(false);
            var result = await request.ExecuteAsync().ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, assertionCalls);
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.IsNotNull(client.UserTokenCacheInternal.Accessor.GetAllRefreshTokens().Single());
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task CreateRequestAsync_UserFicCacheSupportsPublicClientSilentAcquisitionAsync(bool useMsalV2)
        {
            using var httpManager = new MockHttpManager();
            httpManager.AddInstanceDiscoveryMockHandler();
            httpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedUrl = Authority + "oauth2/v2.0/token",
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.GrantType, OAuth2GrantType.UserFic }
                },
                ResponseMessage = MockHelpers.CreateSuccessTokenResponseMessage(
                    "User.Read",
                    MockHelpers.CreateIdToken(TestConstants.Uid, "user@example.com", UserFicTestHelper.TenantId),
                    MockHelpers.CreateClientInfo(TestConstants.Uid, UserFicTestHelper.TenantId))
            });
            var client = BuildClient(httpManager);
            var user = new UserConfig { TenantId = UserFicTestHelper.TenantId, Upn = "user@example.com" };
            var request = await UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user,
                () => Task.FromResult(Assertion)).ConfigureAwait(false);
            var firstResult = await request.ExecuteAsync().ConfigureAwait(false);
            var publicClient = PublicClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithAuthority(Authority)
                .WithHttpManager(httpManager)
                .Build();
            var sourceSerializer = (ITokenCacheSerializer)client.UserTokenCache;
            var destinationSerializer = (ITokenCacheSerializer)publicClient.UserTokenCache;

            if (useMsalV2)
            {
#pragma warning disable CS0618 // Preserve the existing MSAL v2 cache compatibility contract.
                destinationSerializer.DeserializeMsalV2(sourceSerializer.SerializeMsalV2());
#pragma warning restore CS0618
            }
            else
            {
                destinationSerializer.DeserializeMsalV3(sourceSerializer.SerializeMsalV3());
            }

            var account = (await publicClient.GetAccountsAsync().ConfigureAwait(false)).Single();
            var cachedResult = await publicClient.AcquireTokenSilent(firstResult.Scopes, account)
                .ExecuteAsync().ConfigureAwait(false);

            Assert.AreEqual(TokenSource.IdentityProvider, firstResult.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(TokenSource.Cache, cachedResult.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(firstResult.Account.HomeAccountId.Identifier, account.HomeAccountId.Identifier);
            Assert.AreEqual(firstResult.AccessToken, cachedResult.AccessToken);
        }

        [TestMethod]
        public async Task CreateRequestAsync_UserFicPreservesSignedHttpRequestProofOfPossessionAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            httpManager.AddInstanceDiscoveryMockHandler();
            httpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedUrl = Authority + "oauth2/v2.0/token",
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.GrantType, OAuth2GrantType.UserFic },
                    { OAuth2Parameter.UserFederatedIdentityCredential, Assertion },
                    { OAuth2Parameter.TokenType, "pop" }
                },
                UnExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.Password, "" }
                },
                ResponseMessage = MockHelpers.CreateSuccessResponseMessage(MockHelpers.GetPopTokenResponse())
            });
            var client = BuildClient(httpManager);
            var user = new UserConfig { TenantId = UserFicTestHelper.TenantId, Upn = "user@example.com" };
            var configuration = new PoPAuthenticationConfiguration(new Uri("https://www.contoso.com/resource"))
            {
                HttpMethod = HttpMethod.Get
            };

            try
            {
                // Act
                var request = await UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user,
                    () => Task.FromResult(Assertion)).ConfigureAwait(false);
                var result = await request.WithSignedHttpRequestProofOfPossession(configuration)
                    .ExecuteAsync().ConfigureAwait(false);

                // Assert
                Assert.AreEqual("pop", result.TokenType);
                var claims = IdToken.Parse(result.AccessToken).ClaimsPrincipal;
                Assert.AreEqual("GET", claims.FindFirst("m").Value);
                Assert.AreEqual("/resource", claims.FindFirst("p").Value);
            }
            finally
            {
                PoPCryptoProviderFactory.Reset();
            }
        }

        [TestMethod]
        [DataRow("45ff0c17-f8b5-489b-b7fd-2fedebbec0c4", "user@example.com")]
        [DataRow(UserFicTestHelper.TenantId, "")]
        [DataRow(UserFicTestHelper.TenantId, " ")]
        public async Task CreateRequestAsync_InvalidUser_DoesNotAcquireAssertionAsync(string tenantId, string username)
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var client = BuildClient(httpManager);
            var user = new UserConfig { TenantId = tenantId, Upn = username };
            bool assertionRequested = false;

            // Act
            await Assert.ThrowsAsync<ArgumentException>(() =>
                UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user, () =>
                {
                    assertionRequested = true;
                    return Task.FromResult(Assertion);
                })).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(assertionRequested);
        }

        [TestMethod]
        [DataRow("45ff0c17-f8b5-489b-b7fd-2fedebbec0c4", "https://login.microsoftonline.us/")]
        [DataRow("fe362aec-5d43-45d1-b730-9755e60dc3b9", "https://msidlabciam6.ciamlogin.com/")]
        public async Task CreateRequestAsync_PreservesConfiguredTenantAndCloudAsync(string tenantId, string authority)
        {
            using var httpManager = new MockHttpManager();
            httpManager.AddMockHandler(new MockHttpMessageHandler
            {
                ExpectedUrl = $"{authority.TrimEnd('/')}/{tenantId}/oauth2/v2.0/token",
                ExpectedMethod = HttpMethod.Post,
                ExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.GrantType, OAuth2GrantType.UserFic },
                    { OAuth2Parameter.Username, "user@example.com" },
                    { OAuth2Parameter.UserFederatedIdentityCredential, Assertion },
                    { OAuth2Parameter.Scope, "openid profile offline_access User.Read" }
                },
                UnExpectedPostData = new Dictionary<string, string>
                {
                    { OAuth2Parameter.Password, "" }
                },
                ResponseMessage = MockHelpers.CreateSuccessTokenResponseMessage()
            });
            var user = new UserConfig { TenantId = tenantId, Upn = "user@example.com" };
            var client = UserFicTestHelper.CreateClientBuilder(TestConstants.ClientId, user, authority, TestConstants.ClientSecret)
                .WithHttpManager(httpManager)
                .WithInstanceDiscovery(false)
                .Build();
            bool assertionRequested = false;

            var request = await UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user, () =>
            {
                assertionRequested = true;
                return Task.FromResult(Assertion);
            }).ConfigureAwait(false);
            var result = await request.ExecuteAsync().ConfigureAwait(false);

            Assert.IsTrue(assertionRequested);
            Assert.AreEqual(TokenSource.IdentityProvider, result.AuthenticationResultMetadata.TokenSource);
            Assert.AreEqual(new Uri(authority).Host, new Uri(client.Authority).Host);
            Assert.AreEqual(tenantId, new Uri(client.Authority).AbsolutePath.Trim('/').Split('/')[0]);
        }

        [TestMethod]
        public async Task CreateRequestAsync_MissingTenantAssertion_ReportsProvisioningBlockerAsync()
        {
            string tenantId = Guid.NewGuid().ToString();
            var user = new UserConfig { TenantId = tenantId, Upn = "user@example.com" };
            var client = UserFicTestHelper.CreateClientBuilder(
                TestConstants.ClientId, user, "https://login.microsoftonline.com/", TestConstants.ClientSecret).Build();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user)).ConfigureAwait(false);

            StringAssert.Contains(exception.Message, "Noninteractive UserFIC setup is missing");
            StringAssert.Contains(exception.Message, $"MSAL_TEST_USER_FIC_ASSERTION_{tenantId.Replace("-", "").ToUpperInvariant()}");
        }

        [TestMethod]
        public async Task CreateRequestAsync_AssertionFailure_IsPropagatedAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var client = BuildClient(httpManager);
            var user = new UserConfig { TenantId = UserFicTestHelper.TenantId, Upn = "user@example.com" };
            var expected = new InvalidOperationException("Assertion acquisition failed.");

            // Act
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], user,
                    () => Task.FromException<string>(expected))).ConfigureAwait(false);

            // Assert
            Assert.AreSame(expected, actual);
        }

        [TestMethod]
        public async Task CreateRequestAsync_NullInputs_AreRejectedAsync()
        {
            // Arrange
            using var httpManager = new MockHttpManager();
            var client = BuildClient(httpManager);
            var user = new UserConfig { TenantId = UserFicTestHelper.TenantId, Upn = "user@example.com" };

            // Act and Assert
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                UserFicTestHelper.CreateRequestAsync(null, ["User.Read"], user)).ConfigureAwait(false);
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                UserFicTestHelper.CreateRequestAsync(client, ["User.Read"], null)).ConfigureAwait(false);
        }

        private static ConfidentialClientApplication BuildClient(MockHttpManager httpManager)
        {
            return ConfidentialClientApplicationBuilder.Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
                .WithAuthority(Authority)
                .WithExperimentalFeatures(true)
                .WithHttpManager(httpManager)
                .BuildConcrete();
        }
    }
}
