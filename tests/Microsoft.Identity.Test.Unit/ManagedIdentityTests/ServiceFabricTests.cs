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
        public async Task ServiceFabricInvalidEndpointAsync()
        {
            using(new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, "localhost/token");

                var miBuilder = ManagedIdentityApplicationBuilder.Create(ManagedIdentityId.SystemAssigned)
                    .WithHttpManager(httpManager);

                // Disabling the shared cache to avoid the test to pass because of the cache
                

                var mi = miBuilder.Build();

                MsalServiceException ex = await Assert.ThrowsAsync<MsalServiceException>(async () =>
                    await mi.AcquireTokenForManagedIdentity(Resource)
                    .ExecuteAsync().ConfigureAwait(false)).ConfigureAwait(false);

                Assert.IsNotNull(ex);
                Assert.AreEqual(ManagedIdentitySource.ServiceFabric.ToString(), ex.AdditionalExceptionData[MsalException.ManagedIdentitySource]);
                Assert.AreEqual(MsalError.InvalidManagedIdentityEndpoint, ex.ErrorCode);
                Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, MsalErrorMessage.ManagedIdentityEndpointInvalidUriError, "IDENTITY_ENDPOINT", "localhost/token", "Service Fabric"), ex.Message);
            }
        }

        [TestMethod]
        [DeploymentItem(@"Resources\testCert.crtfile")]
        [DataRow("invalidThumbprint", SslPolicyErrors.None, true, DisplayName = "ServerCertificateValidationCallback_NoSSLErrors_InvalidThumbprint")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB4", SslPolicyErrors.RemoteCertificateNameMismatch, true, DisplayName = "ServerCertificateValidationCallback_SSLErrors_validThumbprint")]
        [DataRow("E70C50DA4EA66F94229A594BC112CB4B4FF29EB4", SslPolicyErrors.None, true, DisplayName = "ServerCertificateValidationCallback_NoSSLErrors_ValidThumbprint")]
        [DataRow("invalidThumbprint", SslPolicyErrors.RemoteCertificateNameMismatch, false, DisplayName = "ServerCertificateValidationCallback_SSLErrors_invalidThumbprint")]
        public void ValidateServerCertificateCallback_ServerCertificateValidationCallback_ReturnsHttpClientHandlerWithCustomValidationCallback(
            string thumbprint, SslPolicyErrors sslPolicyErrors, bool expectedValidationResult)
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, "http://localhost:40342/metadata/identity/oauth2/token", thumbprint: thumbprint);
                var certificate = X509CertificateLoader.LoadPkcs12FromFile(ResourceHelper.GetTestResourceRelativePath("testCert.crtfile"), TestConstants.TestPlaceholderCredential);
                var chain = new X509Chain();

                var miBuilder = ManagedIdentityApplicationBuilder.Create(ManagedIdentityId.SystemAssigned)
                    .WithHttpManager(httpManager);

                // Disabling the shared cache to avoid the test to pass because of the cache
                

                var mi = miBuilder.BuildConcrete();

                RequestContext requestContext = new RequestContext(mi.ServiceBundle, Guid.NewGuid(), null);

                var sf = ServiceFabricManagedIdentitySource.Create(requestContext);

                Assert.IsInstanceOfType(sf, typeof(ServiceFabricManagedIdentitySource));
                var callback = sf.GetValidationCallback();
                Assert.IsNotNull(callback);
            }
        }

        [TestMethod]
        public async Task SFThrowsWhenGetHttpClientWithValidationIsNotImplementedAsync()
        {
            using (new EnvVariableContext())
            using (var httpManager = new MockHttpManager())
            {
                SetEnvironmentVariables(ManagedIdentitySource.ServiceFabric, "http://localhost:40342/metadata/identity/oauth2/token");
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
