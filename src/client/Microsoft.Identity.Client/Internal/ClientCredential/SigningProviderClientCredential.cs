// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.TelemetryCore;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.Internal.ClientCredential
{
    internal sealed class SigningProviderClientCredential : IClientCredential
    {
        // Prototype resource bounds, not a claim about any service's accepted request size.
        internal const int MaximumAssertionCharacters = 262144;
        private readonly Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> _provider;
        private readonly byte[] _certificate;

        internal SigningProviderClientCredential(
            Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> provider,
            byte[] certificate)
        {
            _provider = provider;
            _certificate = certificate is null ? null : (byte[])certificate.Clone();
        }

        public AssertionType AssertionType => AssertionType.ClientAssertion;

        public async Task<CredentialMaterial> GetCredentialMaterialAsync(CredentialContext context, CancellationToken cancellationToken)
        {
            ClientCredentialGuards.ThrowIfMtlsNotSupported(context, "A signing-only client assertion provider");
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(context.ClientAssertionFmiPath))
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion, "The signing-provider prototype does not support assertion FMI paths.");
            }
            if (context.ExtraClientAssertionClaims?.Length > MaximumAssertionCharacters)
            {
                throw new MsalClientException(MsalError.EncodedTokenTooLong);
            }
            try
            {
                using (ClientAssertionSigningCredential credential = await _provider(
                    context.ToAssertionRequestOptions(cancellationToken)).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (credential is null)
                    {
                        throw new MsalClientException(MsalError.InvalidClientAssertion, "The signing provider returned no credential.");
                    }
                    byte[] certificate = credential.Certificate;
                    if (_certificate is not null && !_certificate.SequenceEqual(certificate))
                    {
                        throw new MsalClientException(MsalError.InvalidClientAssertion,
                            "The signing provider returned a different certificate from the configured public credential. Use dynamic WithCertificate registration for certificate rotation.");
                    }
                    var jwt = new JsonWebToken(context.CryptographyManager, context.ClientId, context.TokenEndpoint,
                        context.ExtraClientAssertionClaims, appendDefaultClaims: true);
                    string input = jwt.CreateProviderSigningInput(credential.Algorithm, certificate, context.SendX5C);
                    if (input.Length > MaximumAssertionCharacters)
                    {
                        throw new MsalClientException(MsalError.EncodedTokenTooLong);
                    }
                    byte[] signature = await credential.SignAsync(Encoding.ASCII.GetBytes(input), cancellationToken).ConfigureAwait(false);
                    string assertion = string.Concat(input, ".", Base64UrlHelpers.Encode(signature));
                    if (assertion.Length > MaximumAssertionCharacters)
                    {
                        throw new MsalClientException(MsalError.EncodedTokenTooLong);
                    }
                    return new CredentialMaterial(new Dictionary<string, string>
                    {
                        { OAuth2Parameter.ClientAssertionType, OAuth2AssertionType.JwtBearer },
                        { OAuth2Parameter.ClientAssertion, assertion }
                    });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (MsalClientException)
            {
                throw;
            }
            catch (Exception)
            {
                // Provider faults must not enter service-failure retry logic or expose key-provider diagnostics.
                throw new MsalClientException(MsalError.InvalidClientAssertion, "The client assertion signing provider failed.");
            }
        }
    }
}
