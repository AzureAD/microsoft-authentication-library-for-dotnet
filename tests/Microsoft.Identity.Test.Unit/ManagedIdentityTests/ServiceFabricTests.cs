// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.ManagedIdentity;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Identity.Test.Common.Core.Helpers.ManagedIdentityTestUtil;

namespace Microsoft.Identity.Test.Unit.ManagedIdentityTests
{
    [TestClass]
    public class ServiceFabricTests : TestBase
    {
        private const string Resource = "https://management.azure.com";

        [TestMethod]
        [DataRow(TestConstants.ClientId, UserAssignedIdentityId.ClientId)]
        [DataRow(TestConstants.MiResourceId, UserAssignedIdentityId.ResourceId)]
        public async Task ServiceFabricRejectsClientIdAndResourceIdForUserAssignedAsync(
            string userAssignedId,
            UserAssignedIdentityId userAssignedIdentityId)
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, ManagedIdentityTests.ServiceFabricEndpoint);

                ManagedIdentityApplicationBuilder miBuilder = CreateMIABuilder(userAssignedId, userAssignedIdentityId);
                miBuilder.WithHttpManager(httpManager);

                IManagedIdentityApplication mi = miBuilder.Build();

                MsalServiceException ex = await Assert.ThrowsAsync<MsalServiceException>(async () =>
                    await mi.AcquireTokenForManagedIdentity(Resource)
                    .ExecuteAsync().ConfigureAwait(false)).ConfigureAwait(false);

                Assert.IsNotNull(ex);
                Assert.AreEqual(ManagedIdentitySource.ServiceFabric.ToString(), ex.AdditionalExceptionData[MsalException.ManagedIdentitySource]);
                Assert.AreEqual(MsalError.UserAssignedManagedIdentityNotConfigurableAtRuntime, ex.ErrorCode);
                Assert.AreEqual(MsalErrorMessage.ManagedIdentityUserAssignedNotConfigurableAtRuntime, ex.Message);
            }
        }

        [TestMethod]
        public async Task ServiceFabricSendsPrincipalIdForObjectIdAsync()
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, ManagedIdentityTests.ServiceFabricEndpoint);

                ManagedIdentityApplicationBuilder miBuilder = CreateMIABuilder(TestConstants.ObjectId, UserAssignedIdentityId.ObjectId)
                    .WithHttpManager(httpManager);

                IManagedIdentityApplication mi = miBuilder.Build();

                // AddManagedIdentityMockHandler asserts 'principalId' (not 'object_id') for SF + ObjectId;
                // a mismatch fails the test, so a successful call here proves the parameter name.
                httpManager.AddManagedIdentityMockHandler(
                    ManagedIdentityTests.ServiceFabricEndpoint,
                    Resource,
                    MockHelpers.GetMsiSuccessfulResponse(),
                    ManagedIdentitySource.ServiceFabric,
                    userAssignedId: TestConstants.ObjectId,
                    userAssignedIdentityId: UserAssignedIdentityId.ObjectId);

                AuthenticationResult result = await mi.AcquireTokenForManagedIdentity(Resource)
                    .ExecuteAsync().ConfigureAwait(false);

                Assert.IsNotNull(result);
                Assert.IsNotNull(result.AccessToken);
            }
        }

        [TestMethod]
        [DataRow("localhost/token")]
        [DataRow("http://localhost:40342/metadata/identity/oauth2/token")]
        [DataRow("ftp://localhost:40342/metadata/identity/oauth2/token")]
        public async Task ServiceFabricInvalidEndpointAsync(string endpoint)
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, endpoint);

                var miBuilder = ManagedIdentityApplicationBuilder.Create(ManagedIdentityId.SystemAssigned)
                    .WithHttpManager(httpManager);

                var mi = miBuilder.Build();

                // Act
                MsalServiceException ex = await Assert.ThrowsAsync<MsalServiceException>(async () =>
                    await mi.AcquireTokenForManagedIdentity(Resource)
                    .ExecuteAsync().ConfigureAwait(false)).ConfigureAwait(false);

                // Assert
                Assert.IsNotNull(ex);
                Assert.AreEqual(ManagedIdentitySource.ServiceFabric.ToString(), ex.AdditionalExceptionData[MsalException.ManagedIdentitySource]);
                Assert.AreEqual(MsalError.InvalidManagedIdentityEndpoint, ex.ErrorCode);
                Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, MsalErrorMessage.ManagedIdentityEndpointInvalidUriError, "IDENTITY_ENDPOINT", endpoint, "Service Fabric"), ex.Message);
            }
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [DataRow("invalidThumbprint", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_MalformedThumbprint_Rejected")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB5", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_MismatchedValidHexThumbprint_Rejected")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB4", SslPolicyErrors.RemoteCertificateNameMismatch, true, DisplayName = "SSLErrors_MatchingThumbprint_Accepted")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB4", SslPolicyErrors.None, true, DisplayName = "NoSSLErrors_MatchingThumbprint_Accepted")]
        [DataRow("e70c50da4ea66f94229a594bc112cb4b4ff29eb4", SslPolicyErrors.RemoteCertificateChainErrors, true, DisplayName = "SSLErrors_LowercaseMatchingThumbprint_Accepted")]
        [DataRow("E7:0C:50:DA:4E:A6:6F:94:22:9A:59:4B:C1:12:CB:4B:4F:F2:9E:B4", SslPolicyErrors.RemoteCertificateChainErrors, true, DisplayName = "SSLErrors_ColonSeparatedMatchingThumbprint_Accepted")]
        [DataRow("  E7 0C 50 DA 4E A6 6F 94 22 9A 59 4B C1 12 CB 4B 4F F2 9E B4  ", SslPolicyErrors.None, true, DisplayName = "NoSSLErrors_WhitespaceNormalizedMatchingThumbprint_Accepted")]
        [DataRow("invalidThumbprint", SslPolicyErrors.RemoteCertificateNameMismatch, false, DisplayName = "SSLErrors_MalformedThumbprint_Rejected")]
        [DataRow("", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_EmptyThumbprint_Rejected")]
        [DataRow(null, SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_NullThumbprint_Rejected")]
        [DataRow("   ", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_WhitespaceThumbprint_Rejected")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29E", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_TooShortThumbprint_Rejected")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_OddLengthShortThumbprint_Rejected")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB4A", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_OddLengthLongThumbprint_Rejected")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB4AA", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_TooLongThumbprint_Rejected")]
        [DataRow("Z70C50DA4EA66F94229A594BC112CB4B4FF29EB4", SslPolicyErrors.None, false, DisplayName = "NoSSLErrors_NonHexThumbprint_Rejected")]
        public void ValidateServerCertificateCallback_EnforcesLeafThumbprintPinning(
            string thumbprint, SslPolicyErrors sslPolicyErrors, bool expectedValidationResult)
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, "https://localhost:40342/metadata/identity/oauth2/token", thumbprint: thumbprint);
                using var certificate = X509CertificateLoader.LoadPkcs12FromFile(ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);
                using var chain = new X509Chain();

                var miBuilder = ManagedIdentityApplicationBuilder.Create(ManagedIdentityId.SystemAssigned)
                    .WithHttpManager(httpManager);

                var mi = miBuilder.BuildConcrete();
                RequestContext requestContext = new RequestContext(mi.ServiceBundle, Guid.NewGuid(), null);

                var sf = ServiceFabricManagedIdentitySource.Create(requestContext);

                Assert.IsInstanceOfType(sf, typeof(ServiceFabricManagedIdentitySource));
                var callback = sf.GetValidationCallback();
                Assert.IsNotNull(callback);

                // Act
                bool validationResult = callback(null, certificate, chain, sslPolicyErrors);

                // Assert
                Assert.AreEqual(expectedValidationResult, validationResult);
            }
        }

        [TestMethod]
        public void ValidateServerCertificateCallback_NullCertificate_ReturnsFalse()
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                // Arrange
                SetEnvironmentVariables(
                    ManagedIdentitySource.ServiceFabric,
                    "https://localhost:40342/metadata/identity/oauth2/token",
                    thumbprint: "E70C50DA4EA66F94229A594BC112CB4B4FF29EB4");
                using var chain = new X509Chain();

                var miBuilder = ManagedIdentityApplicationBuilder.Create(ManagedIdentityId.SystemAssigned)
                    .WithHttpManager(httpManager);

                var mi = miBuilder.BuildConcrete();
                RequestContext requestContext = new RequestContext(mi.ServiceBundle, Guid.NewGuid(), null);

                var sf = ServiceFabricManagedIdentitySource.Create(requestContext);
                var callback = sf.GetValidationCallback();
                Assert.IsNotNull(callback);

                // Act
                bool validationResult = callback(null, null, chain, SslPolicyErrors.None);

                // Assert
                Assert.IsFalse(validationResult);
            }
        }

        [TestMethod]
        public async Task SFThrowsWhenGetHttpClientWithValidationIsNotImplementedAsync()
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, "https://localhost:40342/metadata/identity/oauth2/token");
                var miBuilder = ManagedIdentityApplicationBuilder.Create(ManagedIdentityId.SystemAssigned)
                    .WithHttpClientFactory(new MsalSFFactoryNotImplementedException());

                // Disabling the shared cache to avoid the test to pass because of the cache
                
                var mi = miBuilder.BuildConcrete();

                MsalServiceException ex = await Assert.ThrowsAsync<MsalServiceException>(async () =>
                 {
                     await mi.AcquireTokenForManagedIdentity(Resource)
                         .ExecuteAsync().ConfigureAwait(false);
                 }).ConfigureAwait(false);

                Assert.IsNotNull(ex);
                Assert.IsInstanceOfType(ex.InnerException, typeof(NotImplementedException));
            }
        }
    }

    internal class MsalSFFactoryNotImplementedException : IMsalSFHttpClientFactory
    {
        public HttpClient GetHttpClient(Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> validateServerCert)
        {
            throw new NotImplementedException();
        }

        public HttpClient GetHttpClient()
        {
            return new HttpClient();
        }
    }
}
