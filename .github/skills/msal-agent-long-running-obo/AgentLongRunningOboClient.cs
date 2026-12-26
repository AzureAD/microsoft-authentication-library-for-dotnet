// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;

namespace MsalAgentIdentity.LongRunningObo
{
    /// <summary>
    /// Long-running On-Behalf-Of (OBO) for a Microsoft Entra agent identity, built only on public MSAL.NET APIs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The agent identity blueprint owns the credential (certificate, managed identity, or workload identity federation).
    /// The agent identity has no credential of its own. Whenever MSAL calls the token endpoint as the agent identity,
    /// the client assertion is an FMI token that the blueprint obtains with <c>fmi_path</c> set to the agent identity client ID.
    /// </para>
    /// <list type="bullet">
    /// <item><description>Blueprint token: <c>client_credentials</c>, <c>client_id</c> = blueprint, scope <see cref="TokenExchangeScope"/>, <c>fmi_path</c> = agent identity.</description></item>
    /// <item><description>Start: OBO (<c>jwt-bearer</c>), <c>client_id</c> = agent identity, <c>client_assertion</c> = blueprint token, <c>assertion</c> = user token issued to the blueprint.</description></item>
    /// <item><description>Refresh: <c>refresh_token</c> grant, <c>client_id</c> = agent identity, <c>client_assertion</c> = blueprint token.</description></item>
    /// </list>
    /// <para>
    /// Caching: the blueprint token is cached in the blueprint application's app token cache, one entry per agent identity.
    /// The agent identity's access and refresh tokens are cached in the user token cache of <see cref="AgentApplication"/>, tagged with the session key.
    /// <see cref="TokenCacheNotificationArgs.SuggestedCacheKey"/> is the session key, so a distributed cache keyed by it stores one session per entry.
    /// MSAL does not set <see cref="TokenCacheNotificationArgs.SuggestedCacheExpiry"/> for long-running OBO, so give distributed entries an absolute expiration.
    /// </para>
    /// <para>
    /// Create one instance per agent identity and keep it for the lifetime of the process. Share one blueprint application across instances.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// IConfidentialClientApplication blueprint = ConfidentialClientApplicationBuilder
    ///     .Create(blueprintClientId)
    ///     .WithAuthority($"https://login.microsoftonline.com/{tenantId}/")
    ///     .WithCertificate(certificate, sendX5C: true)
    ///     .Build();
    ///
    /// var agent = new AgentLongRunningOboClient(blueprint, agentIdentityClientId, $"https://login.microsoftonline.com/{tenantId}/");
    ///
    /// // When the user starts a long-running task. The user token audience must be the blueprint.
    /// await agent.StartSessionAsync(userAccessToken, new[] { "https://graph.microsoft.com/.default" }, sessionKey);
    ///
    /// // Later, from any instance that shares the token cache.
    /// AuthenticationResult result = await agent.AcquireTokenAsync(new[] { "https://graph.microsoft.com/.default" }, sessionKey);
    /// </code>
    /// </example>
    public sealed class AgentLongRunningOboClient
    {
        /// <summary>
        /// Scope the blueprint requests for the FMI token that the agent identity uses as its client assertion.
        /// </summary>
        public const string TokenExchangeScope = "api://AzureADTokenExchange/.default";

        private static readonly string[] s_tokenExchangeScopes = { TokenExchangeScope };

        private readonly IConfidentialClientApplication _blueprintApplication;
        private readonly ILongRunningWebApi _longRunningWebApi;

        /// <summary>
        /// Creates the agent identity application and wires its client assertion to the blueprint.
        /// </summary>
        /// <param name="blueprintApplication">
        /// Confidential client for the agent identity blueprint, configured with the blueprint credential and the same tenant authority.
        /// Reuse a single instance so that blueprint tokens are cached.
        /// </param>
        /// <param name="agentIdentityClientId">Client ID of the agent identity. It is also the <c>fmi_path</c> of the blueprint token.</param>
        /// <param name="authority">Tenant-specific authority, for example <c>https://login.microsoftonline.com/{tenantId}/</c>.</param>
        /// <param name="configureAgentApplication">
        /// Optional hook to configure the agent identity application, for example logging or an HTTP client factory.
        /// Do not configure a credential; the blueprint provides it.
        /// </param>
        public AgentLongRunningOboClient(
            IConfidentialClientApplication blueprintApplication,
            string agentIdentityClientId,
            string authority,
            Action<ConfidentialClientApplicationBuilder> configureAgentApplication = null)
        {
            if (blueprintApplication is null)
            {
                throw new ArgumentNullException(nameof(blueprintApplication));
            }

            if (string.IsNullOrWhiteSpace(agentIdentityClientId))
            {
                throw new ArgumentException("The agent identity client ID is required.", nameof(agentIdentityClientId));
            }

            ValidateAuthority(authority);

            _blueprintApplication = blueprintApplication;
            AgentIdentityClientId = agentIdentityClientId;

            ConfidentialClientApplicationBuilder builder = ConfidentialClientApplicationBuilder
                .Create(agentIdentityClientId)
                .WithAuthority(authority)
                .WithClientAssertion((AssertionRequestOptions options) => GetBlueprintTokenAsync(options));

            configureAgentApplication?.Invoke(builder);

            AgentApplication = builder.Build();
            _longRunningWebApi = (ILongRunningWebApi)AgentApplication;
        }

        /// <summary>
        /// Client ID of the agent identity.
        /// </summary>
        public string AgentIdentityClientId { get; }

        /// <summary>
        /// The agent identity application. Attach distributed token cache serialization to its <see cref="IClientApplicationBase.UserTokenCache"/>.
        /// </summary>
        public IConfidentialClientApplication AgentApplication { get; }

        /// <summary>
        /// Exchanges the user token for tokens of the agent identity, and stores the access and refresh tokens under <paramref name="sessionKey"/>.
        /// Always calls the identity provider. Call it once when the long-running task starts.
        /// </summary>
        /// <param name="userAccessToken">User access token whose audience is the agent identity blueprint.</param>
        /// <param name="scopes">Scopes for the downstream API.</param>
        /// <param name="sessionKey">
        /// Key of the session, unique per user and task, for example <c>{oid}.{tid}.{taskId}</c>. MSAL compares session keys case-insensitively.
        /// Never reuse a key for a different user.
        /// </param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The authentication result for the downstream API.</returns>
        public async Task<AuthenticationResult> StartSessionAsync(
            string userAccessToken,
            IEnumerable<string> scopes,
            string sessionKey,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(userAccessToken))
            {
                throw new ArgumentException("The user access token is required.", nameof(userAccessToken));
            }

            ValidateSessionKey(sessionKey);

            // MSAL keeps a non-empty key as is. An empty key would make MSAL derive one from the user token instead.
            string key = sessionKey;

            return await _longRunningWebApi
                .InitiateLongRunningProcessInWebApi(scopes, userAccessToken, ref key)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gets a token for the session. Returns the cached access token when it is valid; otherwise redeems the refresh token.
        /// </summary>
        /// <param name="scopes">Scopes for the downstream API. Scopes other than the ones used to start the session are served with the refresh token.</param>
        /// <param name="sessionKey">The key passed to <see cref="StartSessionAsync"/>.</param>
        /// <param name="forceRefresh">If <see langword="true"/>, skips the cached access token and redeems the refresh token.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The authentication result for the downstream API.</returns>
        /// <exception cref="MsalException">Use <see cref="RequiresNewSession"/> to decide whether the user must start a new session.</exception>
        public async Task<AuthenticationResult> AcquireTokenAsync(
            IEnumerable<string> scopes,
            string sessionKey,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            ValidateSessionKey(sessionKey);

            return await _longRunningWebApi
                .AcquireTokenInLongRunningProcess(scopes, sessionKey)
                .WithForceRefresh(forceRefresh)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Removes the access and refresh tokens of the session from the cache. Call it when the long-running task ends.
        /// </summary>
        /// <param name="sessionKey">The key passed to <see cref="StartSessionAsync"/>.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns><see langword="true"/> if tokens were removed.</returns>
        public Task<bool> StopSessionAsync(string sessionKey, CancellationToken cancellationToken = default)
        {
            ValidateSessionKey(sessionKey);

            return _longRunningWebApi.StopLongRunningProcessInWebApiAsync(sessionKey, cancellationToken);
        }

        /// <summary>
        /// Returns <see langword="true"/> when the session cannot continue and the user must provide a new token, because the session is
        /// not in the cache (never started, stopped, evicted, or started by another client ID) or the refresh token is no longer valid.
        /// </summary>
        /// <param name="exception">Exception thrown by <see cref="AcquireTokenAsync"/>.</param>
        public static bool RequiresNewSession(MsalException exception)
        {
            return exception is MsalUiRequiredException ||
                (exception is MsalClientException &&
                 string.Equals(exception.ErrorCode, MsalError.OboCacheKeyNotInCacheError, StringComparison.Ordinal));
        }

        // MSAL calls this for every token endpoint request of the agent identity, including refresh, but not for cache hits.
        private async Task<string> GetBlueprintTokenAsync(AssertionRequestOptions options)
        {
            AuthenticationResult result = await _blueprintApplication
                .AcquireTokenForClient(s_tokenExchangeScopes)
                .WithFmiPath(AgentIdentityClientId)
                .ExecuteAsync(options.CancellationToken)
                .ConfigureAwait(false);

            return result.AccessToken;
        }

        private static void ValidateAuthority(string authority)
        {
            if (!Uri.TryCreate(authority, UriKind.Absolute, out Uri authorityUri))
            {
                throw new ArgumentException("The authority must be an absolute URI, for example https://login.microsoftonline.com/{tenantId}/.", nameof(authority));
            }

            string tenant = authorityUri.AbsolutePath.Trim('/').Split('/')[0];

            if (tenant.Length == 0 ||
                string.Equals(tenant, "common", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tenant, "organizations", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tenant, "consumers", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Agent identities require a tenant-specific authority, for example https://login.microsoftonline.com/{tenantId}/.", nameof(authority));
            }
        }

        private static void ValidateSessionKey(string sessionKey)
        {
            if (string.IsNullOrWhiteSpace(sessionKey))
            {
                throw new ArgumentException("The session key is required.", nameof(sessionKey));
            }
        }
    }
}
