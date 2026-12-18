// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.AuthScheme;
using Microsoft.Identity.Client.AuthScheme.PoP;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.AppTokens;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Instance;
using Microsoft.Identity.Client.Instance.Discovery;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;
using Microsoft.Identity.Client.TelemetryCore.Internal.Events;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.Internal.Requests
{
    internal class ClientCredentialRequest : RequestBase
    {
        private readonly AcquireTokenForClientParameters _clientParameters;
        private static readonly SemaphoreSlim s_semaphoreSlim = new SemaphoreSlim(1, 1);
        private readonly ICryptographyManager _cryptoManager;
        private readonly AppTokenStore _appTokenStore;
        private AppTokenKey _appTokenKey;
        private AppTokenEntry _savedAppTokenEntry;
        
        public ClientCredentialRequest(
            IServiceBundle serviceBundle,
            AuthenticationRequestParameters authenticationRequestParameters,
            AcquireTokenForClientParameters clientParameters,
            AppTokenStore appTokenStore = null)
            : base(serviceBundle, authenticationRequestParameters, clientParameters)
        {
            _clientParameters = clientParameters;
            _cryptoManager = serviceBundle.PlatformProxy.CryptographyManager;
            _appTokenStore = appTokenStore;
        }

        protected override async Task<AuthenticationResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            if (AuthenticationRequestParameters.Scope == null || AuthenticationRequestParameters.Scope.Count == 0)
            {
                throw new MsalClientException(
                    MsalError.ScopesRequired,
                    MsalErrorMessage.ScopesRequired);
            }

            ILoggerAdapter logger = AuthenticationRequestParameters.RequestContext.Logger;

            await ResolveCertificateAssociationAsync(cancellationToken).ConfigureAwait(false);

            if (AuthenticationRequestParameters.Authority is AadAuthority aadAuthority &&
                aadAuthority.IsCommonOrOrganizationsTenant())
            {
                logger.Error(MsalErrorMessage.ClientCredentialWrongAuthority);
            }
            AuthenticationResult authResult;

            if (IsInternalCacheDisabled)
            {
                AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo = CacheRefreshReason.CacheDisabled;
                return await GetAccessTokenAsync(cancellationToken, logger).ConfigureAwait(false);
            }

            if (_appTokenStore is not null)
            {
                return await ExecuteWithAppTokenStoreAsync(cancellationToken, logger).ConfigureAwait(false);
            }

            // Skip cache if either:
            // 1) ForceRefresh is set, or
            // 2) Claims are specified and there is no AccessTokenHashToRefresh.
            // This ensures that when both claims and AccessTokenHashToRefresh are set,
            // we do NOT skip the cache, allowing MSAL to attempt retrieving a matching
            // cached token by the provided hash before requesting a new token.
            bool skipCache = ShouldSkipCache();

            if (skipCache)
            {
                AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo = CacheRefreshReason.ForceRefreshOrClaims;
                logger.Info("[ClientCredentialRequest] Skipped looking for a cached access token because ForceRefresh was requested, or there are Claims but no AccessTokenHashToRefresh.");
                authResult = await GetAccessTokenAsync(cancellationToken, logger).ConfigureAwait(false);
                return authResult;
            }

            MsalAccessTokenCacheItem cachedAccessTokenItem = await GetCachedAccessTokenAsync().ConfigureAwait(false);

            cachedAccessTokenItem = await ValidateCachedAccessTokenAsync(
                AuthenticationRequestParameters, cachedAccessTokenItem, nameof(ClientCredentialRequest)).ConfigureAwait(false);

            // No access token or cached access token needs to be refreshed 
            if (cachedAccessTokenItem != null)
            {
                authResult = await CreateAuthenticationResultFromCacheAsync(cachedAccessTokenItem).ConfigureAwait(false);

                try
                {
                    var proactivelyRefresh = SilentRequestHelper.NeedsRefresh(cachedAccessTokenItem);

                    // If needed, refreshes token in the background
                    if (proactivelyRefresh)
                    {
                        AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo = CacheRefreshReason.ProactivelyRefreshed;

                        SilentRequestHelper.ProcessFetchInBackground(
                        cachedAccessTokenItem,
                        async () =>
                        {
                            // Use a linked token source, in case the original cancellation token source is disposed before this background task completes.
                            // IMPORTANT: The lambda must be async and await the inner call. Without async/await, `using var` disposes the linked CTS
                            // before the async operation completes, breaking cancellation propagation and causing unbounded SemaphoreSlim convoy.
                            // See https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/6053
                            using var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            return await GetAccessTokenAsync(tokenSource.Token, logger, isBackgroundRefresh: true).ConfigureAwait(false);
                        }, logger, ServiceBundle, AuthenticationRequestParameters.RequestContext.ApiEvent,
                        AuthenticationRequestParameters.RequestContext.ApiEvent.CallerSdkApiId,
                        AuthenticationRequestParameters.RequestContext.ApiEvent.CallerSdkVersion,
                        AuthenticationRequestParameters.OtelTagsEnricher);
                    }
                }
                catch (MsalServiceException e)
                {
                    return await HandleTokenRefreshErrorAsync(e, cachedAccessTokenItem, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                //  No access token in the cache 
                if (AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo != CacheRefreshReason.Expired)
                {
                    AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo = CacheRefreshReason.NoCachedAccessToken;
                }

                authResult = await GetAccessTokenAsync(cancellationToken, logger).ConfigureAwait(false);
            }

            return authResult;
        }

        private bool ShouldSkipCache() =>
            _clientParameters.ForceRefresh ||
            (!string.IsNullOrEmpty(AuthenticationRequestParameters.Claims) &&
            string.IsNullOrEmpty(_clientParameters.AccessTokenHashToRefresh));

        #region App token store

        private async Task<AuthenticationResult> ExecuteWithAppTokenStoreAsync(
            CancellationToken cancellationToken,
            ILoggerAdapter logger)
        {
            if (CacheManager.TokenCacheInternal.IsAppSubscribedToSerializationEvents())
            {
                throw new MsalClientException(
                    MsalError.AppTokenStoreIncompatibleConfiguration,
                    MsalErrorMessage.AppTokenStoreWithSerializationCallbacks);
            }

            ApiEvent apiEvent = AuthenticationRequestParameters.RequestContext.ApiEvent;
            _appTokenKey = AppTokenKey.FromRequest(AuthenticationRequestParameters);

            if (ShouldSkipCache())
            {
                apiEvent.CacheInfo = CacheRefreshReason.ForceRefreshOrClaims;
                logger.Info("[ClientCredentialRequest] Skipped the app token store because ForceRefresh was requested, or there are Claims but no AccessTokenHashToRefresh.");
                return await GetAccessTokenAsync(cancellationToken, logger).ConfigureAwait(false);
            }

            long nowTicks = AppTokenStore.UtcNowTicks;
            bool found = _appTokenStore.TryGet(_appTokenKey, out AppTokenEntry entry);
            if (found && entry.IsUsable(nowTicks) && await CanServeAsync(entry).ConfigureAwait(false))
            {
                AuthenticationResult result = await CreateResultFromStoreAsync(entry, CacheLevel.L1Cache).ConfigureAwait(false);
                if (entry.IsRefreshDue(nowTicks))
                {
                    apiEvent.CacheInfo = CacheRefreshReason.ProactivelyRefreshed;
                    StartProactiveRefresh(entry, cancellationToken, logger);
                }

                return result;
            }

            apiEvent.CacheInfo = found && !entry.IsUsable(nowTicks) ?
                CacheRefreshReason.Expired :
                CacheRefreshReason.NoCachedAccessToken;

            if (!string.IsNullOrEmpty(AuthenticationRequestParameters.Claims))
            {
                // A claims challenge needs its own request; it must not share one sent without the claims.
                return await GetAccessTokenAsync(cancellationToken, logger).ConfigureAwait(false);
            }

            return await AcquireWithSingleFlightAsync(cancellationToken, logger).ConfigureAwait(false);
        }

        /// <summary>
        /// Concurrent misses for the same key share one acquisition. The caller that registers the flight reads L2 and then
        /// the token endpoint; the others wait for its result, and retry if it was canceled by its own caller.
        /// </summary>
        private async Task<AuthenticationResult> AcquireWithSingleFlightAsync(
            CancellationToken cancellationToken,
            ILoggerAdapter logger)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var flight = new TaskCompletionSource<AppTokenEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_appTokenStore.TryAddFlight(_appTokenKey, flight.Task, out Task<AppTokenEntry> current))
                {
                    AppTokenEntry shared;
                    try
                    {
                        shared = await WaitAsync(current, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.Verbose(() => "[ClientCredentialRequest] The shared app token request was canceled by its caller. Retrying.");
                        continue;
                    }

                    if (shared is not null && shared.IsUsable(AppTokenStore.UtcNowTicks) &&
                        await CanServeAsync(shared).ConfigureAwait(false))
                    {
                        logger.Verbose(() => "[ClientCredentialRequest] Served by a concurrent app token request for the same key.");
                        return await CreateResultFromStoreAsync(shared, CacheLevel.L1Cache).ConfigureAwait(false);
                    }

                    continue;
                }

                AppTokenEntry fromL2 = null;
                AuthenticationResult result;
                try
                {
                    if (_appTokenStore.TryGet(_appTokenKey, out AppTokenEntry stored) &&
                        stored.IsUsable(AppTokenStore.UtcNowTicks) &&
                        await CanServeAsync(stored).ConfigureAwait(false))
                    {
                        flight.TrySetResult(stored);
                        return await CreateResultFromStoreAsync(stored, CacheLevel.L1Cache).ConfigureAwait(false);
                    }

                    fromL2 = await _appTokenStore.ReadDistributedAsync(_appTokenKey, _cryptoManager, logger, cancellationToken)
                        .ConfigureAwait(false);
                    if (fromL2 is not null && fromL2.IsUsable(AppTokenStore.UtcNowTicks) &&
                        await CanServeAsync(fromL2).ConfigureAwait(false))
                    {
                        _appTokenStore.Set(_appTokenKey, fromL2);
                        flight.TrySetResult(fromL2);
                        result = await CreateResultFromStoreAsync(fromL2, CacheLevel.L2Cache).ConfigureAwait(false);
                    }
                    else
                    {
                        fromL2 = null;
                        _savedAppTokenEntry = null;
                        result = await GetAccessTokenAsync(cancellationToken, logger).ConfigureAwait(false);
                        flight.TrySetResult(_savedAppTokenEntry);
                    }
                }
                catch (Exception ex)
                {
                    FailFlight(flight, ex, cancellationToken);
                    throw;
                }
                finally
                {
                    _appTokenStore.RemoveFlight(_appTokenKey, flight.Task);
                }

                if (fromL2 is not null && fromL2.IsRefreshDue(AppTokenStore.UtcNowTicks))
                {
                    AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo = CacheRefreshReason.ProactivelyRefreshed;
                    StartProactiveRefresh(fromL2, cancellationToken, logger);
                }

                return result;
            }
        }

        /// <summary>
        /// Refreshes a token that is still usable but past its refresh point, in the background and at most once per key.
        /// A token refreshed by another instance and published to L2 is used instead of calling the token endpoint.
        /// </summary>
        private void StartProactiveRefresh(AppTokenEntry staleEntry, CancellationToken cancellationToken, ILoggerAdapter logger)
        {
            var flight = new TaskCompletionSource<AppTokenEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_appTokenStore.TryAddFlight(_appTokenKey, flight.Task, out _))
            {
                logger.Verbose(() => "[ClientCredentialRequest] A request for this app token is already in progress; not starting another refresh.");
                return;
            }

            ApiEvent apiEvent = AuthenticationRequestParameters.RequestContext.ApiEvent;
            SilentRequestHelper.ProcessFetchInBackground(
                staleEntry.Item,
                async () =>
                {
                    // The lambda must stay async so the linked source lives until the refresh completes; see #6053.
                    using var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    try
                    {
                        AppTokenEntry fromL2 = await _appTokenStore.ReadDistributedAsync(_appTokenKey, _cryptoManager, logger, tokenSource.Token)
                            .ConfigureAwait(false);
                        long nowTicks = AppTokenStore.UtcNowTicks;
                        if (fromL2 is not null &&
                            !AppTokenStore.IsSameToken(fromL2.Item, staleEntry.Item) &&
                            AppTokenStore.IsSameAgeOrNewer(fromL2.Item, staleEntry.Item) &&
                            fromL2.IsUsable(nowTicks) &&
                            !fromL2.IsRefreshDue(nowTicks))
                        {
                            logger.Info("[ClientCredentialRequest] Proactive refresh found a newer token in the distributed store.");
                            _appTokenStore.Set(_appTokenKey, fromL2);
                            flight.TrySetResult(fromL2);
                            return await CreateAuthenticationResultFromCacheAsync(fromL2.Item).ConfigureAwait(false);
                        }

                        _savedAppTokenEntry = null;
                        AuthenticationResult result = await GetAccessTokenAsync(tokenSource.Token, logger, isBackgroundRefresh: true)
                            .ConfigureAwait(false);
                        flight.TrySetResult(_savedAppTokenEntry);
                        return result;
                    }
                    catch (Exception ex)
                    {
                        if (!tokenSource.IsCancellationRequested)
                        {
                            staleEntry.DeferRefreshUntil(AppTokenStore.UtcNowTicks + AppTokenStore.RefreshRetryDelay.Ticks);
                        }

                        FailFlight(flight, ex, tokenSource.Token);
                        throw;
                    }
                    finally
                    {
                        _appTokenStore.RemoveFlight(_appTokenKey, flight.Task);
                    }
                },
                logger,
                ServiceBundle,
                apiEvent,
                apiEvent.CallerSdkApiId,
                apiEvent.CallerSdkVersion,
                AuthenticationRequestParameters.OtelTagsEnricher);
        }

        private static void FailFlight(TaskCompletionSource<AppTokenEntry> flight, Exception exception, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                flight.TrySetCanceled();
                return;
            }

            flight.TrySetException(exception);

            // Waiters observe the exception; mark it observed in case there are none.
            _ = flight.Task.Exception;
        }

        private async Task<bool> CanServeAsync(AppTokenEntry entry)
        {
            return ShouldUseCachedToken(entry.Item) &&
                await ValidateCachedAccessTokenAsync(AuthenticationRequestParameters, entry.Item, nameof(ClientCredentialRequest))
                    .ConfigureAwait(false) is not null;
        }

        private Task<AuthenticationResult> CreateResultFromStoreAsync(AppTokenEntry entry, CacheLevel cacheLevel)
        {
            MarkAccessTokenAsCacheHit();
            AuthenticationRequestParameters.RequestContext.ApiEvent.CacheLevel = cacheLevel;
            return CreateAuthenticationResultFromCacheAsync(entry.Item);
        }

        private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
        {
#if NET6_0_OR_GREATER
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
#else
            if (!cancellationToken.CanBeCanceled || task.IsCompleted)
            {
                return await task.ConfigureAwait(false);
            }

            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(state => ((TaskCompletionSource<bool>)state).TrySetResult(true), canceled))
            {
                if (await Task.WhenAny(task, canceled.Task).ConfigureAwait(false) != task)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            return await task.ConfigureAwait(false);
#endif
        }

        /// <summary>
        /// With the app token store, saves the token to the store (and L2) instead of the app token cache.
        /// </summary>
        protected override async Task<Tuple<MsalAccessTokenCacheItem, MsalIdTokenCacheItem, Account>> SaveTokenResponseAsync(
            MsalTokenResponse msalTokenResponse)
        {
            if (_appTokenStore is null)
            {
                return await base.SaveTokenResponseAsync(msalTokenResponse).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(msalTokenResponse.AccessToken))
            {
                return Tuple.Create<MsalAccessTokenCacheItem, MsalIdTokenCacheItem, Account>(null, null, null);
            }

            AuthenticationRequestParameters requestParams = AuthenticationRequestParameters;
            InstanceDiscoveryMetadataEntry instanceDiscoveryMetadata =
                await requestParams.AuthorityManager.GetInstanceDiscoveryEntryAsync().ConfigureAwait(false);

            var item = new MsalAccessTokenCacheItem(
                instanceDiscoveryMetadata.PreferredCache,
                requestParams.AppConfig.ClientId,
                msalTokenResponse,
                TokenResponseHelper.GetTenantId(idToken: null, requestParams),
                TokenResponseHelper.GetHomeAccountId(requestParams, msalTokenResponse, idToken: null),
                requestParams.AuthenticationScheme.KeyId,
                oboCacheKey: null,
                requestParams.PersistedCacheParameters,
                requestParams.CacheKeyComponents);

            AppTokenEntry entry = _appTokenStore.CreateEntry(item);
            _appTokenStore.Set(_appTokenKey, entry);
            _savedAppTokenEntry = entry;

            await _appTokenStore.WriteDistributedAsync(
                _appTokenKey,
                item,
                _cryptoManager,
                requestParams.RequestContext.Logger,
                requestParams.RequestContext.UserCancellationToken).ConfigureAwait(false);

            return Tuple.Create<MsalAccessTokenCacheItem, MsalIdTokenCacheItem, Account>(item, null, null);
        }

        #endregion

        private async Task ResolveCertificateAssociationAsync(
            CancellationToken cancellationToken,
            bool isRetry = false)
        {
            if (ServiceBundle.Config.CertificateOptions?.AssociateTokensWithCertificate != true
                || ServiceBundle.Config.ClientCredential is not DynamicCertificateClientCredential certificateCredential)
            {
                return;
            }

            X509Certificate2 certificate = isRetry ? null : AuthenticationRequestParameters.MtlsCertificate;
            if (certificate is null)
            {
                await ResolveAuthorityAsync().ConfigureAwait(false);
                string tokenEndpoint = await AuthenticationRequestParameters.Authority.GetTokenEndpointAsync(
                    AuthenticationRequestParameters.RequestContext).ConfigureAwait(false);
                certificate = await certificateCredential.ResolveCertificateAsync(
                    CredentialMaterialResolver.BuildContext(AuthenticationRequestParameters, tokenEndpoint),
                    cancellationToken).ConfigureAwait(false);
            }

            if (isRetry && AuthenticationRequestParameters.MtlsCertificate is not null)
            {
                if (AuthenticationRequestParameters.IsMtlsPopRequested)
                {
                    if (AuthenticationRequestParameters.AuthenticationScheme is IAuthenticationOperation3 operation)
                    {
                        await operation.AfterCredentialEvaluationAsync(
                            new CredentialEvaluationContext(certificate), cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        AuthenticationRequestParameters.AuthenticationScheme = new MtlsPopAuthenticationOperation(certificate);
                    }
                }

                AuthenticationRequestParameters.MtlsCertificate = certificate;
            }

            // Each attempt must authenticate with the certificate identifying its cache partition.
            AuthenticationRequestParameters.AssociateTokenWithCertificate(certificate);
        }

        private async Task<AuthenticationResult> GetAccessTokenAsync(
            CancellationToken cancellationToken, 
            ILoggerAdapter logger,
            bool isBackgroundRefresh = false)
        {
            await ResolveAuthorityAsync().ConfigureAwait(false);

            AuthenticationResult authResult = null;
            int retryCount = 0;

            // Retry loop using the retry callback if configured
            while (true)
            {
                try
                {
                    if (retryCount > 0)
                    {
                        await ResolveCertificateAssociationAsync(cancellationToken, isRetry: true).ConfigureAwait(false);
                    }

                    // Get a token from AAD
                    if (ServiceBundle.Config.AppTokenProvider == null)
                    {
                        logger.Verbose(() => "[ClientCredentialRequest] Sending token request to AAD.");
                        MsalTokenResponse msalTokenResponse = await SendTokenRequestAsync(GetBodyParameters(), cancellationToken).ConfigureAwait(false);
                        authResult = await CacheTokenResponseAndCreateAuthenticationResultAsync(msalTokenResponse, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        // Get a token from the app provider delegate
                        authResult = await GetAccessTokenFromAppProviderAsync(cancellationToken, logger)
                            .ConfigureAwait(false);
                    }

                    // Success - invoke OnCompletion callback if configured
                    await InvokeOnCompletionCallbackAsync(authResult, exception: null, logger).ConfigureAwait(false);
                    
                    return authResult;
                }
                catch (MsalServiceException serviceEx)
                {
                    // Check if OnMsalServiceFailure is configured
                    if (AuthenticationRequestParameters.AppConfig.OnMsalServiceFailure != null)
                    {
                        logger.Info("[ClientCredentialRequest] MsalServiceException caught. Invoking OnMsalServiceFailure.");
                        
                        bool shouldRetry = await InvokeOnMsalServiceFailureCallbackAsync(serviceEx, logger)
                            .ConfigureAwait(false);
                        
                        if (shouldRetry)
                        {
                            retryCount++;
                            logger.Info($"[ClientCredentialRequest] OnMsalServiceFailure returned true. Retrying token request (Retry #{retryCount}).");
                            continue; // Retry the loop
                        }
                        
                        logger.Info("[ClientCredentialRequest] OnMsalServiceFailure returned false. Propagating exception.");
                    }
                    
                    // Invoke OnCompletion callback with failure result
                    await InvokeOnCompletionCallbackAsync(authResult: null, exception: serviceEx, logger).ConfigureAwait(false);
                    
                    // Re-throw if no callback or callback returned false
                    throw;
                }
                catch (MsalException ex)
                {
                    // For non-service exceptions (MsalClientException, etc.), invoke OnCompletion and re-throw
                    await InvokeOnCompletionCallbackAsync(authResult: null, exception: ex, logger).ConfigureAwait(false);
                    throw;
                }
                catch (OperationCanceledException ex) when (
                    !isBackgroundRefresh &&
                    ServiceBundle.Config.AppTokenProvider is null &&
                    cancellationToken.IsCancellationRequested &&
                    ReferenceEquals(ex, AuthenticationRequestParameters.RequestContext.TokenRequestCancellationException))
                {
                    var cancellationException = new MsalClientException(
                        MsalError.AuthenticationCanceledError,
                        MsalErrorMessage.AuthenticationCanceled,
                        ex);
                    await InvokeOnCompletionCallbackAsync(authResult: null, exception: cancellationException, logger).ConfigureAwait(false);
                    throw;
                }
            }
        }

        private async Task<AuthenticationResult> GetAccessTokenFromAppProviderAsync(
            CancellationToken cancellationToken,
            ILoggerAdapter logger)
        {
            // Get a token from the app provider delegate
            AuthenticationResult authResult;
            MsalAccessTokenCacheItem cachedAccessTokenItem;

            // Allow only one call to the provider 
            logger.Verbose(() => "[ClientCredentialRequest] Entering client credential request semaphore.");
            await s_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
            logger.Verbose(() => "[ClientCredentialRequest] Entered client credential request semaphore.");

            try
            {
                // Bypass cache and send request to token endpoint, when 
                // 1. Force refresh is requested, or
                // 2. Claims are passed, or 
                // 3. If the access token needs to be refreshed proactively. 
                if (_clientParameters.ForceRefresh ||
                    AuthenticationRequestParameters.RequestContext.ApiEvent.CacheInfo == CacheRefreshReason.ProactivelyRefreshed ||
                    !string.IsNullOrEmpty(AuthenticationRequestParameters.Claims))
                {
                    authResult = await SendTokenRequestToAppTokenProviderAsync(logger, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Check the cache again after acquiring the semaphore in case the previous request cached a new token.
                    cachedAccessTokenItem = await GetCachedAccessTokenAsync().ConfigureAwait(false);

                    if (cachedAccessTokenItem == null)
                    {
                        authResult = await SendTokenRequestToAppTokenProviderAsync(logger, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        logger.Verbose(() => "[ClientCredentialRequest] Checking for a cached access token.");
                        authResult = await CreateAuthenticationResultFromCacheAsync(cachedAccessTokenItem).ConfigureAwait(false);
                    }
                }
                
                return authResult;
            }
            finally
            {
                s_semaphoreSlim.Release();
                logger.Verbose(() => "[ClientCredentialRequest] Released client credential request semaphore.");
            }
        }

        /// <summary>
        /// Invokes the OnMsalServiceFailure if configured.
        /// Returns true if the request should be retried, false otherwise.
        /// </summary>
        private async Task<bool> InvokeOnMsalServiceFailureCallbackAsync(
            MsalServiceException serviceException,
            ILoggerAdapter logger)
        {
            try
            {
                var tokenEndpoint = await AuthenticationRequestParameters.Authority.GetTokenEndpointAsync(AuthenticationRequestParameters.RequestContext).ConfigureAwait(false);
                var options = new AssertionRequestOptions(
                    AuthenticationRequestParameters.AppConfig, 
                    tokenEndpoint,
                    AuthenticationRequestParameters.AuthorityManager.Authority.TenantId,
                    AuthenticationRequestParameters.RequestContext.CorrelationId);
                
                var executionResult = new ExecutionResult
                {
                    Successful = false,
                    Result = null,
                    Exception = serviceException,
                    ClientCertificate = AuthenticationRequestParameters.ResolvedCertificate
                };
                
                bool shouldRetry = await AuthenticationRequestParameters.AppConfig
                    .OnMsalServiceFailure(options, executionResult)
                    .ConfigureAwait(false);
                
                logger.Verbose(() => $"[ClientCredentialRequest] OnMsalServiceFailure returned: {shouldRetry}");
                return shouldRetry;
            }
            catch (Exception ex)
            {
                // If the callback throws, log and don't retry
                logger.Error($"[ClientCredentialRequest] OnMsalServiceFailure threw an exception: {ex.Message}");
                logger.ErrorPii(ex);
                return false;
            }
        }

        /// <summary>
        /// Invokes the OnCompletion if configured.
        /// Exceptions from the callback are caught and logged to prevent disrupting the authentication flow.
        /// </summary>
        private async Task InvokeOnCompletionCallbackAsync(
            AuthenticationResult authResult,
            MsalException exception,
            ILoggerAdapter logger)
        {
            if (AuthenticationRequestParameters.AppConfig.OnCompletion == null)
            {
                return;
            }

            try
            {
                logger.Verbose(() => "[ClientCredentialRequest] Invoking OnCompletion callback.");
                
                // A canceled in-flight request already resolved its endpoint; notification must not resolve it again.
                var tokenEndpoint = AuthenticationRequestParameters.RequestContext.ApiEvent.TokenEndpoint ??
                    await AuthenticationRequestParameters.Authority.GetTokenEndpointAsync(AuthenticationRequestParameters.RequestContext).ConfigureAwait(false);
                var options = new AssertionRequestOptions(
                    AuthenticationRequestParameters.AppConfig, 
                    tokenEndpoint,
                    AuthenticationRequestParameters.AuthorityManager.Authority.TenantId,
                    AuthenticationRequestParameters.RequestContext.CorrelationId);
                
                var executionResult = new ExecutionResult
                {
                    Successful = authResult != null,
                    Result = authResult,
                    Exception = exception,
                    ClientCertificate = AuthenticationRequestParameters.ResolvedCertificate
                };
                
                await AuthenticationRequestParameters.AppConfig
                    .OnCompletion(options, executionResult)
                    .ConfigureAwait(false);
                
                logger.Verbose(() => "[ClientCredentialRequest] OnCompletion callback completed successfully.");
            }
            catch (Exception ex)
            {
                // Catch and log any exceptions from the observer callback
                // Do not propagate - observer should not disrupt authentication flow
                logger.Error($"[ClientCredentialRequest] OnCompletion callback threw an exception: {ex.Message}");
                logger.ErrorPii(ex);
            }
        }

        private async Task<AuthenticationResult> SendTokenRequestToAppTokenProviderAsync(ILoggerAdapter logger, 
            CancellationToken cancellationToken)
        {
            logger.Info("[ClientCredentialRequest] Acquiring a token from the token provider.");
            AppTokenProviderParameters appTokenProviderParameters = new AppTokenProviderParameters
            {
                Scopes = GetOverriddenScopes(AuthenticationRequestParameters.Scope),
                CorrelationId = AuthenticationRequestParameters.RequestContext.CorrelationId.ToString(),
                Claims = AuthenticationRequestParameters.Claims,
                TenantId = AuthenticationRequestParameters.Authority.TenantId,
                CancellationToken = cancellationToken,
            };

            AppTokenProviderResult externalToken = await ServiceBundle.Config.AppTokenProvider(appTokenProviderParameters).ConfigureAwait(false);

            var tokenResponse = MsalTokenResponse.CreateFromAppProviderResponse(externalToken);
            tokenResponse.Scope = appTokenProviderParameters.Scopes.AsSingleString();
            tokenResponse.CorrelationId = appTokenProviderParameters.CorrelationId;

            AuthenticationResult authResult = await CacheTokenResponseAndCreateAuthenticationResultAsync(tokenResponse, cancellationToken)
                .ConfigureAwait(false);

            return authResult;
        }

        /// <summary>
        /// Checks if the token should be used from the cache and returns the cached access token if applicable.
        /// </summary>
        /// <returns></returns>
        private async Task<MsalAccessTokenCacheItem> GetCachedAccessTokenAsync()
        {
            // Fetch the cache item (could be null if none found).
            MsalAccessTokenCacheItem cacheItem =
                await CacheManager.FindAccessTokenAsync().ConfigureAwait(false);

            // If the item fails any checks (null, or hash mismatch),
            if (!ShouldUseCachedToken(cacheItem))
            {
                return null;
            }

            // Otherwise, record a successful cache hit and return the token.
            MarkAccessTokenAsCacheHit();
            return cacheItem;
        }

        /// <summary>
        /// Checks if the token should be used from the cache.
        /// </summary>
        /// <param name="cacheItem"></param>
        /// <returns></returns>
        private bool ShouldUseCachedToken(MsalAccessTokenCacheItem cacheItem)
        {
            // 1) No cached item 
            if (cacheItem == null)
            {
                return false;
            }

            // 2) If an mTLS cert is supplied for THIS request, reuse cache only if
            //    the cached token's KeyId matches the one provided in the request.
            X509Certificate2 requestCert = AuthenticationRequestParameters.MtlsCertificate;

            if (requestCert != null && AuthenticationRequestParameters.IsMtlsPopRequested)
            {
                string expectedKid = requestCert.ComputeX5tS256KeyId();

                // If the certificate cannot produce a valid KeyId (the SHA256 cert thumbprint, equivalent to X5T#SHA256), expectedKid will be null or empty.
                // In this case, the cache will be bypassed, as we cannot safely match the cached token to the certificate.
                if (!string.Equals(cacheItem.KeyId, expectedKid, StringComparison.Ordinal))
                {
                    AuthenticationRequestParameters.RequestContext.Logger.Verbose(() =>
                    "[ClientCredentialRequest] Cached token KeyId does not match request certificate (x5t#S256 DER mismatch). Bypassing cache.");
                    return false;
                }
                
                AuthenticationRequestParameters.RequestContext.Logger.Verbose(() =>
                "[ClientCredentialRequest] Cached token KeyId matches request certificate (x5t#S256 DER). Using cached token.");
            }

            // 3) If the token's hash matches AccessTokenHashToRefresh, ignore it
            if (!string.IsNullOrEmpty(_clientParameters.AccessTokenHashToRefresh) &&
                IsMatchingTokenHash(cacheItem.Secret, _clientParameters.AccessTokenHashToRefresh))
            {
                AuthenticationRequestParameters.RequestContext.Logger.Info(
                    "[ClientCredentialRequest] A cached token was found and its hash matches AccessTokenHashToRefresh, so it is ignored.");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Checks if the token hash matches the hash provided in AccessTokenHashToRefresh.
        /// </summary>
        /// <param name="tokenSecret"></param>
        /// <param name="accessTokenHashToRefresh"></param>
        /// <returns></returns>
        private bool IsMatchingTokenHash(string tokenSecret, string accessTokenHashToRefresh)
        {
            string cachedTokenHash = _cryptoManager.CreateSha256HashHex(tokenSecret);
            return string.Equals(cachedTokenHash, accessTokenHashToRefresh, StringComparison.Ordinal);
        }

        /// <summary>
        /// Marks the request as a cache hit and increments the cache hit count.
        /// </summary>
        private void MarkAccessTokenAsCacheHit()
        {
            AuthenticationRequestParameters.RequestContext.ApiEvent.IsAccessTokenCacheHit = true;
            Metrics.IncrementTotalAccessTokensFromCache();
        }

        /// <summary>
        /// returns the cached access token item 
        /// </summary>
        /// <param name="cachedAccessTokenItem"></param>
        /// <returns></returns>
        private Task<AuthenticationResult> CreateAuthenticationResultFromCacheAsync(MsalAccessTokenCacheItem cachedAccessTokenItem)
        {
            return AuthenticationResult.CreateAsync(
                cachedAccessTokenItem,
                null,
                AuthenticationRequestParameters.AuthenticationScheme,
                AuthenticationRequestParameters.RequestContext.CorrelationId,
                TokenSource.Cache,
                AuthenticationRequestParameters.RequestContext.ApiEvent,
                account: null,
                spaAuthCode: null,
                additionalResponseParameters: null);
        }

        /// <summary>
        /// Gets overridden scopes for client credentials flow
        /// </summary>
        /// <param name="inputScopes"></param>
        /// <returns></returns>
        protected override SortedSet<string> GetOverriddenScopes(ISet<string> inputScopes)
        {
            // Client credentials should not add the reserved scopes
            // ("openid", "profile", and "offline_access")
            // because the access token is on behalf of an app (no profile, no ID token, no refresh token)
            return new SortedSet<string>(inputScopes);
        }

        /// <summary>
        /// Gets the body parameters for the client credentials flow
        /// </summary>
        /// <returns></returns>
        private Dictionary<string, string> GetBodyParameters()
        {
            var dict = new Dictionary<string, string>
            {
                [OAuth2Parameter.GrantType] = OAuth2GrantType.ClientCredentials,
                [OAuth2Parameter.Scope] = AuthenticationRequestParameters.Scope.AsSingleString(),
                [OAuth2Parameter.ClientInfo] = "2"
            };

            return dict;
        }

        /// <summary>
        /// Gets the CCS header for the client credentials flow
        /// </summary>
        /// <param name="additionalBodyParameters"></param>
        /// <returns></returns>
        protected override KeyValuePair<string, string>? GetCcsHeader(IDictionary<string, string> additionalBodyParameters)
        {
            return null;
        }
    }
}
