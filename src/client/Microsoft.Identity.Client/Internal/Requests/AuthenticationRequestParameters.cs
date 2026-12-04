// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.AuthScheme;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Instance;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.TelemetryCore.Internal.Events;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.Internal.Requests
{
    /// <summary>
    /// This class is responsible for merging app level and request level parameters. 
    /// Not all parameters need to be merged - app level parameters can be accessed via AppConfig property
    /// </summary>
    internal class AuthenticationRequestParameters
    {
        private readonly IServiceBundle _serviceBundle;
        private readonly AcquireTokenCommonParameters _commonParameters;
        private string _loginHint;
        private Lazy<string> _claimsAndClientCapabilities;

        public AuthenticationRequestParameters(
            IServiceBundle serviceBundle,
            ITokenCacheInternal tokenCache,
            AcquireTokenCommonParameters commonParameters,
            RequestContext requestContext,
            Authority initialAuthority,
            string homeAccountId = null,
            SortedList<string, string> cacheKeyComponents = null)
        {
            _serviceBundle = serviceBundle;
            _commonParameters = commonParameters;
            RequestContext = requestContext;

            CacheSessionManager = new CacheSessionManager(tokenCache, this);
            Scope = IsIdJagRequest
                ? new HashSet<string>(commonParameters.Scopes ?? Array.Empty<string>(), StringComparer.Ordinal)
                : ScopeHelper.CreateScopeSet(commonParameters.Scopes);
            RedirectUri = new Uri(serviceBundle.Config.RedirectUri);
            AuthorityManager = new AuthorityManager(RequestContext, initialAuthority);

            // it is important to copy the values from the config to the request, so that the request can be modified
            // https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/5108 
            if (serviceBundle.Config.ExtraQueryParameters is null)
            {
                ExtraQueryParameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                ExtraQueryParameters = new Dictionary<string, string>(
                    serviceBundle.Config.ExtraQueryParameters, 
                    StringComparer.OrdinalIgnoreCase);
            }

            // Copy in call-specific query parameters.
            if (commonParameters.ExtraQueryParameters != null)
            {
                foreach (KeyValuePair<string, string> kvp in commonParameters.ExtraQueryParameters)
                {
                    ExtraQueryParameters[kvp.Key] = kvp.Value;
                }
            }

            ValidateIdJagQueryParameters(ExtraQueryParameters.Keys);

            HomeAccountId = homeAccountId;
            CacheKeyComponents = cacheKeyComponents;
            if (cacheKeyComponents is not null)
            {
                foreach (string key in cacheKeyComponents.Keys)
                {
                    if (key.StartsWith(Constants.IdJagCacheKeyPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException("The msal.id_jag. cache key namespace is reserved.", nameof(cacheKeyComponents));
                    }
                }
            }
            AccessTokenCacheKeyComponents = cacheKeyComponents;
            if (IsIdJagRequest)
            {
                AccessTokenCacheKeyComponents = new SortedList<string, string>(StringComparer.Ordinal);
                if (cacheKeyComponents is not null)
                {
                    foreach (KeyValuePair<string, string> component in cacheKeyComponents)
                    {
                        if (!string.Equals(component.Key, Constants.CallerSdkIdKey, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(component.Key, Constants.CallerSdkVersionKey, StringComparison.OrdinalIgnoreCase))
                        {
                            AccessTokenCacheKeyComponents.Add(component.Key, component.Value);
                        }
                    }
                }
                // Distinguish the ID-JAG grant kind from OAuth token_type, which remains Bearer.
                AccessTokenCacheKeyComponents.Add(Constants.IdJagTokenTypeCacheKey, Constants.IdJagTokenType);
                // The audience identifies the resource authorization server (RAS) that redeems the grant.
                AccessTokenCacheKeyComponents.Add(Constants.IdJagAudienceCacheKey, IdJagAudience);
                // The optional resource identifies the downstream API, not the RAS audience.
                AccessTokenCacheKeyComponents.Add(Constants.IdJagResourceCacheKey, IdJagResource ?? string.Empty);
            }
            PartitionRefreshToken = commonParameters.PartitionRefreshToken;

            // Defer JSON merge to first access — cache hits never read ClaimsAndClientCapabilities,
            // so we avoid parsing on the hot path.
            _claimsAndClientCapabilities = new Lazy<string>(() =>
                ClaimsHelper.GetMergedClaimsAndClientCapabilities(
                    ClaimsHelper.MergeClaimsObjects(_commonParameters.Claims, _commonParameters.ClientClaims),
                    _serviceBundle.Config.ClientCapabilities));
        }

        public ApplicationConfiguration AppConfig => _serviceBundle.Config;

        public ApiEvent.ApiIds ApiId => _commonParameters.ApiId;

        public RequestContext RequestContext { get; }

        #region Authority

        public AuthorityManager AuthorityManager { get; set; }

        /// <summary>
        /// Authority is the URI used by MSAL for communication and storage
        /// During a request it can be updated: 
        /// - with the preferred environment
        /// - with actual tenant
        /// </summary>
        public Authority Authority => AuthorityManager.Authority;

        public AuthorityInfo AuthorityInfo => AuthorityManager.Authority.AuthorityInfo;

        public AuthorityInfo AuthorityOverride => _commonParameters.AuthorityOverride;

        #endregion

        public ICacheSessionManager CacheSessionManager { get; }
        public HashSet<string> Scope { get; }
        public Uri RedirectUri { get; set; }

        public IDictionary<string, string> ExtraQueryParameters { get; }

        public IDictionary<string, string> ExtraBodyParametersSync => _commonParameters.ExtraBodyParametersSync;

        public string ClaimsAndClientCapabilities => _claimsAndClientCapabilities.Value;

        public Guid CorrelationId => _commonParameters.CorrelationId;

        public X509Certificate2 MtlsCertificate
        {
            get => _commonParameters.MtlsCertificate;
            internal set => _commonParameters.MtlsCertificate = value;
        }

        public bool IsMtlsPopRequested => _commonParameters.IsMtlsPopRequested;
        public string IdJagAudience => _commonParameters.IdJagAudience;
        public string IdJagResource => _commonParameters.IdJagResource;
        public bool IsIdJagRequest => IdJagAudience is not null;

        internal void ValidateIdJagQueryParameters(IEnumerable<string> parameterNames)
        {
            if (!IsIdJagRequest)
            {
                return;
            }

            foreach (string key in parameterNames)
            {
                if (IsIdJagGrantParameter(key, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("ID-JAG parameters cannot also be supplied as extra query parameters.");
                }
            }
        }

        internal static bool IsIdJagGrantParameter(string key, StringComparison comparison)
        {
            return string.Equals(key, OAuth2Parameter.RequestedTokenType, comparison) ||
                string.Equals(key, OAuth2Parameter.GrantType, comparison) ||
                string.Equals(key, OAuth2Parameter.Scope, comparison) ||
                string.Equals(key, OAuth2Parameter.IdJagScope, comparison) ||
                string.Equals(key, OAuth2Parameter.IdJagResource, comparison) ||
                string.Equals(key, "audience", comparison) ||
                string.Equals(key, OAuth2Parameter.Resource, comparison);
        }

        public bool PreferMsiV2 => _commonParameters.PreferMsiV2;
        public MtlsBindingStrength MtlsPopMinStrength => _commonParameters.MtlsPopMinStrength;
        public bool? SendOfflineAccessScope => _commonParameters.SendOfflineAccessScope;

        /// <summary>
        /// The certificate resolved and used for client authentication (if certificate-based authentication was used).
        /// This is set during the token request when the certificate is resolved.
        /// </summary>
        public X509Certificate2 ResolvedCertificate { get; set; }

        /// <summary>
        /// Indicates if the user configured claims via .WithClaims. Not affected by Client Capabilities
        /// </summary>
        /// <remarks>If user configured claims, request should bypass cache</remarks>
        public string Claims
        {
            get
            {
                return _commonParameters.Claims;
            }
        }

        private IAuthenticationOperation _requestOverrideScheme;

        /// <summary>
        /// Effective authentication operation (scheme) for this request.
        /// Defaults to the app's configured operation unless a request-scoped override is applied.
        /// </summary>
        public IAuthenticationOperation AuthenticationScheme
        {
            get => _requestOverrideScheme ?? _commonParameters.AuthenticationOperation;
            internal set => _requestOverrideScheme = value;
        }

        public IEnumerable<string> PersistedCacheParameters => _commonParameters.AdditionalCacheParameters;

        public SortedList<string, string> CacheKeyComponents {get; private set; }

        public SortedList<string, string> AccessTokenCacheKeyComponents { get; private set; }

        internal X509Certificate2 CertificateForCacheAssociation { get; private set; }

        internal void AssociateTokenWithCertificate(X509Certificate2 certificate)
        {
            CertificateForCacheAssociation = certificate;
            CacheKeyComponents ??= new SortedList<string, string>(StringComparer.Ordinal);
            CacheKeyComponents[Constants.CertSerialNumber] = certificate.SerialNumber;
                AccessTokenCacheKeyComponents ??= CacheKeyComponents;
                AccessTokenCacheKeyComponents[Constants.CertSerialNumber] = certificate.SerialNumber;
        }

        public bool PartitionRefreshToken { get; private set; }

        #region TODO REMOVE FROM HERE AND USE FROM SPECIFIC REQUEST PARAMETERS
        // TODO: ideally, these can come from the particular request instance and not be in RequestBase since it's not valid for all requests.

        // This should be set on a per-application basis, but can be overridden on a per-request basis should it be needed. 
        public bool SendX5C { get; set; }

        public string LoginHint
        {
            get
            {
                if (string.IsNullOrEmpty(_loginHint) && Account != null)
                {
                    return Account.Username;
                }

                return _loginHint;
            }

            set => _loginHint = value;
        }
        public IAccount Account { get; set; }

        public string HomeAccountId { get; }

        /// <summary>
        /// If set, MSAL should add the key / value pairs from the provider to the token endpoint instead of generating a client assertion
        /// </summary>
        public IList<Func<OnBeforeTokenRequestData, Task>> OnBeforeTokenRequestHandler { get => _commonParameters.OnBeforeTokenRequestHandler; }

        public IDictionary<string, string> ExtraHttpHeaders => _commonParameters.ExtraHttpHeaders;

        public bool IsClientCredentialRequest => ApiId == ApiEvent.ApiIds.AcquireTokenForClient;

        public PoPAuthenticationConfiguration PopAuthenticationConfiguration => _commonParameters.PopAuthenticationConfiguration;

        /// <remarks>
        /// User assertion is null when <see cref="ILongRunningWebApi.AcquireTokenInLongRunningProcess"/> is called.
        /// </remarks>
        public UserAssertion UserAssertion { get; set; }

        /// <summary>
        /// User-provided cache key for long-running OBO flow.
        /// </summary>
        public string LongRunningOboCacheKey { get; set; }

        public KeyValuePair<string, string>? CcsRoutingHint { get; set; }

        public string FmiPathSuffix => _commonParameters.FmiPathSuffix;

        public string ClientAssertionFmiPath => _commonParameters.ClientAssertionFmiPath;
        #endregion

        public string ExtraClientAssertionClaims => _commonParameters.ExtraClientAssertionClaims;

        /// <summary>
        /// Optional caller-supplied delegate that adds extra tags to the OpenTelemetry metrics MSAL records
        /// for this request. Configured via <c>WithOtelTagsEnricher</c>.
        /// </summary>
        public Action<ExecutionResult, IList<KeyValuePair<string, object>>> OtelTagsEnricher => _commonParameters.OtelTagsEnricher;

        public void LogParameters()
        {
            var logger = RequestContext.Logger;

            if (logger.IsInfoOrVerboseEnabled())
            {

                // Create PII enabled string builder
                var builder = new StringBuilder(
                    Environment.NewLine + "=== Request Data ===" + Environment.NewLine + "Authority Provided? - " +
                    (Authority != null) + Environment.NewLine);
                builder.AppendLine("Client Id - " + AppConfig.ClientId);
                builder.AppendLine("Scopes - " + Scope?.AsSingleString());
                builder.AppendLine("Redirect Uri - " + RedirectUri?.OriginalString);
                builder.AppendLine("Extra Query Params Keys (space separated) - " + ExtraQueryParameters.Keys.AsSingleString());
                builder.AppendLine("ClaimsAndClientCapabilities - " + ClaimsAndClientCapabilities);
                builder.AppendLine("Authority - " + AuthorityInfo?.CanonicalAuthority);
                builder.AppendLine("ApiId - " + ApiId);
                builder.AppendLine("IsConfidentialClient - " + AppConfig.IsConfidentialClient);
                builder.AppendLine("SendX5C - " + SendX5C);
                builder.AppendLine("LoginHint - " + LoginHint);
                builder.AppendLine("IsBrokerConfigured - " + AppConfig.IsBrokerEnabled);
                builder.AppendLine("HomeAccountId - " + HomeAccountId);
                builder.AppendLine("CorrelationId - " + CorrelationId);
                builder.AppendLine("UserAssertion set: " + (UserAssertion != null));
                builder.AppendLine("LongRunningOboCacheKey set: " + !string.IsNullOrWhiteSpace(LongRunningOboCacheKey));
                builder.AppendLine("Region configured: " + AppConfig.AzureRegion);
                builder.AppendLine("FMI Path: " + FmiPathSuffix);
                builder.AppendLine("Credential FMI Path: " + ClientAssertionFmiPath);

                string messageWithPii = builder.ToString();

                // Create no PII enabled string builder
                builder = new StringBuilder(
                    Environment.NewLine + "=== Request Data ===" +
                    Environment.NewLine + "Authority Provided? - " + (Authority != null) +
                    Environment.NewLine);
                builder.AppendLine("Scopes - " + Scope?.AsSingleString());
                builder.AppendLine("Extra Query Params Keys (space separated) - " + ExtraQueryParameters.Keys.AsSingleString());
                builder.AppendLine("ApiId - " + ApiId);
                builder.AppendLine("IsConfidentialClient - " + AppConfig.IsConfidentialClient);
                builder.AppendLine("SendX5C - " + SendX5C);
                builder.AppendLine("LoginHint ? " + !string.IsNullOrEmpty(LoginHint));
                builder.AppendLine("IsBrokerConfigured - " + AppConfig.IsBrokerEnabled);
                builder.AppendLine("HomeAccountId - " + !string.IsNullOrEmpty(HomeAccountId));
                builder.AppendLine("CorrelationId - " + CorrelationId);
                builder.AppendLine("UserAssertion set: " + (UserAssertion != null));
                builder.AppendLine("LongRunningOboCacheKey set: " + !string.IsNullOrWhiteSpace(LongRunningOboCacheKey));
                builder.AppendLine("Region configured: " + AppConfig.AzureRegion);
                builder.AppendLine("FMI Path: " + FmiPathSuffix);
                builder.AppendLine("Credential FMI Path: " + ClientAssertionFmiPath);

                logger.InfoOrVerbosePii(messageWithPii, builder.ToString());
            }
        }
    }
}
