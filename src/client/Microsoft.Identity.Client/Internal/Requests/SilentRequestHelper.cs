// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal.Requests;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.TelemetryCore.Internal.Events;
using Microsoft.Identity.Client.TelemetryCore.OpenTelemetry;
#if iOS
using Microsoft.Identity.Client.Platforms.iOS;
#endif

namespace Microsoft.Identity.Client.Internal
{
    internal static class SilentRequestHelper
    {
        internal const string MamEnrollmentIdKey = "microsoft_enrollment_id";
        internal const string ProactiveRefreshServiceError = "Proactive token refresh failed with MsalServiceException.";
        internal const string ProactiveRefreshGeneralError = "Proactive token refresh failed with exception.";
        internal const string ProactiveRefreshCancellationError = "Proactive token refresh was canceled.";

        internal static async Task<MsalTokenResponse> RefreshAccessTokenAsync(MsalRefreshTokenCacheItem msalRefreshTokenItem, RequestBase request, AuthenticationRequestParameters authenticationRequestParameters, CancellationToken cancellationToken)
        {
            authenticationRequestParameters.RequestContext.Logger.Verbose(() => "Refreshing access token...");
            await authenticationRequestParameters.AuthorityManager.RunInstanceDiscoveryAndValidationAsync().ConfigureAwait(false);

            var dict = GetBodyParameters(msalRefreshTokenItem.Secret);
#if iOS
                var realEnrollmentId = IntuneEnrollmentIdHelper.GetEnrollmentId(authenticationRequestParameters.RequestContext.Logger);
                if(!string.IsNullOrEmpty(realEnrollmentId))
                {
                    dict[MamEnrollmentIdKey] = realEnrollmentId;
                }
#endif
            var msalTokenResponse = await request.SendTokenRequestAsync(dict, cancellationToken)
                                    .ConfigureAwait(false);

            if (!msalRefreshTokenItem.IsFRT)
            {
                authenticationRequestParameters.RefreshTokenCacheKeyComponents = msalRefreshTokenItem.AdditionalCacheKeyComponents;
            }

            if (msalTokenResponse.RefreshToken == null)
            {
                msalTokenResponse.RefreshToken = msalRefreshTokenItem.Secret;
                authenticationRequestParameters.RequestContext.Logger.Warning(
                    "Refresh token was missing from the token refresh response, so the refresh token in the request is returned instead. ");
            }

            // An ID token's subject does not replace the identity established by client_info.
            if (msalRefreshTokenItem.IsAndroidCacheItem &&
                msalTokenResponse.ClientInfo is null &&
                !string.IsNullOrEmpty(msalRefreshTokenItem.RawClientInfo))
            {
                msalTokenResponse.ClientInfo = msalRefreshTokenItem.RawClientInfo;
            }

            return msalTokenResponse;
        }

        private static Dictionary<string, string> GetBodyParameters(string refreshTokenSecret)
        {
            var dict = new Dictionary<string, string>
            {
                [OAuth2Parameter.ClientInfo] = "1",
                [OAuth2Parameter.GrantType] = OAuth2GrantType.RefreshToken,
                [OAuth2Parameter.RefreshToken] = refreshTokenSecret
            };

            return dict;
        }

        internal static bool NeedsRefresh(MsalAccessTokenCacheItem oldAccessToken)
        {
            return NeedsRefresh(oldAccessToken, out _);
        }

        internal static bool NeedsRefresh(MsalAccessTokenCacheItem oldAccessToken, out DateTimeOffset? refreshOnWithJitter)
        {
            refreshOnWithJitter = GetRefreshOnWithJitter(oldAccessToken);
            if (refreshOnWithJitter.HasValue && refreshOnWithJitter.Value < DateTimeOffset.UtcNow)
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Fire and forget the fetch action on a background thread.
        /// Do not change to Task and do not await it.
        /// </summary>
        internal static void ProcessFetchInBackground(
            MsalAccessTokenCacheItem oldAccessToken,
            Func<Task<AuthenticationResult>> fetchAction,
            ILoggerAdapter logger,
            IServiceBundle serviceBundle,
            ApiEvent apiEvent,
            string callerSdkId,
            string callerSdkVersion,
            Action<ExecutionResult, IList<KeyValuePair<string, object>>> tagsEnricher = null,
            TokenRequestCoalescer coalescer = null,
            CancellationToken cancellationToken = default)
        {
            var admission = coalescer?.TryEnter();
            if (coalescer is not null && admission is null)
            {
                return;
            }

            var backgroundApiEvent = coalescer is null ? apiEvent : apiEvent.CreateBackgroundEvent();
            _ = Task.Run(async () =>
            {
                using var telemetryScope = coalescer?.RequestContext.UseApiEvent(backgroundApiEvent);
                try
                {
                    var stopwatch = Stopwatch.StartNew();
                    AuthenticationResult authResult;
                    using (admission)
                    {
                        authResult = coalescer is null
                            ? await fetchAction().ConfigureAwait(false)
                            : await coalescer.ExecuteUnderGateAsync(fetchAction, oldAccessToken, cancellationToken, admission).ConfigureAwait(false);
                    }
                    stopwatch.Stop();

                    if (coalescer is not null && authResult is null)
                    {
                        return;
                    }

                    // Proactive refresh runs outside RequestBase.RunAsync, so backfill the result's telemetry
                    // from this operation's event and elapsed time.
                    RequestBase.PopulateSuccessMetadata(
                        authResult.AuthenticationResultMetadata,
                        backgroundApiEvent,
                        stopwatch.ElapsedMilliseconds,
                        Cache.CacheLevel.None);

                    var executionResult = new ExecutionResult { Successful = true, Result = authResult };

                    // Invoke the enricher once for this background refresh and reuse the materialized
                    // tags across every instrument below.
                    IReadOnlyList<KeyValuePair<string, object>> extraTags = OtelEnrichmentHelper.MaterializeExtraTags(
                        tagsEnricher,
                        () => executionResult,
                        logger);

                    serviceBundle.PlatformProxy.OtelInstrumentation.IncrementSuccessCounter(
                        serviceBundle.PlatformProxy.GetProductName(),
                        backgroundApiEvent.ApiId,
                        callerSdkId,
                        callerSdkVersion,
                        TokenSource.IdentityProvider,
                        CacheRefreshReason.ProactivelyRefreshed,
                        Cache.CacheLevel.None,
                        logger,
                        backgroundApiEvent.TokenType,
                        extraTags);

                    serviceBundle.PlatformProxy.OtelInstrumentation.LogRemainingTokenLifetime(
                        serviceBundle.PlatformProxy.GetProductName(),
                        backgroundApiEvent.ApiId,
                        TokenSource.IdentityProvider,
                        Cache.CacheLevel.None,
                        CacheRefreshReason.ProactivelyRefreshed,
                        backgroundApiEvent.TokenType,
                        authResult.ExpiresOn,
                        logger,
                        extraTags);

                    serviceBundle.PlatformProxy.OtelInstrumentation.LogSuccessHttpDuration(
                        serviceBundle.PlatformProxy.GetProductName(),
                        backgroundApiEvent.ApiId,
                        authResult.AuthenticationResultMetadata,
                        logger,
                        extraTags);

                    await InvokeBackgroundRefreshCallbackAsync(serviceBundle, executionResult, logger).ConfigureAwait(false);
                }
                catch (MsalServiceException ex)
                {
                    string logMsg = $"{ProactiveRefreshServiceError} Is exception retryable? {ex.IsRetryable}";
                    logger.ErrorPiiWithPrefix(ex, logMsg);

                    LogBackgroundFailureTelemetry(serviceBundle, backgroundApiEvent, callerSdkId, callerSdkVersion,
                        ex.ErrorCode, ex.StatusCode, ex.ErrorCodesForLogging?.FirstOrDefault(), ex, tagsEnricher, logger);

                    // Background refresh doesn't go through RunAsync, so the exception isn't carrying metadata yet.
                    // Fill it in from apiEvent so the callback can see the HTTP duration and cache-refresh reason.
                    // Total duration stays 0 on purpose - the caller already got a token from the cache.
                    if (ex.AuthenticationResultMetadata == null)
                    {
                        ex.AuthenticationResultMetadata = RequestBase.CreateFailureMetadata(backgroundApiEvent, totalDurationInMs: 0);
                    }

                    await InvokeBackgroundRefreshCallbackAsync(serviceBundle, new ExecutionResult { Successful = false, Exception = ex }, logger).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    logger.WarningPiiWithPrefix(ex, ProactiveRefreshCancellationError);
                    LogBackgroundFailureTelemetry(serviceBundle, backgroundApiEvent, callerSdkId, callerSdkVersion,
                        ex.GetType().Name, httpStatusCode: 0, tagsEnricher: tagsEnricher, logger: logger);

                    // Proactive refresh was canceled (e.g., the linked token source was disposed on shutdown).
                    // This is benign - the foreground caller already holds a cached token - so the completion
                    // callback is intentionally not invoked for cancellation.
                }
                catch (Exception ex)
                {
                    logger.ErrorPiiWithPrefix(ex, ProactiveRefreshGeneralError);
                    LogBackgroundFailureTelemetry(serviceBundle, backgroundApiEvent, callerSdkId, callerSdkVersion,
                        ex.GetType().Name, httpStatusCode: 0, tagsEnricher: tagsEnricher, logger: logger);

                    // ExecutionResult.Exception is typed as MsalException and the callback contract guarantees
                    // it is non-null on failure, so wrap any non-MSAL exception (keeping the original as the
                    // InnerException) rather than handing the callback a null.
                    MsalException msalException = ex as MsalException ??
                        new MsalClientException(MsalError.UnknownError, ex.Message, ex);

                    if (msalException.AuthenticationResultMetadata == null)
                    {
                        msalException.AuthenticationResultMetadata = RequestBase.CreateFailureMetadata(backgroundApiEvent, totalDurationInMs: 0);
                    }

                    await InvokeBackgroundRefreshCallbackAsync(serviceBundle, new ExecutionResult { Successful = false, Exception = msalException }, logger).ConfigureAwait(false);
                }
            });
        }

        // Invokes the app-configured background-refresh completion callback (confidential client and managed
        // identity only). Runs on the fire-and-forget background thread; a throwing callback is caught and
        // logged so it cannot disrupt the refresh.
        private static async Task InvokeBackgroundRefreshCallbackAsync(
            IServiceBundle serviceBundle,
            ExecutionResult executionResult,
            ILoggerAdapter logger)
        {
            Func<ExecutionResult, Task> callback = serviceBundle.Config.OnBackgroundTokenRefreshCompleted;
            if (callback == null)
            {
                return;
            }

            try
            {
                await callback(executionResult).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.WarningPiiWithPrefix(ex, "OnBackgroundTokenRefreshCompleted callback threw an exception; it was suppressed.");
            }
        }

        // Records telemetry for a fire-and-forget background refresh failure: increments the
        // failure counter and records V2 HTTP duration when an HTTP exchange happened.
        // Total duration is deliberately not recorded — the foreground user already received
        // their token from cache, so this latency is not user-facing.
        private static void LogBackgroundFailureTelemetry(
            IServiceBundle serviceBundle,
            ApiEvent apiEvent,
            string callerSdkId,
            string callerSdkVersion,
            string errorCode,
            int httpStatusCode,
            string rawStsErrorCode = null,
            MsalException exception = null,
            Action<ExecutionResult, IList<KeyValuePair<string, object>>> tagsEnricher = null,
            ILoggerAdapter logger = null)
        {
            var otel = serviceBundle.PlatformProxy.OtelInstrumentation;
            var platform = serviceBundle.PlatformProxy.GetProductName();

            // Invoke the enricher once for this background failure and reuse the materialized tags
            // across both instruments below.
            IReadOnlyList<KeyValuePair<string, object>> extraTags = OtelEnrichmentHelper.MaterializeExtraTags(
                tagsEnricher,
                () => new ExecutionResult { Successful = false, Exception = exception },
                logger);

            otel.IncrementFailureCounter(
                platform, errorCode, apiEvent.ApiId, callerSdkId, callerSdkVersion,
                CacheRefreshReason.ProactivelyRefreshed, apiEvent.TokenType, rawStsErrorCode,
                logger, extraTags);

            otel.LogFailureHttpDuration(
                platform, apiEvent, httpStatusCode, logger, extraTags);
        }

        private static Random s_random = new Random();
        private static DateTimeOffset? GetRefreshOnWithJitter(MsalAccessTokenCacheItem msalAccessTokenCacheItem)
        {
            if (msalAccessTokenCacheItem.RefreshOn.HasValue)
            {
                int jitter = s_random.Next(-Constants.DefaultJitterRangeInSeconds, Constants.DefaultJitterRangeInSeconds);
                var refreshOnWithJitter = msalAccessTokenCacheItem.RefreshOn.Value + TimeSpan.FromSeconds(jitter);
                return refreshOnWithJitter;
            }
            
            return null;           
        }
    }
}
