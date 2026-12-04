// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Instance.Discovery;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;

namespace Microsoft.Identity.Client.Instance.Oidc
{
    internal static class OidcRetrieverWithCache
    {
        private static readonly ConcurrentDictionary<string, OidcMetadata> s_cache = new();
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_retrievalLocks = new();

        internal static bool TryGetCachedOidc(string authority, out OidcMetadata configuration)
        {
            return s_cache.TryGetValue(authority, out configuration);
        }

        public static async Task<OidcMetadata> GetOidcAsync(
            string authority,
            RequestContext requestContext)
        {
            if (s_cache.TryGetValue(authority, out OidcMetadata configuration))
            {
                requestContext.Logger.Verbose(() => $"[OIDC Discovery] OIDC discovery found a cached entry for {authority}");
                return configuration;
            }

            SemaphoreSlim retrievalLock = s_retrievalLocks.GetOrAdd(authority, _ => new SemaphoreSlim(1, 1));
            await retrievalLock.WaitAsync(requestContext.UserCancellationToken).ConfigureAwait(false);

            Uri oidcMetadataEndpoint = null;
            try
            {
                // try again in critical section
                if (s_cache.TryGetValue(authority, out configuration))
                {
                    requestContext.Logger.Verbose(() => $"[OIDC Discovery] OIDC discovery found a cached entry for {authority}");
                    return configuration;
                }

                // preserve any query parameters in the authority
                UriBuilder builder = new UriBuilder(authority);
                string existingPath = builder.Path;
                builder.Path = existingPath.TrimEnd('/') + "/" + Constants.WellKnownOpenIdConfigurationPath;

                oidcMetadataEndpoint = builder.Uri;
                var client = new OAuth2Client(requestContext.Logger, requestContext.ServiceBundle.HttpManager, null);
                configuration = await client.DiscoverOidcMetadataAsync(oidcMetadataEndpoint, requestContext).ConfigureAwait(false);

                // Validate the issuer before caching the configuration
                requestContext.Logger.Verbose(() => $"[OIDC Discovery] Validating issuer: {configuration.Issuer} against authority: {authority}");
                ValidateIssuer(new Uri(authority), configuration.Issuer);

                s_cache[authority] = configuration;
                requestContext.Logger.Verbose(() => $"[OIDC Discovery] OIDC discovery retrieved metadata from the network for {authority}");

                return configuration;
            }
            catch (OperationCanceledException) when (requestContext.UserCancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                requestContext.Logger.Error($"[OIDC Discovery] Failed to retrieve OpenID configuration from the OpenID endpoint {authority + Constants.WellKnownOpenIdConfigurationPath} due to {ex}");

                if (ex is MsalServiceException)
                    throw;

                throw new MsalServiceException(
                    "oidc_failure",
                    $"Failed to retrieve OIDC configuration from {oidcMetadataEndpoint}. See inner exception. ",
                    ex);
            }
            finally
            {
                retrievalLock.Release();
            }
        }

        /// <summary>
        /// Validates that the issuer in the OIDC metadata matches the authority.
        /// An issuer is valid if any of the following is true:
        /// 1. Same scheme and host as the authority (path can differ)
        /// 2. The issuer host is a well-known Microsoft authority host (HTTPS only)
        /// 3. For well-known authority hosts, the issuer is a regional variant of a well-known host (HTTPS only)
        /// 4. For other authority hosts, the issuer matches {tenant}.ciamlogin.com patterns
        /// </summary>
        /// <param name="authority">The authority URL.</param>
        /// <param name="issuer">The issuer from the OIDC metadata - the single source of truth.</param>
        /// <exception cref="MsalServiceException">Thrown when issuer validation fails.</exception>
        internal static void ValidateIssuer(Uri authority, string issuer)
        {
            // Normalize both URLs to handle trailing slash differences
            string normalizedAuthority = authority.AbsoluteUri.TrimEnd('/');
            string normalizedIssuer = issuer?.TrimEnd('/');
            // Uri.Host retains the optional DNS root dot, which does not change host eligibility.
            string authorityHost = authority.Host;
            if (authorityHost.EndsWith(".", StringComparison.Ordinal))
            {
                authorityHost = authorityHost.Substring(0, authorityHost.Length - 1);
            }
            bool isKnownMicrosoftAuthority = KnownMetadataProvider.IsKnownEnvironment(authorityHost);

            // OIDC validation: if the issuer's scheme and host match the authority's, consider it valid
            if (!string.IsNullOrEmpty(issuer) && Uri.TryCreate(issuer, UriKind.Absolute, out Uri issuerUri))
            {
                // Rule 1: Same scheme and host
                if (string.Equals(authority.Scheme, issuerUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(authority.Host, issuerUri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Rule 2: The issuer host is a well-known Microsoft authority host (HTTPS only)
                if (string.Equals(issuerUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    KnownMetadataProvider.IsKnownEnvironment(issuerUri.Host))
                {
                    return;
                }

                // Rule 3: Only well-known authority hosts may accept a regional Microsoft issuer.
                if (isKnownMicrosoftAuthority &&
                    string.Equals(issuerUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    string issuerHost = issuerUri.Host;
                    int firstDot = issuerHost.IndexOf('.');
                    if (firstDot > 0 && firstDot < issuerHost.Length - 1)
                    {
                        string hostWithoutRegion = issuerHost.Substring(firstDot + 1);

                        // Regional variant of a well-known host (e.g. westus2.login.microsoft.com)
                        if (KnownMetadataProvider.IsKnownEnvironment(hostWithoutRegion))
                        {
                            return;
                        }
                    }
                }
            }

            // CIAM-specific validation: In a CIAM scenario the issuer is expected to have "{tenant}.ciamlogin.com"
            // as the host, even when using a custom domain.
            string tenant = null;
            try
            {
                tenant = AuthorityInfo.GetFirstPathSegment(authority);
            }
            catch (InvalidOperationException)
            {
                // If no path segments exist, try to extract from hostname (first part)
                var hostParts = authority.Host.Split('.');
                tenant = hostParts.Length > 0 ? hostParts[0] : null;
            }

            // If tenant extraction failed or returned empty, validation fails
            if (!isKnownMicrosoftAuthority && !string.IsNullOrEmpty(tenant))
            {
                // Create a collection of valid CIAM issuer patterns for the tenant
                string[] validCiamPatterns =
                {
                    $"https://{tenant}{Constants.CiamAuthorityHostSuffix}",
                    $"https://{tenant}{Constants.CiamAuthorityHostSuffix}/{tenant}",
                    $"https://{tenant}{Constants.CiamAuthorityHostSuffix}/{tenant}/v2.0"
                };

                // Normalize and check if the issuer matches any of the valid patterns
                if (validCiamPatterns.Any(pattern =>
                    string.Equals(normalizedIssuer, pattern.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }
            }

            // Validation failed
            throw new MsalServiceException(
                MsalError.AuthorityValidationFailed,
                string.Format(MsalErrorMessage.IssuerValidationFailed, authority, issuer));
        }

        // For testing purposes only
        public static void ResetCacheForTest()
        {
            s_cache.Clear();
        }
    }
}
