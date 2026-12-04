// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Instance;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.Internal.Requests;
using Microsoft.Identity.Client.Kerberos;
using Microsoft.Identity.Client.OAuth2.Throttling;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.TelemetryCore;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.OAuth2
{
    /// <summary>
    /// Responsible for talking to the /token endpoint
    /// </summary>
    internal class TokenClient
    {
        private readonly AuthenticationRequestParameters _requestParams;
        private readonly IServiceBundle _serviceBundle;
        private readonly OAuth2Client _oAuth2Client;

        public TokenClient(AuthenticationRequestParameters requestParams)
        {
            _requestParams = requestParams ?? throw new ArgumentNullException(nameof(requestParams));
            _serviceBundle = _requestParams.RequestContext.ServiceBundle;

            _oAuth2Client = new OAuth2Client(
               _serviceBundle.ApplicationLogger,
               _serviceBundle.HttpManager,
               requestParams.MtlsCertificate);
        }

        public async Task<MsalTokenResponse> SendTokenRequestAsync(
            IDictionary<string, string> additionalBodyParameters,
            string scopeOverride = null,
            string tokenEndpointOverride = null,
            CancellationToken cancellationToken = default)
        {
            using (_requestParams.RequestContext.Logger.LogMethodDuration())
            {
                cancellationToken.ThrowIfCancellationRequested();

                string tokenEndpoint = tokenEndpointOverride;
                if (tokenEndpoint == null)
                {
                    tokenEndpoint = await _requestParams.Authority.GetTokenEndpointAsync(_requestParams.RequestContext).ConfigureAwait(false);
                }

                Debug.Assert(_requestParams.RequestContext.ApiEvent != null, "The Token Client must only be called by requests.");
                _requestParams.RequestContext.ApiEvent.TokenEndpoint = tokenEndpoint;

                string scopes = _requestParams.IsIdJagRequest
                    ? GetDefaultScopes(new HashSet<string> { _requestParams.IdJagAudience + "/.default" })
                    : !string.IsNullOrEmpty(scopeOverride) ? scopeOverride : GetDefaultScopes(_requestParams.Scope);

                if (_requestParams.SendOfflineAccessScope is false)
                {
                    scopes = string.Join(" ", scopes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(s => !string.Equals(s, OAuth2Value.ScopeOfflineAccess, StringComparison.OrdinalIgnoreCase)));
                }

                await AddBodyParamsAndHeadersAsync(additionalBodyParameters, scopes, tokenEndpoint, cancellationToken).ConfigureAwait(false);

                AddThrottlingHeader();

                _serviceBundle.ThrottlingManager.TryThrottle(_requestParams, _oAuth2Client.GetBodyParameters());

                MsalTokenResponse response;
                try
                {
                    response = await SendHttpAndClearTelemetryAsync(tokenEndpoint, _requestParams.RequestContext.Logger)
                        .ConfigureAwait(false);
                }
                catch (MsalServiceException e)
                {
                    _serviceBundle.ThrottlingManager.RecordException(_requestParams, _oAuth2Client.GetBodyParameters(), e);
                    throw;
                }

                if (_requestParams.IsIdJagRequest)
                {
                    response.Scope = response.IdJagScope ?? _requestParams.Scope.AsSingleString();
                }
                else if (string.IsNullOrEmpty(response.Scope))
                {
                    response.Scope = _requestParams.Scope.AsSingleString();
                    _requestParams.RequestContext.Logger.Info(
                        "ScopeSet was missing from the token response, so using developer provided scopes in the result. ");
                }

                if (string.IsNullOrEmpty(response.TokenType))
                {
                    throw new MsalClientException(MsalError.AccessTokenTypeMissing, MsalErrorMessage.AccessTokenTypeMissing);
                }

                if (!string.Equals(
                        response.TokenType,
                        _requestParams.AuthenticationScheme.AccessTokenType,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new MsalClientException(
                        MsalError.TokenTypeMismatch,
                        MsalErrorMessage.TokenTypeMismatch(
                            _requestParams.AuthenticationScheme.AccessTokenType,
                            response.TokenType));
                }

                return response;
            }
        }

        /// <summary>
        /// A client side library needs to communicate to the server side that 
        /// it has implemented enforcement of HTTP 429 and Retry-After header.
        /// Because if the server-side detects loops, then it can break the loop by sending 
        /// either HTTP 429 or Retry-After header with a different HTTP status.
        /// Right now, the server side breaks the loops by invalid_grant response, 
        /// which breaks protocol under some condition and also causes unexplained prompt.
        /// </summary>
        private void AddThrottlingHeader()
        {
            _oAuth2Client.AddHeader(
                ThrottleCommon.ThrottleRetryAfterHeaderName,
                ThrottleCommon.ThrottleRetryAfterHeaderValue);
        }

        private async Task AddBodyParamsAndHeadersAsync(
            IDictionary<string, string> additionalBodyParameters,
            string scopes,
            string tokenEndpoint,
            CancellationToken cancellationToken)
        {
            _oAuth2Client.AddBodyParameter(OAuth2Parameter.ClientId, _requestParams.AppConfig.ClientId);

            // credentialToUse can be null, e.g. for public client apps (no client credential configured).
            IClientCredential credentialToUse = _serviceBundle.Config.ClientCredential;

            _requestParams.ResolvedCertificate = null;
            if (credentialToUse != null)
            {
                using (_requestParams.RequestContext.Logger.LogBlockDuration("[TokenClient] Resolving credential material"))
                {
                    CredentialMaterial material = await CredentialMaterialResolver.ResolveAsync(
                        credentialToUse,
                        _requestParams,
                        tokenEndpoint,
                        cancellationToken).ConfigureAwait(false);

                    foreach (var kvp in material.TokenRequestParameters)
                    {
                        _oAuth2Client.AddBodyParameter(kvp.Key, kvp.Value);
                    }

                    if (material.ResolvedCertificate != null)
                    {
                        _requestParams.ResolvedCertificate = material.ResolvedCertificate;
                    }
                }
            }

            _oAuth2Client.AddBodyParameter(OAuth2Parameter.Scope, scopes);

            _oAuth2Client.AddBodyParameter(OAuth2Parameter.Claims, _requestParams.ClaimsAndClientCapabilities);

            foreach (var kvp in additionalBodyParameters)
            {
                _oAuth2Client.AddBodyParameter(kvp.Key, kvp.Value);
            }

            foreach (var kvp in _requestParams.AuthenticationScheme.GetTokenRequestParams())
            {
                _oAuth2Client.AddBodyParameter(kvp.Key, kvp.Value);
            }

            if (_requestParams.IsIdJagRequest)
            {
                _oAuth2Client.AddBodyParameter(OAuth2Parameter.RequestedTokenType, Constants.IdJagTokenType);
                _oAuth2Client.AddBodyParameter(OAuth2Parameter.IdJagScope, _requestParams.Scope.AsSingleString());
                _oAuth2Client.AddBodyParameter(OAuth2Parameter.IdJagResource, _requestParams.IdJagResource);
            }

            if (!string.IsNullOrEmpty(_requestParams.FmiPathSuffix))
            {
                _oAuth2Client.AddBodyParameter(OAuth2Parameter.FmiPath, _requestParams.FmiPathSuffix);
            }

            if (_requestParams.ExtraBodyParametersSync != null)
            {
                foreach (var parameter in _requestParams.ExtraBodyParametersSync)
                {
                    _oAuth2Client.AddBodyParameter(parameter);
                }
            }

            _oAuth2Client.AddHeader(
                TelemetryConstants.XClientCurrentTelemetry,
                _serviceBundle.HttpTelemetryManager.GetCurrentRequestHeader(
                    _requestParams.RequestContext.ApiEvent));

            //Signaling that the client can perform PKey Auth on supported platforms
            if (DeviceAuthHelper.CanOSPerformPKeyAuth())
            {
                _oAuth2Client.AddHeader(PKeyAuthConstants.DeviceAuthHeaderName, PKeyAuthConstants.DeviceAuthHeaderValue);
            }

            AddExtraHttpHeaders();
        }

        private void AddExtraHttpHeaders()
        {
            if (_requestParams.ExtraHttpHeaders != null)
            {
                foreach (KeyValuePair<string, string> pair in _requestParams.ExtraHttpHeaders)
                {
                    if (!string.IsNullOrEmpty(pair.Key) &&
                        !string.IsNullOrEmpty(pair.Value))
                    {
                        _oAuth2Client.AddHeader(pair.Key, pair.Value);
                    }
                }
            }
        }

        public void AddHeaderToClient(string name, string value)
        {
            _oAuth2Client.AddHeader(name, value);
        }

        private async Task<MsalTokenResponse> SendHttpAndClearTelemetryAsync(string tokenEndpoint, Core.ILoggerAdapter logger)
        {
            UriBuilder builder = new UriBuilder(tokenEndpoint);
            builder.AppendQueryParameters(_requestParams.ExtraQueryParameters);
            Uri tokenEndpointWithQueryParams = builder.Uri;

            var handlers = _requestParams.OnBeforeTokenRequestHandler;
            if (_requestParams.IsIdJagRequest)
            {
                string grantType = _oAuth2Client.GetBodyParameters()[OAuth2Parameter.GrantType];
                string scopes = _oAuth2Client.GetBodyParameters()[OAuth2Parameter.Scope];
                // Keep the validator local to this request instead of modifying the caller's reusable callback list.
                handlers = handlers is null
                    ? new List<Func<OnBeforeTokenRequestData, Task>>()
                    : new List<Func<OnBeforeTokenRequestData, Task>>(handlers);
                // Run last so validation sees all callback changes before HTTP, including a PKeyAuth replay.
                handlers.Add(data =>
                {
                    ValidateFinalIdJagRequest(data, grantType, scopes);
                    return Task.CompletedTask;
                });
            }

            try
            {
                logger.Verbose(() => "[Token Client] Fetching MsalTokenResponse .... ");
                MsalTokenResponse msalTokenResponse =
                    await _oAuth2Client
                        .GetTokenAsync(tokenEndpointWithQueryParams,
                            _requestParams.RequestContext, true, handlers)
                        .ConfigureAwait(false);

                return msalTokenResponse;
            }
            catch (MsalServiceException ex)
            {
                if (ex.StatusCode == (int)HttpStatusCode.Unauthorized)
                {
                    var isChallenge = _serviceBundle.DeviceAuthManager.TryCreateDeviceAuthChallengeResponse(
                        ex.Headers,
                        new Uri(tokenEndpoint), // do not add query params to PKeyAuth https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/2359
                        out string responseHeader);
                    if (isChallenge)
                    {
                        //Injecting PKeyAuth response here and replaying request to attempt device auth
                        _oAuth2Client.AddHeader("Authorization", responseHeader);

                        return await _oAuth2Client.GetTokenAsync(
                            tokenEndpointWithQueryParams,
                            _requestParams.RequestContext,
                            false, handlers).ConfigureAwait(false);
                    }
                }

                throw;
            }
        }

        private void ValidateFinalIdJagRequest(OnBeforeTokenRequestData data, string expectedGrantType, string expectedScopes)
        {
            // Callbacks can add conflicting parameters to the URI as well as the form body; decode query names first.
            _requestParams.ValidateIdJagQueryParameters(CoreHelpers.ParseKeyValueList(
                data.RequestUri.Query.TrimStart('?'), '&', true, _requestParams.RequestContext).Keys);

            // The body dictionary is case-sensitive, so reject aliases such as IDJAG_SCOPE alongside canonical names.
            bool hasNonCanonicalGrantParameters = data.BodyParameters.Keys.Any(key =>
                AuthenticationRequestParameters.IsIdJagGrantParameter(key, StringComparison.OrdinalIgnoreCase) &&
                !AuthenticationRequestParameters.IsIdJagGrantParameter(key, StringComparison.Ordinal));

            // ID-JAG extends the original grant and keeps its RAS-qualified OAuth scopes, not the downstream scopes.
            bool hasExpectedOAuthParameters =
                data.BodyParameters.TryGetValue(OAuth2Parameter.GrantType, out string grantType) &&
                string.Equals(grantType, expectedGrantType, StringComparison.Ordinal) &&
                data.BodyParameters.TryGetValue(OAuth2Parameter.Scope, out string scopes) &&
                string.Equals(scopes, expectedScopes, StringComparison.Ordinal);

            // The token kind and downstream permissions/resource must still match the request's ID-JAG cache identity.
            bool hasExpectedIdJagParameters =
                data.BodyParameters.TryGetValue(OAuth2Parameter.RequestedTokenType, out string tokenType) &&
                string.Equals(tokenType, Constants.IdJagTokenType, StringComparison.Ordinal) &&
                data.BodyParameters.TryGetValue(OAuth2Parameter.IdJagScope, out string idJagScope) &&
                string.Equals(idJagScope, _requestParams.Scope.AsSingleString(), StringComparison.Ordinal) &&
                string.Equals(data.BodyParameters.TryGetValue(OAuth2Parameter.IdJagResource, out string resource) ? resource : null,
                    _requestParams.IdJagResource, StringComparison.Ordinal);

            // These extensions select the RAS through OAuth scope; standalone audience/resource fields are not supported.
            bool hasUnsupportedTargetParameters = data.BodyParameters.ContainsKey("audience") ||
                data.BodyParameters.ContainsKey(OAuth2Parameter.Resource);

            if (hasNonCanonicalGrantParameters || hasUnsupportedTargetParameters ||
                !hasExpectedOAuthParameters || !hasExpectedIdJagParameters)
            {
                throw new InvalidOperationException("Token-request callbacks cannot change ID-JAG parameters or the underlying grant type.");
            }
        }

        private static string GetDefaultScopes(ISet<string> inputScope)
        {
            // OAuth spec states that scopes are case sensitive, but
            // merge the reserved scopes in a case insensitive way, to
            // avoid sending things like "openid OpenId" (note that EVO is tolerant of this)
            var set = new SortedSet<string>(inputScope, StringComparer.OrdinalIgnoreCase);
            set.UnionWith(OAuth2Value.ReservedScopes);
            return set.AsSingleString();
        }
    }
}
