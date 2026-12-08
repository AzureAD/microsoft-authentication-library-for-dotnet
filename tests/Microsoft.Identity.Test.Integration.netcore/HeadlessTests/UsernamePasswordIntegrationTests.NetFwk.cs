// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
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
    // Shared ID4SLAB1 setup requires the lab certificate, matching per-user FIC bindings
    // and delegated application consent. It preserves the configured user without a password fallback.
    internal static class UserFicTestHelper
    {
        internal const string TenantId = "10c419d4-4a50-45b2-aa4e-919fb84df24f";
        private const string AgentIdentity = "ab18ca07-d139-4840-8b3b-4be9610c6ed5";
        private const string AssertionClientId = "aab5089d-e764-47e3-9f28-cc11c2513821";
        private static readonly string[] s_exchangeScopes = { "api://AzureADTokenExchange/.default" };

        internal static ConfidentialClientApplicationBuilder CreateClientBuilder(string clientId)
        {
            return CreateCertificateClientBuilder(clientId)
                .WithExtraQueryParameters(new Dictionary<string, (string value, bool includeInCacheKey)>
                {
                    { "slice", ("first", false) }
                });
        }

        private static ConfidentialClientApplicationBuilder CreateCertificateClientBuilder(string clientId)
        {
            X509Certificate2 certificate = CertificateHelper.FindCertificateByName(TestConstants.AutomationTestCertName);
            if (certificate is null || !certificate.HasPrivateKey)
            {
                throw new InvalidOperationException("UserFIC integration tests require the installed lab certificate with its private key.");
            }

            return ConfidentialClientApplicationBuilder
                .Create(clientId)
                .WithAuthority("https://login.microsoftonline.com/", TenantId)
                .WithCertificate(certificate, sendX5C: true)
                .WithExperimentalFeatures(true);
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

            if (!string.Equals(user.TenantId, TenantId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("This UserFIC bootstrap is restricted to ID4SLAB1.", nameof(user));
            }

            if (string.IsNullOrWhiteSpace(user.Upn))
            {
                throw new ArgumentException("UserFIC requires the configured lab user's UPN.", nameof(user));
            }

            string assertion = await (assertionProvider ?? GetUserAssertionAsync)().ConfigureAwait(false);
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

        private static async Task<string> GetUserAssertionAsync()
        {
            var assertionApp = ConfidentialClientApplicationBuilder
                .Create(AgentIdentity)
                .WithAuthority("https://login.microsoftonline.com/", TenantId)
                .WithExperimentalFeatures(true)
                .WithCacheOptions(CacheOptions.EnableSharedCacheOptions)
                .WithClientAssertion((AssertionRequestOptions options) =>
                {
                    if (!string.Equals(options.ClientAssertionFmiPath, AgentIdentity, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Unexpected FMI path for the lab UserFIC assertion.");
                    }

                    return GetAppCredentialAsync(options.ClientAssertionFmiPath);
                })
                .Build();

            var result = await assertionApp.AcquireTokenForClient(s_exchangeScopes)
                .WithFmiPathForClientAssertion(AgentIdentity)
                .ExecuteAsync()
                .ConfigureAwait(false);

            return result.AccessToken;
        }

        private static async Task<string> GetAppCredentialAsync(string fmiPath)
        {
            if (string.IsNullOrEmpty(fmiPath))
            {
                throw new ArgumentNullException(nameof(fmiPath));
            }

            var client = CreateCertificateClientBuilder(AssertionClientId)
                .WithCacheOptions(CacheOptions.EnableSharedCacheOptions)
                .Build();

            var result = await client.AcquireTokenForClient(s_exchangeScopes)
                .WithFmiPath(fmiPath)
                .ExecuteAsync()
                .ConfigureAwait(false);

            return result.AccessToken;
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
