// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.ApiConfig.Executors;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.TelemetryCore.Internal.Events;

namespace Microsoft.Identity.Client
{
    /// <summary>
    /// Parameter builder for the <see cref="IByUserFederatedIdentityCredential.AcquireTokenByUserFederatedIdentityCredential(IEnumerable{string}, string, string)"/>
    /// operation.
    /// </summary>
#if !SUPPORTS_CONFIDENTIAL_CLIENT
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]  // hide confidential client on mobile
#endif
    public sealed class AcquireTokenByUserFederatedIdentityCredentialParameterBuilder :
        AbstractConfidentialClientAcquireTokenParameterBuilder<AcquireTokenByUserFederatedIdentityCredentialParameterBuilder>
    {
        private AcquireTokenByUserFederatedIdentityCredentialParameters Parameters { get; } = new AcquireTokenByUserFederatedIdentityCredentialParameters();

        internal AcquireTokenByUserFederatedIdentityCredentialParameterBuilder(
            IConfidentialClientApplicationExecutor confidentialClientApplicationExecutor,
            string username,
            string assertion)
            : base(confidentialClientApplicationExecutor)
        {
            Parameters.Username = username;
            Parameters.Assertion = assertion;
        }

        internal AcquireTokenByUserFederatedIdentityCredentialParameterBuilder(
            IConfidentialClientApplicationExecutor confidentialClientApplicationExecutor,
            Guid userObjectId,
            string assertion)
            : base(confidentialClientApplicationExecutor)
        {
            Parameters.UserObjectId = userObjectId;
            Parameters.Assertion = assertion;
        }

        internal static AcquireTokenByUserFederatedIdentityCredentialParameterBuilder Create(
            IConfidentialClientApplicationExecutor confidentialClientApplicationExecutor,
            IEnumerable<string> scopes,
            string username,
            string assertion)
        {
            if (string.IsNullOrEmpty(username))
            {
                throw new ArgumentNullException(nameof(username));
            }

            if (string.IsNullOrEmpty(assertion))
            {
                throw new ArgumentNullException(nameof(assertion));
            }

            return new AcquireTokenByUserFederatedIdentityCredentialParameterBuilder(
                confidentialClientApplicationExecutor, username, assertion)
                .WithScopes(scopes);
        }

        internal static AcquireTokenByUserFederatedIdentityCredentialParameterBuilder Create(
            IConfidentialClientApplicationExecutor confidentialClientApplicationExecutor,
            IEnumerable<string> scopes,
            Guid userObjectId,
            string assertion)
        {
            if (userObjectId == Guid.Empty)
            {
                throw new ArgumentException("userObjectId must not be empty.", nameof(userObjectId));
            }

            if (string.IsNullOrEmpty(assertion))
            {
                throw new ArgumentNullException(nameof(assertion));
            }

            return new AcquireTokenByUserFederatedIdentityCredentialParameterBuilder(
                confidentialClientApplicationExecutor, userObjectId, assertion)
                .WithScopes(scopes);
        }

        /// <summary>
        /// Requests an Identity Assertion Authorization Grant (ID-JAG) using a user federated identity credential.
        /// </summary>
        /// <param name="audience">The external authorization server that will redeem the grant.</param>
        /// <param name="resource">The optional external API resource.</param>
        /// <returns>The builder to chain the .With methods.</returns>
        /// <remarks>
        /// Requires experimental features to be enabled and a tenant configured for the user-FIC grant.
        /// Redeem the returned grant at the external authorization server rather than sending it to an API.
        /// </remarks>
        public AcquireTokenByUserFederatedIdentityCredentialParameterBuilder WithIdJag(string audience, string resource = null)
        {
            ValidateUseOfExperimentalFeature();
            if (string.IsNullOrWhiteSpace(audience))
            {
                throw new ArgumentException("An ID-JAG audience is required.", nameof(audience));
            }
            if (resource is not null && string.IsNullOrWhiteSpace(resource))
            {
                throw new ArgumentException("An ID-JAG resource must be nonempty when specified.", nameof(resource));
            }
            CommonParameters.IdJagAudience = audience;
            CommonParameters.IdJagResource = resource;
            return this;
        }

        /// <summary>
        /// Forces MSAL to refresh the token from the identity provider even if a cached token is available.
        /// </summary>
        /// <param name="forceRefresh"><c>true</c> to bypass the cache; otherwise <c>false</c>. Default is <c>false</c>.</param>
        /// <returns>The builder to chain the .With methods</returns>
        public AcquireTokenByUserFederatedIdentityCredentialParameterBuilder WithForceRefresh(bool forceRefresh)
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
        public AcquireTokenByUserFederatedIdentityCredentialParameterBuilder WithSendX5C(bool withSendX5C)
        {
            Parameters.SendX5C = withSendX5C;
            return this;
        }

        /// <inheritdoc/>
        internal override Task<AuthenticationResult> ExecuteInternalAsync(CancellationToken cancellationToken)
        {
            return ConfidentialClientApplicationExecutor.ExecuteAsync(CommonParameters, Parameters, cancellationToken);
        }

        /// <inheritdoc/>
        internal override ApiEvent.ApiIds CalculateApiEventId()
        {
            return ApiEvent.ApiIds.AcquireTokenByUserFederatedIdentityCredential;
        }

        /// <inheritdoc/>
        protected override void Validate()
        {
            base.Validate();

            if (Parameters.SendX5C == null)
            {
                Parameters.SendX5C = ServiceBundle.Config?.SendX5C ?? false;
            }
        }
    }
}
