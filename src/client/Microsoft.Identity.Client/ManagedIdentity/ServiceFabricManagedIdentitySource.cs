// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Security;
#if NET
using System.Security.Cryptography;
#else
using System.Runtime.CompilerServices;
#endif
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;

namespace Microsoft.Identity.Client.ManagedIdentity
{
    internal class ServiceFabricManagedIdentitySource : AbstractManagedIdentity
    {
        private const string ServiceFabricMsiApiVersion = "2020-05-01";
        private const int Sha1ThumbprintByteLength = 20;
        private readonly Uri _endpoint;
        private readonly string _identityHeaderValue;

        internal static Lazy<HttpClient> _httpClientLazy;

        public static AbstractManagedIdentity Create(RequestContext requestContext)
        {
            string identityEndpoint = EnvironmentVariables.IdentityEndpoint;

            requestContext.Logger.Info(() => "[Managed Identity] Service fabric managed identity is available.");

            if (!Uri.TryCreate(identityEndpoint, UriKind.Absolute, out Uri endpointUri) ||
                !string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                string errorMessage = string.Format(CultureInfo.InvariantCulture, MsalErrorMessage.ManagedIdentityEndpointInvalidUriError,
                        "IDENTITY_ENDPOINT", identityEndpoint, "Service Fabric");

                // Use the factory to create and throw the exception
                var exception = MsalServiceExceptionFactory.CreateManagedIdentityException(
                    MsalError.InvalidManagedIdentityEndpoint,
                    errorMessage,
                    null,
                    ManagedIdentitySource.ServiceFabric,
                    null);

                throw exception;
            }

            requestContext.Logger.Verbose(() => "[Managed Identity] Creating Service Fabric managed identity. Endpoint URI: " + identityEndpoint);
           
            return new ServiceFabricManagedIdentitySource(requestContext, endpointUri, EnvironmentVariables.IdentityHeader);
        }

        internal override Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> GetValidationCallback()
        {
            return ValidateServerCertificateCallback;
        }

        private bool ValidateServerCertificateCallback(
            HttpRequestMessage message,
            X509Certificate2 certificate,
            X509Chain chain,
            SslPolicyErrors sslPolicyErrors)
        {
            if (certificate is null)
            {
                return false;
            }

            if (!TryParseSha1Thumbprint(EnvironmentVariables.IdentityServerThumbprint, out byte[] expectedThumbprint))
            {
                return false;
            }

            byte[] certHash = certificate.GetCertHash();
            if (certHash is null || certHash.Length != expectedThumbprint.Length)
            {
                return false;
            }

            return FixedTimeEquals(certHash, expectedThumbprint);
        }

        internal static bool TryParseSha1Thumbprint(string thumbprint, out byte[] thumbprintBytes)
        {
            thumbprintBytes = null;
            if (string.IsNullOrWhiteSpace(thumbprint))
            {
                return false;
            }

            byte[] bytes = new byte[Sha1ThumbprintByteLength];
            int byteIndex = 0;
            int highNibble = -1;

            for (int i = 0; i < thumbprint.Length; i++)
            {
                char c = thumbprint[i];
                if (c == ':' || char.IsWhiteSpace(c))
                {
                    continue;
                }

                int nibble = GetHexValue(c);
                if (nibble < 0)
                {
                    return false;
                }

                if (highNibble < 0)
                {
                    highNibble = nibble;
                }
                else
                {
                    if (byteIndex >= bytes.Length)
                    {
                        return false;
                    }

                    bytes[byteIndex++] = (byte)((highNibble << 4) | nibble);
                    highNibble = -1;
                }
            }

            if (highNibble >= 0 || byteIndex != bytes.Length)
            {
                return false;
            }

            thumbprintBytes = bytes;
            return true;
        }

        private static int GetHexValue(char c)
        {
            if (c >= '0' && c <= '9')
            {
                return c - '0';
            }

            if (c >= 'a' && c <= 'f')
            {
                return c - 'a' + 10;
            }

            if (c >= 'A' && c <= 'F')
            {
                return c - 'A' + 10;
            }

            return -1;
        }

#if !NET
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
#endif
        private static bool FixedTimeEquals(byte[] left, byte[] right)
        {
#if NET
            return CryptographicOperations.FixedTimeEquals(left, right);
#else
            if (left is null || right is null || left.Length != right.Length)
            {
                return false;
            }

            int diff = 0;
            for (int i = 0; i < left.Length; i++)
            {
                diff |= left[i] ^ right[i];
            }

            return diff == 0;
#endif
        }

        private ServiceFabricManagedIdentitySource(RequestContext requestContext, Uri endpoint, string identityHeaderValue) : 
        base(requestContext, ManagedIdentitySource.ServiceFabric)
        {
            _endpoint = endpoint;
            _identityHeaderValue = identityHeaderValue;

            if (requestContext.ServiceBundle.Config.ManagedIdentityId.IsUserAssigned)
            {
                var idType = requestContext.ServiceBundle.Config.ManagedIdentityId.IdType;

                // Service Fabric only supports object ID (principalId) for user-assigned managed identity.
                // ClientId and ResourceId are not supported today. When SF adds support for them,
                // remove or update this check and add the corresponding cases in CreateRequestAsync.
                if (idType != AppConfig.ManagedIdentityIdType.ObjectId)
                {
                    throw MsalServiceExceptionFactory.CreateManagedIdentityException(
                        MsalError.UserAssignedManagedIdentityNotConfigurableAtRuntime,
                        MsalErrorMessage.ManagedIdentityUserAssignedNotConfigurableAtRuntime,
                        null,
                        ManagedIdentitySource.ServiceFabric,
                        null);
                }
            }
        }

        protected override Task<ManagedIdentityRequest> CreateRequestAsync(string resource)
        {
            ManagedIdentityRequest request = new ManagedIdentityRequest(HttpMethod.Get, _endpoint);

            request.Headers["secret"] = _identityHeaderValue;

            request.QueryParameters["api-version"] = ServiceFabricMsiApiVersion;
            request.QueryParameters["resource"] = resource;

            // Service Fabric only supports object ID (sent as 'principalId'). The constructor
            // rejects ClientId/ResourceId for user-assigned identities, so only ObjectId can
            // reach this point.
            if (_requestContext.ServiceBundle.Config.ManagedIdentityId.IdType == AppConfig.ManagedIdentityIdType.ObjectId)
            {
                _requestContext.Logger.Info("[Managed Identity] Adding user assigned object id as principalId to the request.");
                request.QueryParameters[Constants.ServiceFabricManagedIdentityPrincipalId] = _requestContext.ServiceBundle.Config.ManagedIdentityId.UserAssignedId;
            }

            return Task.FromResult(request);
        }
    }
}
