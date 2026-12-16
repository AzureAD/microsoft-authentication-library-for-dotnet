// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Http;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Region;

namespace Microsoft.Identity.Client.Instance.Discovery
{
    /// <summary>
    /// Priority order of metadata providers: 
    /// 
    /// If user provided metadata via <see cref="AbstractApplicationBuilder{T}.WithInstanceDiscoveryMetadata(string)"/> use it exclusively. Otherwise:
    /// 
    /// 1. Static cache (this is populated from the network)
    /// 2. Well-known cache if all environments present in the token cache are known (this is hard-coded into MSAL)
    /// 3. Cache stored in token cache (Not currently implemented)
    /// 4. AAD discovery endpoint. When validation is required, propagate explicit "invalid_instance" errors.
    /// 5. For other failures or missing matches, use built-in metadata if available.
    /// 6. Unknown authorities require matching metadata when validation is enabled or forced.
    ///    Otherwise, use the authority itself for this request only, without caching it.
    /// 
    /// Spec: https://identitydivision.visualstudio.com/DevEx/_git/AuthLibrariesApiReview?path=%2FInstance%20Discovery%20Caching%2Fdesktop_web_caching.md
    /// </summary>
    internal class InstanceDiscoveryManager : IInstanceDiscoveryManager
    {
        private readonly IHttpManager _httpManager;
        private readonly IUserMetadataProvider _userMetadataProvider;
        private readonly IKnownMetadataProvider _knownMetadataProvider;
        private readonly INetworkCacheMetadataProvider _networkCacheMetadataProvider;
        private readonly INetworkMetadataProvider _networkMetadataProvider;
        private readonly IRegionDiscoveryProvider _regionDiscoveryProvider;

        public InstanceDiscoveryManager(
          IHttpManager httpManager,
          InstanceDiscoveryResponse userProvidedInstanceDiscoveryResponse = null,
          Uri userProvidedInstanceDiscoveryUri = null) :
            this(
                httpManager,                
                userProvidedInstanceDiscoveryResponse != null ? new UserMetadataProvider(userProvidedInstanceDiscoveryResponse) : null,
                userProvidedInstanceDiscoveryUri,
                null, null, null, null)
        {
        }

        public /* public for test */ InstanceDiscoveryManager(
            IHttpManager httpManager,
            IUserMetadataProvider userMetadataProvider = null,
            Uri userProvidedInstanceDiscoveryUri = null,
            IKnownMetadataProvider knownMetadataProvider = null,
            INetworkCacheMetadataProvider networkCacheMetadataProvider = null,
            INetworkMetadataProvider networkMetadataProvider = null,
            IRegionDiscoveryProvider regionDiscoveryProvider = null)
        {
            _httpManager = httpManager ?? throw new ArgumentNullException(nameof(httpManager));

            _userMetadataProvider = userMetadataProvider;
            _knownMetadataProvider = knownMetadataProvider ?? new KnownMetadataProvider();
            _networkCacheMetadataProvider = networkCacheMetadataProvider ?? new NetworkCacheMetadataProvider();

            _networkMetadataProvider = networkMetadataProvider ??
                new NetworkMetadataProvider(
                    _httpManager,
                    _networkCacheMetadataProvider,
                    userProvidedInstanceDiscoveryUri);

            _regionDiscoveryProvider = regionDiscoveryProvider ??
                new RegionAndMtlsDiscoveryProvider(_httpManager);

            
        }

        public InstanceDiscoveryMetadataEntry GetMetadataEntryAvoidNetwork(
            AuthorityInfo authorityInfo,
            RequestContext requestContext)
        {
            string environment = authorityInfo.Host;
            InstanceDiscoveryMetadataEntry entry = null;
            if (requestContext.ServiceBundle.Config.IsInstanceDiscoveryEnabled)
            {
                entry = _networkCacheMetadataProvider.GetMetadata(environment, requestContext.Logger) ??
                    _knownMetadataProvider.GetMetadata(environment, null, requestContext.Logger);
            }
            if (entry == null)
            {
                requestContext.Logger.Info(() => $"Skipping Instance discovery for {authorityInfo.AuthorityType} authority and use single authority.");
                entry = CreateEntryForSingleAuthority(authorityInfo.CanonicalAuthority);
            }
            return entry;
        }

        public async Task<InstanceDiscoveryMetadataEntry> GetMetadataEntryTryAvoidNetworkAsync(
            AuthorityInfo authorityInfo,
            IEnumerable<string> existingEnvironmentsInCache,
            RequestContext requestContext)
        {
            string environment = authorityInfo.Host;

            if (authorityInfo.IsInstanceDiscoverySupported)
            {
                InstanceDiscoveryMetadataEntry entry =
                    // if user provided metadata but entry is not found, fail fast
                    _userMetadataProvider?.GetMetadataOrThrow(environment, requestContext.Logger) ??
                    await _regionDiscoveryProvider.GetMetadataAsync(authorityInfo.CanonicalAuthority, requestContext).ConfigureAwait(false);

                //Check if instance discovery endpoint is disabled
                if (entry == null && requestContext.ServiceBundle.Config.IsInstanceDiscoveryEnabled)
                {
                    entry = _networkCacheMetadataProvider.GetMetadata(environment, requestContext.Logger) ??
                    _knownMetadataProvider.GetMetadata(environment, existingEnvironmentsInCache, requestContext.Logger) ??
                    await GetMetadataEntryAsync(authorityInfo, requestContext).ConfigureAwait(false);
                }
                if (entry == null)
                {
                    requestContext.Logger.Info(() => $"Skipping Instance discovery for {authorityInfo.AuthorityType} authority because it is not enabled.");
                    entry = CreateEntryForSingleAuthority(authorityInfo.CanonicalAuthority);
                }

                return entry;
            }
            else
            {
                requestContext.Logger.Info(() => $"Skipping Instance discovery for {authorityInfo.AuthorityType} authority because it is not supported.");
                return await GetMetadataEntryAsync(authorityInfo, requestContext).ConfigureAwait(false);
            }
        }

        public async Task<InstanceDiscoveryMetadataEntry> GetMetadataEntryAsync(
            AuthorityInfo authorityInfo,
            RequestContext requestContext, 
            bool forceValidation = false)
        {
            Uri authorityUri = authorityInfo.CanonicalAuthority;
            string environment = authorityInfo.Host;

            if (authorityInfo.IsInstanceDiscoverySupported)
            {
                var entry = _userMetadataProvider?.GetMetadataOrThrow(environment, requestContext.Logger);

                //Check if instance discovery endpoint is disabled
                if (entry is null && !forceValidation && !requestContext.ServiceBundle.Config.IsInstanceDiscoveryEnabled)
                {
                    //Check if regional discovery provider returns an entry. Regional should not be affected by the disabling of instance discovery endpoint.
                    entry = await _regionDiscoveryProvider.GetMetadataAsync(authorityUri, requestContext).ConfigureAwait(false);

                    if (entry == null)
                    {
                        requestContext.Logger.Info("[Instance Discovery] Skipping Instance discovery because it is disabled. ");
                        return CreateEntryForSingleAuthority(authorityUri);
                    }
                }

                bool validateAuthority = forceValidation || authorityInfo.ValidateAuthority;
                InstanceDiscoveryMetadataEntry validatedEntry = null;
                if (entry is null && forceValidation)
                {
                    // only the network provider does validation
                    validatedEntry = await FetchNetworkMetadataOrFallbackAsync(requestContext, authorityUri, validateAuthority).ConfigureAwait(false);
                }

                requestContext.Logger.Info("[Instance Discovery] Instance discovery is enabled and will be performed");
                entry ??= await _regionDiscoveryProvider.GetMetadataAsync(authorityUri, requestContext).ConfigureAwait(false) ??
                          validatedEntry ??
                          await FetchNetworkMetadataOrFallbackAsync(requestContext, authorityUri, validateAuthority).ConfigureAwait(false);

                return entry;
            }
            else
            {
                requestContext.Logger.Info("[Instance Discovery] Skipping Instance discovery for non-AAD authority. ");
                return CreateEntryForSingleAuthority(authorityUri);
            }
        }

        private async Task<InstanceDiscoveryMetadataEntry> FetchNetworkMetadataOrFallbackAsync(
            RequestContext requestContext,
            Uri authorityUri,
            bool validateAuthority)
        {
            try
            {
                var metadata = await _networkMetadataProvider.GetMetadataAsync(authorityUri, requestContext).ConfigureAwait(false);
                if (metadata is not null)
                {
                    return metadata;
                }
            }
            catch (MsalServiceException ex) when (ex.ErrorCode == MsalError.InvalidInstance)
            {
                if (!validateAuthority)
                {
                    requestContext.Logger.Info($"[Instance Discovery] Skipping Instance discovery as validate authority is set to false. {ex}");
                    return CreateEntryForSingleAuthority(authorityUri);
                }

                requestContext.Logger.Error($"[Instance Discovery] Instance discovery failed - invalid instance! ");
                throw;
            }
            catch (OperationCanceledException) when (requestContext.UserCancellationToken.IsCancellationRequested)
            {
                requestContext.Logger.Info("[Instance Discovery] Instance discovery was canceled by the caller. ");
                throw;
            }
            catch (Exception)
            {
                var fallback = GetDiscoveryFallback(requestContext, authorityUri, validateAuthority);
                if (fallback is null)
                {
                    throw;
                }

                requestContext.Logger.Warning("[Instance Discovery] Using fallback metadata after discovery failed.");
                return fallback;
            }

            return GetDiscoveryFallback(requestContext, authorityUri, validateAuthority) ??
                throw new MsalServiceException(MsalError.InvalidInstance, "Instance discovery returned no matching authority metadata.");
        }

        private InstanceDiscoveryMetadataEntry GetDiscoveryFallback(RequestContext requestContext, Uri authorityUri, bool validateAuthority)
        {
            var known = _knownMetadataProvider.GetMetadata(authorityUri.Host, Enumerable.Empty<string>(), requestContext.Logger);
            if (known is not null)
            {
                _networkCacheMetadataProvider.AddMetadata(authorityUri.Host, known);
                return known;
            }

            // A validation opt-out applies only to this request, not to the shared cache.
            return validateAuthority
                ? null
                : CreateEntryForSingleAuthority(authorityUri);
        }

        internal void AddTestValueToStaticProvider(string environment, InstanceDiscoveryMetadataEntry entry)
        {
            _networkCacheMetadataProvider.AddMetadata(environment, entry);
        }

        private static InstanceDiscoveryMetadataEntry CreateEntryForSingleAuthority(Uri authority)
        {
            return new InstanceDiscoveryMetadataEntry()
            {
                Aliases = new[] { authority.Host },
                PreferredCache = authority.Host,
                PreferredNetwork = authority.Host
            };
        }
    }
}
