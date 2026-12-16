// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Http;
using Microsoft.Identity.Client.Http.Retry;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.TelemetryCore;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Core;

namespace Microsoft.Identity.Client.Instance.Discovery
{
    internal class NetworkMetadataProvider : INetworkMetadataProvider
    {
        private const int MaxDiscoveryQueryBytes = 4095;
        private readonly IHttpManager _httpManager;
        private readonly INetworkCacheMetadataProvider _networkCacheMetadataProvider;
        private readonly Uri _userProvidedInstanceDiscoveryUri; // can be null
        private readonly TimeSpan _instanceDiscoveryTimeout;
        internal static readonly TimeSpan DefaultInstanceDiscoveryTimeout = TimeSpan.FromSeconds(10);
        private static readonly IRetryPolicy s_instanceDiscoveryRetryPolicy = new InstanceDiscoveryRetryPolicy();

        public NetworkMetadataProvider(
            IHttpManager httpManager,
            INetworkCacheMetadataProvider networkCacheMetadataProvider,
            Uri userProvidedInstanceDiscoveryUri = null,
            TimeSpan? instanceDiscoveryTimeout = null)
        {
            _httpManager = httpManager ?? throw new ArgumentNullException(nameof(httpManager));
            _networkCacheMetadataProvider = networkCacheMetadataProvider ?? throw new ArgumentNullException(nameof(networkCacheMetadataProvider));
            _userProvidedInstanceDiscoveryUri = userProvidedInstanceDiscoveryUri; // can be null
            _instanceDiscoveryTimeout = instanceDiscoveryTimeout ?? DefaultInstanceDiscoveryTimeout;
        }

        public async Task<InstanceDiscoveryMetadataEntry> GetMetadataAsync(Uri authority, RequestContext requestContext)
        {
            ILoggerAdapter logger = requestContext.Logger;

            string environment = authority.Host;
            InstanceDiscoveryMetadataEntry cachedEntry = _networkCacheMetadataProvider.GetMetadata(environment, logger);
            if (cachedEntry != null)
            {
                logger.Verbose(() => $"[Instance Discovery] The network provider found an entry for {environment}. ");
                return cachedEntry;
            }

            InstanceDiscoveryResponse discoveryResponse = await FetchAllDiscoveryMetadataAsync(authority, requestContext).ConfigureAwait(false);
            CacheInstanceDiscoveryMetadata(discoveryResponse);

            cachedEntry = _networkCacheMetadataProvider.GetMetadata(environment, logger);
            logger.Verbose(() => $"[Instance Discovery] After hitting the discovery endpoint, the network provider found an entry for {environment} ? {cachedEntry != null}. ");

            return cachedEntry;
        }

        private void CacheInstanceDiscoveryMetadata(InstanceDiscoveryResponse instanceDiscoveryResponse)
        {
            foreach (InstanceDiscoveryMetadataEntry entry in instanceDiscoveryResponse.Metadata ?? Enumerable.Empty<InstanceDiscoveryMetadataEntry>())
            {
                foreach (string aliasedEnvironment in entry.Aliases ?? Enumerable.Empty<string>())
                {
                    _networkCacheMetadataProvider.AddMetadata(aliasedEnvironment, entry);
                }
            }
        }

        private async Task<InstanceDiscoveryResponse> FetchAllDiscoveryMetadataAsync(
            Uri authority,
            RequestContext requestContext)
        {
            InstanceDiscoveryResponse discoveryResponse = await SendInstanceDiscoveryRequestAsync(authority, requestContext).ConfigureAwait(false);
            return discoveryResponse;
        }

        private async Task<InstanceDiscoveryResponse> SendInstanceDiscoveryRequestAsync(
          Uri authority,
          RequestContext requestContext)
        {
            var client = new OAuth2Client(requestContext.Logger, _httpManager, mtlsCertificate: null);

            Uri instanceDiscoveryEndpoint = BuildDiscoveryUri(authority, requestContext);

            using (var timeoutCancellationSource = new CancellationTokenSource(_instanceDiscoveryTimeout))
            using (var linkedCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(
                requestContext.UserCancellationToken,
                timeoutCancellationSource.Token))
            {
                InstanceDiscoveryResponse discoveryResponse = await client
                    .DiscoverAadInstanceAsync(
                        instanceDiscoveryEndpoint,
                        requestContext,
                        linkedCancellationSource.Token,
                        s_instanceDiscoveryRetryPolicy)
                    .ConfigureAwait(false);

                return discoveryResponse;
            }
        }

        private Uri ComputeHttpEndpoint(Uri authority, RequestContext requestContext)
        {
            if (_userProvidedInstanceDiscoveryUri != null)
            {
                return _userProvidedInstanceDiscoveryUri;
            }

            string discoveryHost = KnownMetadataProvider.IsKnownEnvironment(authority.Host) ?
                authority.Host :
                AadAuthority.DefaultTrustedHost;

            string instanceDiscoveryEndpoint = $"https://{discoveryHost}/common/discovery/instance";
            if (string.Equals(discoveryHost, authority.Host, StringComparison.OrdinalIgnoreCase))
            {
                instanceDiscoveryEndpoint = UriBuilderExtensions.GetHttpsUriWithOptionalPort(
                    instanceDiscoveryEndpoint,
                    authority.Port);
            }

            requestContext.Logger.InfoPii(
                () => $"Fetching instance discovery from the network from host {discoveryHost}. Endpoint {instanceDiscoveryEndpoint}. ",
                () => $"Fetching instance discovery from the network from host {discoveryHost}. ");

            return new Uri(instanceDiscoveryEndpoint);
        }

        private Uri BuildDiscoveryUri(Uri authority, RequestContext requestContext)
        {
            string tenant = authority.AbsolutePath.Split('/')[1];
            // Reject obviously oversized input before constructing or escaping a nested URI.
            ValidateQueryLength(tenant.Length);

            string authorizeEndpoint = UriBuilderExtensions.GetHttpsUriWithOptionalPort(
                authority.Host, tenant, "oauth2/v2.0/authorize", authority.Port);
            var endpoint = new UriBuilder(ComputeHttpEndpoint(authority, requestContext));
            endpoint.AppendQueryParameters($"api-version=1.1&authorization_endpoint={CoreHelpers.UrlEncode(authorizeEndpoint)}");

            // The escaped query is ASCII. Exclude the leading '?' from the byte count.
            ValidateQueryLength(endpoint.Query.Length - 1);
            return endpoint.Uri;
        }

        private static void ValidateQueryLength(int length)
        {
            if (length > MaxDiscoveryQueryBytes)
            {
                throw new MsalClientException(MsalError.InstanceDiscoveryQueryTooLong,
                    "The instance discovery query exceeds the supported length.");
            }
        }

        private sealed class InstanceDiscoveryRetryPolicy : IRetryPolicy
        {
            public Task<bool> PauseForRetryAsync(
                HttpResponse response,
                Exception exception,
                int retryCount,
                ILoggerAdapter logger,
                CancellationToken retryDelayCancellationToken)
            {
                return Task.FromResult(false);
            }
        }

    }
}
