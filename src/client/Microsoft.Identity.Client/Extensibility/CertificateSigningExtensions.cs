// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Internal.ClientCredential;

namespace Microsoft.Identity.Client.Extensibility
{
    /// <summary>Certificate authentication using an optional external signing provider and MSAL-owned assertions.</summary>
#if !SUPPORTS_CONFIDENTIAL_CLIENT
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
#endif
    public static class CertificateSigningExtensions
    {
        /// <summary>Atomically registers a public certificate and its external signing provider.</summary>
        /// <param name="builder">The application builder.</param>
        /// <param name="certificate">The configured public credential. Its DER is captured defensively; no attached private key is required.</param>
        /// <param name="signingProvider">Resolves a fresh bound lease per attempt. It must return this same certificate and establish private-key ownership.</param>
        /// <param name="certificateOptions">Optional SendX5C selection. Certificate cache association and mTLS are rejected.</param>
        /// <returns>The builder.</returns>
        /// <remarks>
        /// A changed certificate fails locally before assertion signing. For certificate rotation, use the
        /// options-first overload instead. This is an extension method so existing instance overloads,
        /// including WithCertificate(certificate, null), keep their existing binding and validation.
        /// </remarks>
        public static ConfidentialClientApplicationBuilder WithCertificate(
            this ConfidentialClientApplicationBuilder builder,
            X509Certificate2 certificate,
            Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> signingProvider,
            CertificateOptions certificateOptions = null)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }
            return Register(builder, signingProvider, certificateOptions, certificate.RawData);
        }

        /// <summary>Atomically resolves a complete certificate/key/algorithm/version lease on each signing attempt.</summary>
        /// <param name="builder">The application builder.</param>
        /// <param name="certificateOptions">SendX5C selection, or null for defaults. Certificate cache association and mTLS are rejected.</param>
        /// <param name="signingProvider">A trusted provider resolving one complete bound credential per attempt, including retries.</param>
        /// <returns>The builder.</returns>
        /// <remarks>
        /// Pass both arguments, preferably by name. Required options precede the provider to avoid competing
        /// with existing callback-first certificate lambdas and method groups. No certificate is pinned:
        /// the provider atomically selects its certificate and matching private key.
        /// Last credential registration wins and clears earlier certificate options and cache association.
        /// Bearer cache hits do not resolve a provider. There is no assertion cache or algorithm fallback.
        /// Full chains, mTLS and assertion FMI are not supported. Service acceptance is a separate requirement.
        /// </remarks>
        public static ConfidentialClientApplicationBuilder WithCertificate(
            this ConfidentialClientApplicationBuilder builder,
            CertificateOptions certificateOptions,
            Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> signingProvider)
        {
            return Register(builder, signingProvider, certificateOptions, null);
        }

        private static ConfidentialClientApplicationBuilder Register(
            ConfidentialClientApplicationBuilder builder,
            Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> signingProvider,
            CertificateOptions certificateOptions,
            byte[] certificate)
        {
            if (builder is null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            if (signingProvider is null)
            {
                throw new ArgumentNullException(nameof(signingProvider));
            }
            if (certificate is not null &&
                (certificate.Length == 0 || certificate.Length > ClientAssertionSigningCredential.MaximumCertificateBytes))
            {
                throw new ArgumentException("The certificate exceeds the signing profile bounds.", nameof(certificate));
            }
            if (certificateOptions?.AssociateTokensWithCertificate == true ||
                certificateOptions?.SendCertificateOverMtls == true)
            {
                throw new ArgumentException("Signing-only certificates do not support certificate cache association or mTLS.", nameof(certificateOptions));
            }
            var credential = new SigningProviderClientCredential(signingProvider, certificate);
            builder.Config.ClientCredential = credential;
            builder.Config.CertificateOptions = certificateOptions;
            builder.Config.SendX5C = certificateOptions?.SendX5C ?? false;
            builder.Config.CertificateIdToAssociateWithToken = null;
            return builder;
        }
    }
}
