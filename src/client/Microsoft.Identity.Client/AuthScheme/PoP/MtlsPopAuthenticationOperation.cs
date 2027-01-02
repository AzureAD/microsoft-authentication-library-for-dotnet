// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.AuthScheme.PoP
{
    internal class MtlsPopAuthenticationOperation : IAuthenticationOperation2
    {
        public MtlsPopAuthenticationOperation(X509Certificate2 mtlsCert)
        {
            BindingCertificate = mtlsCert;
            KeyId = mtlsCert.ComputeX5tS256KeyId();
        }

        internal X509Certificate2 BindingCertificate { get; }

        internal DateTimeOffset BindingCertificateNotAfter => BindingCertificate.NotAfter.ToUniversalTime();

        // A token is usable only if the binding certificate outlives it by the expiration buffer.
        // Applied to the stored cache item's ExpiresOn both when saving and when reading the cache.
        internal bool CanBind(DateTimeOffset tokenExpiresOn) =>
            tokenExpiresOn < BindingCertificateNotAfter - Constants.AccessTokenExpirationBuffer;

        public int TelemetryTokenType => TelemetryTokenTypeConstants.MtlsPop;

        public string AuthorizationHeaderPrefix => Constants.MtlsPoPAuthHeaderPrefix;

        public string AccessTokenType => Constants.MtlsPoPTokenType;

        public string KeyId { get; }

        public IReadOnlyDictionary<string, string> GetTokenRequestParams()
        {
            return new Dictionary<string, string>
            {
                { OAuth2Parameter.TokenType, Constants.MtlsPoPTokenType }
            };
        }

        public Task FormatResultAsync(AuthenticationResult authenticationResult, CancellationToken cancellationToken = default)
        {
            FormatResult(authenticationResult);
            return Task.CompletedTask;
        }

        public void FormatResult(AuthenticationResult authenticationResult)
        {
            authenticationResult.BindingCertificate = BindingCertificate;
        }

        public Task<bool> ValidateCachedTokenAsync(MsalCacheValidationData cachedTokenData)
        {
            // no-op
            return Task.FromResult(true);
        }
    }
}
