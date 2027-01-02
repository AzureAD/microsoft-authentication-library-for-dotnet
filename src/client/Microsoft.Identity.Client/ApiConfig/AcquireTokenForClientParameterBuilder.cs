// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.ApiConfig.Executors;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.AuthScheme.Bearer;
using Microsoft.Identity.Client.AuthScheme.PoP;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Internal.ClientCredential;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.TelemetryCore.Internal.Events;

namespace Microsoft.Identity.Client
{
    /// <summary>
    /// Builder for AcquireTokenForClient (used in client credential flows, in daemon applications).
    /// See https://aka.ms/msal-net-client-credentials
    /// </summary>
#if !SUPPORTS_CONFIDENTIAL_CLIENT
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]  // hide confidential client on mobile
#endif
    public sealed class AcquireTokenForClientParameterBuilder :
        AbstractConfidentialClientAcquireTokenParameterBuilder<AcquireTokenForClientParameterBuilder>
    {
        internal AcquireTokenForClientParameters Parameters { get; } = new AcquireTokenForClientParameters();

        /// <inheritdoc/>
        internal AcquireTokenForClientParameterBuilder(IConfidentialClientApplicationExecutor confidentialClientApplicationExecutor)
            : base(confidentialClientApplicationExecutor)
        {
        }

        internal static AcquireTokenForClientParameterBuilder Create(
            IConfidentialClientApplicationExecutor confidentialClientApplicationExecutor,
            IEnumerable<string> scopes)
        {
            var builder = new AcquireTokenForClientParameterBuilder(confidentialClientApplicationExecutor).WithScopes(scopes);

            if (!string.IsNullOrEmpty(confidentialClientApplicationExecutor.ServiceBundle.Config.CertificateIdToAssociateWithToken))
            {
                builder.WithAdditionalCacheKeyComponents(new SortedList<string, Func<CancellationToken, Task<string>>>
                {
                    { Constants.CertSerialNumber, (CancellationToken ct) => { return Task.FromResult(confidentialClientApplicationExecutor.ServiceBundle.Config.CertificateIdToAssociateWithToken); } }
                });
            }

            return builder;
        }

        /// <summary>
        /// Specifies if the client application should ignore access tokens when reading the token cache. 
        /// New tokens will still be written to the application token cache.
        /// By default the token is taken from the application token cache (forceRefresh=false)
        /// </summary>
        /// <param name="forceRefresh">
        /// If <c>true</c>, the request will ignore cached access tokens on read, but will still write them to the cache once obtained from the identity provider. The default is <c>false</c>
        /// </param>
        /// <remarks>
        /// Do not use this flag except in well understood cases. Identity providers will throttle clients that make too many similar token requests.
        /// </remarks>
        /// <returns>The builder to chain the .With methods</returns>
        public AcquireTokenForClientParameterBuilder WithForceRefresh(bool forceRefresh)
        {
            Parameters.ForceRefresh = forceRefresh;
            return this;
        }

        /// <summary>
        /// Applicable to first-party applications only, this method also allows to specify 
        /// if the <see href="https://datatracker.ietf.org/doc/html/rfc7517#section-4.7">x5c claim</see> should be sent to Azure AD.
        /// Sending the x5c enables application developers to achieve easy certificate roll-over in Azure AD:
        /// this method will send the certificate chain to Azure AD along with the token request,
        /// so that Azure AD can use it to validate the subject name based on a trusted issuer policy.
        /// This saves the application admin from the need to explicitly manage the certificate rollover
        /// (either via portal or PowerShell/CLI operation). For details see https://aka.ms/msal-net-sni
        /// </summary>
        /// <param name="withSendX5C"><c>true</c> if the x5c should be sent. Otherwise <c>false</c>.
        /// The default is <c>false</c></param>
        /// <returns>The builder to chain the .With methods</returns>
        public AcquireTokenForClientParameterBuilder WithSendX5C(bool withSendX5C)
        {
            Parameters.SendX5C = withSendX5C;
            return this;
        }

        /// <summary>
        /// Requests a certificate-bound token for use with mTLS (Mutual TLS) at the resource.
        /// A certificate credential or a bound federated assertion uses the same certificate at
        /// the token endpoint and the resource. With experimental features enabled and a string-returning
        /// bearer assertion callback, MSAL manages an independent resource key instead. The key is shared
        /// by the process and rotated about every five days. On Windows it is a persisted CNG key, because
        /// Schannel cannot use ephemeral keys for TLS client authentication; MSAL deletes retired keys
        /// but cannot delete the current key if the process exits.
        /// For more information, refer to the <see href="https://aka.ms/mtls-pop">Proof-of-Possession documentation</see>.
        /// </summary>
        /// <remarks>
        /// Present <see cref="AuthenticationResult.BindingCertificate"/> at the resource.
        /// For an MSAL-managed key, do not dispose the certificate; cached tokens can still use it.
        /// With a bearer federated assertion, the request includes a <c>req_cnf_proof</c> signed over the
        /// client assertion. <c>OnBeforeTokenRequest</c> handlers run after it is added; a handler that
        /// changes the client assertion invalidates the proof.
        /// </remarks>
        /// <returns>The current instance of <see cref="AcquireTokenForClientParameterBuilder"/> to enable method chaining.</returns>
        public AcquireTokenForClientParameterBuilder WithMtlsProofOfPossession() =>
            WithMtlsProofOfPossessionCore(null);

        /// <summary>
        /// Experimental: exchange a bearer federated assertion for a token bound to a caller-owned
        /// key. Configure the application with <c>WithExperimentalFeatures()</c> and a string-returning
        /// <c>WithClientAssertion</c> callback.
        /// </summary>
        /// <param name="bindingKey">The signing key for the resource certificate, not the token endpoint.</param>
        /// <remarks>
        /// MSAL creates and renews a seven-day certificate. Use the returned
        /// <see cref="AuthenticationResult.BindingCertificate"/> for mTLS at the resource.
        /// Do not dispose this shared certificate. Independent binding requires the .NET Framework 4.7.2
        /// or .NET 8+ MSAL asset on a confidential client platform.
        /// </remarks>
        /// <returns>The builder for chaining calls.</returns>
        public AcquireTokenForClientParameterBuilder WithMtlsProofOfPossession(MtlsPopKey bindingKey)
        {
            ValidateUseOfExperimentalFeature();
            return WithMtlsProofOfPossessionCore(bindingKey ?? throw new ArgumentNullException(nameof(bindingKey)));
        }

        private AcquireTokenForClientParameterBuilder WithMtlsProofOfPossessionCore(MtlsPopKey bindingKey)
        {
            // Two distinct models:
            // 1. Bearer FIC -> mTLS PoP token. Only string-returning WithClientAssertion callbacks
            //    (ClientAssertionStringDelegateCredential) are bearer FICs: their assertion carries no
            //    certificate, so the resource key is independent of token-endpoint authentication.
            //    Typed ClientSignedAssertion callbacks are not included, because whether they return a
            //    certificate is only known after invoking them.
            // 2. Certificate credential or bound FIC -> mTLS PoP token. The token is bound to the
            //    certificate used for token-endpoint mTLS.
            if (ServiceBundle.Config.ExperimentalFeaturesEnabled &&
                ServiceBundle.Config.ClientCredential is ClientAssertionStringDelegateCredential bearerFic)
            {
                return WithIndependentMtlsPopBinding(bearerFic, bindingKey);
            }

            if (bindingKey is not null)
            {
                throw new MsalClientException(MsalError.InvalidCredentialMaterial, MsalErrorMessage.MtlsPopKeyRequiresBearerFic);
            }

            return WithCredentialBoundMtlsPop();
        }

        private AcquireTokenForClientParameterBuilder WithIndependentMtlsPopBinding(
            ClientAssertionStringDelegateCredential bearerFic,
            MtlsPopKey callerKey)
        {
            Parameters.IndependentMtlsPopBinding = (bearerFic.BindingKeys, callerKey);
            return this;
        }

        private AcquireTokenForClientParameterBuilder WithCredentialBoundMtlsPop()
        {
            if (ServiceBundle.Config.ClientCredential is CertificateClientCredential certificateCredential)
            {
                if (certificateCredential.Certificate == null)
                {
                    throw new MsalClientException(
                    MsalError.MtlsCertificateNotProvided,
                    MsalErrorMessage.MtlsCertificateNotProvidedMessage);
                }

                CommonParameters.AuthenticationOperation = new MtlsPopAuthenticationOperation(certificateCredential.Certificate);
                CommonParameters.MtlsCertificate = certificateCredential.Certificate;               
            }

            // Bound FICs resolve their certificate per request in MtlsPopParametersInitializer.
            CommonParameters.IsMtlsPopRequested = true;
            return this;
        }

        /// <summary>
        /// Please use WithAzureRegion on the ConfidentialClientApplicationBuilder object
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("Use WithAzureRegion on the ConfidentialClientApplicationBuilder object", true)]
        public AcquireTokenForClientParameterBuilder WithAzureRegion(bool useAzureRegion)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Please use WithAzureRegion on the ConfidentialClientApplicationBuilder object
        /// </summary>        
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("Use WithAzureRegion on the ConfidentialClientApplicationBuilder object", true)]
        public AcquireTokenForClientParameterBuilder WithPreferredAzureRegion(bool useAzureRegion = true, string regionUsedIfAutoDetectFails = "", bool fallbackToGlobal = true)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Specifies an identity attribute to include in the token request.
        /// The attribute values will be returned as a claim in the token called "xms_attr"
        /// in the access token claims. This is typically used with FMI (Federated Managed Identity) scenarios.
        /// Example attribute json: "{\"sg1\":\"0000-00000-0001\",\"sg2\":[\"0000-00000-0002\",\"0000-00000-0003\",\"0000-00000-0004\"]}"
        /// </summary>
        /// <param name="attributeJson">The attribute value to include in the request</param>
        /// <returns>The builder to chain method calls</returns>
        /// <remarks>
        /// The attribute value is included in the cache key, so different attribute values will result in different cache entries.
        /// This ensures that tokens with different attributes are not confused with each other.
        /// This method does not require experimental features to be enabled. Attribute issuance remains subject to identity provider configuration.
        /// </remarks>
        public AcquireTokenForClientParameterBuilder WithAttributes(string attributeJson)
        {
            if (string.IsNullOrWhiteSpace(attributeJson))
            {
                throw new ArgumentNullException(nameof(attributeJson));
            }
            var extraBodyParams = new Dictionary<string, Func<CancellationToken, Task<string>>>
            {
                { OAuth2Parameter.Attributes, _ => Task.FromResult(attributeJson) }
            };

            AbstractConfidentialClientAcquireTokenParameterBuilderExtension
                .WithExtraBodyParameters<AcquireTokenForClientParameterBuilder>(this, extraBodyParams);

            return this;
        }

        /// <summary> 
        /// Adds an fmi_path parameter to the request. It modifies the subject of the token. 
        /// </summary>
        public AcquireTokenForClientParameterBuilder WithFmiPath(string pathSuffix)
        {
           if (string.IsNullOrWhiteSpace(pathSuffix))
            {
                throw new ArgumentNullException(nameof(pathSuffix));
            }

            var cacheKey = new SortedList<string, Func<CancellationToken, Task<string>>>
            { 
                { OAuth2Parameter.FmiPath, (CancellationToken ct) => {return Task.FromResult(pathSuffix);} } 
            };

            this.WithAdditionalCacheKeyComponents(cacheKey);

            CommonParameters.FmiPathSuffix = pathSuffix;

            return this;
        }

        /// <inheritdoc/>
        internal override Task<AuthenticationResult> ExecuteInternalAsync(CancellationToken cancellationToken)
        {
            return ConfidentialClientApplicationExecutor.ExecuteAsync(CommonParameters, Parameters, cancellationToken);
        }

        /// <inheritdoc/>
        /// <seealso cref="ConfidentialClientApplicationBuilder.Validate"/> for a comment inside this function for AzureRegion.
        protected override void Validate()
        {
            base.Validate();

            if (Parameters.IndependentMtlsPopBinding is not null)
            {
                if (CommonParameters.AuthenticationOperation is not BearerAuthenticationOperation)
                {
                    throw new MsalClientException(MsalError.InvalidCredentialMaterial, MsalErrorMessage.MtlsPopConflictingTokenType);
                }

                // An app token provider bypasses the token endpoint, so the returned token would not be bound.
                if (ServiceBundle.Config.AppTokenProvider is not null)
                {
                    throw new MsalClientException(MsalError.InvalidCredentialMaterial, MsalErrorMessage.MtlsPopBindingNotSupportedWithAppTokenProvider);
                }
            }

            // Force refresh + AccessTokenHashToRefresh APIs cannot be used together
            if (Parameters.ForceRefresh && !string.IsNullOrEmpty(Parameters.AccessTokenHashToRefresh))
            {
                throw new MsalClientException(
                    MsalError.ForceRefreshNotCompatibleWithTokenHash,
                    MsalErrorMessage.ForceRefreshAndTokenHasNotCompatible);
            }

            if (Parameters.SendX5C == null)
            {
                Parameters.SendX5C = this.ServiceBundle.Config.SendX5C;
            }
        }

        /// <inheritdoc/>
        internal override ApiEvent.ApiIds CalculateApiEventId()
        {
            return ApiEvent.ApiIds.AcquireTokenForClient;
        }
    }
}
