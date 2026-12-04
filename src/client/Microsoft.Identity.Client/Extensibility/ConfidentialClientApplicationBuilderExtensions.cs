// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Internal.ClientCredential;

namespace Microsoft.Identity.Client.Extensibility
{
    /// <summary>
    /// Extensibility methods for <see cref="ConfidentialClientApplicationBuilder"/>
    /// </summary>
#if !SUPPORTS_CONFIDENTIAL_CLIENT
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]  // hide confidential client on mobile
#endif
    public static class ConfidentialClientApplicationBuilderExtensions
    {
        /// <summary>
        /// Atomically selects an external signing provider while retaining MSAL-owned assertion construction.
        /// </summary>
        /// <param name="builder">The application builder.</param>
        /// <param name="provider">
        /// Asynchronously resolves a fresh bound signing lease per network attempt. The cancellation token
        /// is in the request options. Concurrent requests require independent leases. Providers are trusted
        /// application code and must validate the key/certificate binding and enforce an asymmetric algorithm policy.
        /// </param>
        /// <param name="certificateOptions">
        /// Optional SendX5C selection. This profile uses x5t#S256 independently of the signing algorithm,
        /// and standard JWS x5c as a one-element base64-DER array. Certificate association and mTLS are
        /// rejected in this prototype, rather than approximated. Full certificate chains and FMI paths
        /// are not supported. Existing WithCertificate header behavior is unchanged.
        /// </param>
        /// <returns>The builder.</returns>
        /// <remarks>
        /// Like existing credential setters, the last credential registration wins. This registration
        /// clears previous certificate options and cache association. No attached private key is required.
        /// Ordinary bearer cache hits do not invoke the provider. There is no assertion cache, automatic
        /// algorithm selection, or fallback to the legacy signer. Service acceptance is a separate requirement.
        /// </remarks>
        public static ConfidentialClientApplicationBuilder WithClientAssertionSigningProvider(
            this ConfidentialClientApplicationBuilder builder,
            Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> provider,
            CertificateOptions certificateOptions = null)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (provider is null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
            if (certificateOptions?.AssociateTokensWithCertificate == true ||
                certificateOptions?.SendCertificateOverMtls == true)
            {
                throw new ArgumentException("Signing-only credentials do not support certificate cache association or mTLS.", nameof(certificateOptions));
            }
            builder.Config.ClientCredential = new SigningProviderClientCredential(provider);
            builder.Config.CertificateOptions = certificateOptions;
            builder.Config.SendX5C = certificateOptions?.SendX5C ?? false;
            builder.Config.CertificateIdToAssociateWithToken = null;
            return builder;
        }

        /// <summary>
        /// Allows setting a callback which returns an access token, based on the passed-in parameters.
        /// MSAL will pass in its authentication parameters to the callback and it is expected that the callback
        /// will construct a <see cref="AppTokenProviderResult"/> and return it to MSAL.
        /// MSAL will cache the token response the same way it does for other authentication results.
        /// </summary>
        /// <remarks>This is part of an extensibility mechanism designed to be used only by Azure SDK in order to
        /// enhance managed identity support. Only client_credential flow is supported.</remarks>
        public static ConfidentialClientApplicationBuilder WithAppTokenProvider(
            this ConfidentialClientApplicationBuilder builder,
            Func<AppTokenProviderParameters, Task<AppTokenProviderResult>> appTokenProvider)
        {
            builder.Config.AppTokenProvider = appTokenProvider ?? throw new ArgumentNullException(nameof(appTokenProvider));
            return builder;
        }

        /// <summary>
        /// Configures an async callback to provide the client credential certificate dynamically.
        /// By default, the callback is invoked before each token acquisition request to the identity provider (including retries).
        /// This enables scenarios such as certificate rotation and dynamic certificate selection based on application context.
        /// </summary>
        /// <param name="builder">The confidential client application builder.</param>
        /// <param name="certificateProvider">
        /// An async callback that provides the certificate based on the application configuration.
        /// Called before each network request to acquire a token, or before cache lookup for
        /// <see cref="IConfidentialClientApplication.AcquireTokenForClient(System.Collections.Generic.IEnumerable{string})"/>
        /// when <see cref="CertificateOptions.AssociateTokensWithCertificate"/> is enabled.
        /// Must return a valid <see cref="X509Certificate2"/> with a private key.</param>
        /// <param name="certificateOptions">Configuration options for the certificate handling.</param>
        /// <returns>The builder to chain additional configuration calls.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="certificateProvider"/> is null.</exception>
        /// <exception cref="MsalClientException">
        /// Thrown at build time if both <see cref="ConfidentialClientApplicationBuilder.WithCertificate(X509Certificate2)"/> 
        /// and this method are configured.
        /// </exception>
        /// <remarks>
        /// <para>Use this overload when the certificate or private-key handle is managed externally and may rotate or become invalid.
        /// The callback should return the current usable certificate and private-key handle for each network token request.</para>
        /// <para>This method cannot be used together with <see cref="ConfidentialClientApplicationBuilder.WithCertificate(X509Certificate2)"/>.</para>
        /// <para>By default, the callback is not invoked when tokens are retrieved from cache, only for network calls.
        /// When <see cref="CertificateOptions.AssociateTokensWithCertificate"/> is enabled for
        /// <see cref="IConfidentialClientApplication.AcquireTokenForClient(System.Collections.Generic.IEnumerable{string})"/>,
        /// the callback runs before cache lookup. The selected certificate's serial number partitions the token cache,
        /// and that certificate is used for the initial network attempt. When <c>OnMsalServiceFailure</c>
        /// requests a retry, the provider is invoked again and the cache association is updated to match
        /// the certificate used by the retry. Tokens are cached under the successful attempt's certificate.</para>
        /// <para>For mTLS transport, return the same certificate object instance while its private-key handle remains usable.
        /// After reacquiring the private-key handle, return a new certificate object instance even when the certificate
        /// thumbprint is unchanged. This allows MSAL to create a new transport handler for the refreshed handle.</para>
        /// <para>The certificate returned by the callback will be used to sign the client assertion (JWT) for that token request.</para>
        /// <para>The callback can perform async operations such as fetching certificates from Azure Key Vault or other secret management systems.</para>
        /// <para>See https://aka.ms/msal-net-client-credentials for more details on client credentials.</para>
        /// </remarks>
        public static ConfidentialClientApplicationBuilder WithCertificate(
            this ConfidentialClientApplicationBuilder builder,
            Func<AssertionRequestOptions, Task<X509Certificate2>> certificateProvider, 
            CertificateOptions certificateOptions)
        {
            if (certificateProvider == null)
            {
                throw new ArgumentNullException(nameof(certificateProvider));
            }
            
            // Create a DynamicCertificateClientCredential with the certificate provider
            // The certificate will be resolved dynamically via the provider in ResolveCertificateAsync
            builder.Config.ClientCredential = new DynamicCertificateClientCredential(
                certificateProvider: certificateProvider);

            builder.Config.SendX5C = certificateOptions?.SendX5C ?? false;
            builder.Config.CertificateOptions = certificateOptions;

            return builder;
        }

        /// <summary>
        /// Configures an async callback that is invoked when MSAL receives an error response from the identity provider (Security Token Service).
        /// The callback determines whether MSAL should retry the token request or propagate the exception.
        /// This callback is invoked after each service failure and can be called multiple times until it returns <c>false</c> or the request succeeds.
        /// </summary>
        /// <param name="builder">The confidential client application builder.</param>
        /// <param name="onMsalServiceFailure">
        /// An async callback that determines whether to retry after a service failure.
        /// Receives the assertion request options and the <see cref="MsalServiceException"/> that occurred.
        /// Returns <c>true</c> to retry the request, or <c>false</c> to stop retrying and propagate the exception.
        /// The callback will be invoked repeatedly after each service failure until it returns <c>false</c> or the request succeeds.
        /// </param>
        /// <returns>The builder to chain additional configuration calls.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="onMsalServiceFailure"/> is null.</exception>
        /// <remarks>
        /// <para>This callback is ONLY triggered for <see cref="MsalServiceException"/> - errors returned by the identity provider (e.g., HTTP 500, 503, throttling).</para>
        /// <para>This callback is NOT triggered for client-side errors (<see cref="MsalClientException"/>) or network failures handled internally by MSAL.</para>
        /// <para>This callback is only invoked for network token acquisition attempts, not when tokens are retrieved from cache.</para>
        /// <para>When the callback returns <c>true</c>, MSAL will invoke the certificate provider (if configured via <see cref="WithCertificate"/>)
        /// before making another token request, enabling certificate rotation scenarios.</para>
        /// <para>MSAL's internal throttling and retry mechanisms will still apply, including respecting Retry-After headers from the identity provider.</para>
        /// <para>To prevent infinite loops, ensure your callback has appropriate termination conditions (e.g., max retry count, timeout).</para>
        /// <para>The callback can perform async operations such as logging to remote services, checking external health endpoints, or querying configuration stores.</para>
        /// </remarks>
        /// <example>
        /// <code>
        /// int retryCount = 0;
        /// var app = ConfidentialClientApplicationBuilder
        ///     .Create(clientId)
        ///     .WithCertificate(async options => await GetCertificateFromKeyVaultAsync(options.TokenEndpoint))
        ///     .OnMsalServiceFailure(async (options, serviceException) =>
        ///     {
        ///         retryCount++;
        ///         await LogExceptionAsync(serviceException);
        ///         
        ///         // Retry up to 3 times for transient service errors (5xx)
        ///         return serviceException.StatusCode >= 500 &amp;&amp; retryCount &lt; 3;
        ///     })
        ///     .Build();
        /// </code>
        /// </example>
        public static ConfidentialClientApplicationBuilder OnMsalServiceFailure(
            this ConfidentialClientApplicationBuilder builder,
            Func<AssertionRequestOptions, ExecutionResult, Task<bool>> onMsalServiceFailure)
        {
            if (onMsalServiceFailure == null)
                throw new ArgumentNullException(nameof(onMsalServiceFailure));

            builder.Config.OnMsalServiceFailure = onMsalServiceFailure;
            return builder;
        }

        /// <summary>
        /// Configures an async callback that is invoked when a token acquisition request completes.
        /// This callback is invoked once per <c>AcquireTokenForClient</c> call, after all retry attempts have been exhausted.
        /// While named <c>OnCompletion</c> for the common case, this callback fires for both successful and failed acquisitions.
        /// This enables scenarios such as telemetry, logging, and custom result handling.
        /// </summary>
        /// <param name="builder">The confidential client application builder.</param>
        /// <param name="onCompletion">
        /// An async callback that receives the assertion request options and the execution result.
        /// The result contains either the successful <see cref="AuthenticationResult"/> or the <see cref="MsalException"/> that occurred.
        /// This callback is invoked after all retries have been exhausted (if an <see cref="OnMsalServiceFailure"/> handler is configured).
        /// </param>
        /// <returns>The builder to chain additional configuration calls.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="onCompletion"/> is null.</exception>
        /// <remarks>
        /// <para>This callback is invoked for both successful and failed token acquisitions. Check <see cref="ExecutionResult.Successful"/> to determine the outcome.</para>
        /// <para>This callback is only invoked for network token acquisition attempts, not when tokens are retrieved from cache.</para>
        /// <para>When the caller cancels an in-flight foreground token HTTP request sent by MSAL, MSAL awaits this callback once before
        /// propagating the original cancellation. The callback receives <see cref="ExecutionResult.Successful"/> set to
        /// <c>false</c> and a <see cref="MsalClientException"/> with error code <see cref="MsalError.AuthenticationCanceledError"/>
        /// and the original cancellation exception as its inner exception.</para>
        /// <para>This cancellation notification does not apply before the token HTTP request starts (including certificate loading and
        /// before-token-request callbacks), to <see cref="WithAppTokenProvider"/>, or to proactive background refresh. The callback is not
        /// guaranteed for failures before token acquisition or unexpected non-MSAL exceptions. Certificate ownership
        /// remains with the application; this notification does not establish that other requests have finished using a certificate.</para>
        /// <para>If multiple calls to <c>OnCompletion</c> are made, only the last configured callback will be used.</para>
        /// <para>Exceptions thrown by this callback will be caught and logged internally to prevent disruption of the authentication flow.</para>
        /// <para>The callback is invoked on the same thread/context as the token acquisition request.</para>
        /// <para>The callback can perform async operations such as sending telemetry to Application Insights, persisting logs to databases, or triggering webhooks.</para>
        /// </remarks>
        /// <example>
        /// <code>
        /// var app = ConfidentialClientApplicationBuilder
        ///     .Create(clientId)
        ///     .WithCertificate(certificate)
        ///     .OnCompletion(async (options, result) =>
        ///     {
        ///         if (result.Successful)
        ///         {
        ///             await telemetry.TrackEventAsync("TokenAcquired", new { ClientId = options.ClientID });
        ///         }
        ///         else
        ///         {
        ///             await telemetry.TrackExceptionAsync(result.Exception);
        ///         }
        ///     })
        ///     .Build();
        /// </code>
        /// </example>
        public static ConfidentialClientApplicationBuilder OnCompletion(
            this ConfidentialClientApplicationBuilder builder,
            Func<AssertionRequestOptions, ExecutionResult, Task> onCompletion)
        {
            if (onCompletion == null)
            {
                throw new ArgumentNullException(nameof(onCompletion));
            }

            builder.Config.OnCompletion = onCompletion;
            return builder;
        }

        /// <summary>
        /// Configures an async callback invoked when a fire-and-forget background (proactive) token refresh completes.
        /// Proactive refresh runs on a background thread after the caller has already received a valid cached token,
        /// so its outcome (latency, failures) is otherwise unobservable. This callback surfaces it, e.g. for telemetry.
        /// </summary>
        /// <param name="builder">The confidential client application builder.</param>
        /// <param name="onBackgroundTokenRefreshCompleted">
        /// An async callback that receives the <see cref="ExecutionResult"/> of the background refresh. On success,
        /// <see cref="ExecutionResult.Result"/> holds the refreshed token; on failure, <see cref="ExecutionResult.Exception"/>
        /// holds the exception, whose <see cref="MsalException.AuthenticationResultMetadata"/> carries the failed
        /// attempt's HTTP duration.
        /// </param>
        /// <returns>The builder to chain additional configuration calls.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="onBackgroundTokenRefreshCompleted"/> is null.</exception>
        /// <remarks>
        /// <para>Invoked on a background thread. Check <see cref="ExecutionResult.Successful"/> to determine the outcome.</para>
        /// <para>Exceptions thrown by this callback are caught and logged internally so they cannot disrupt the refresh.</para>
        /// </remarks>
        public static ConfidentialClientApplicationBuilder OnBackgroundTokenRefreshCompleted(
            this ConfidentialClientApplicationBuilder builder,
            Func<ExecutionResult, Task> onBackgroundTokenRefreshCompleted)
        {
            if (onBackgroundTokenRefreshCompleted == null)
            {
                throw new ArgumentNullException(nameof(onBackgroundTokenRefreshCompleted));
            }

            builder.Config.OnBackgroundTokenRefreshCompleted = onBackgroundTokenRefreshCompleted;
            return builder;
        }
    }
}
