// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.TelemetryCore;

namespace Microsoft.Identity.Client.Internal.ClientCredential
{
#pragma warning disable SYSLIB5006 // Composite credentials require explicit experimental opt-in.
    internal sealed class CompositeCertificateClientCredential : IClientCredential
    {
        private readonly CompositeMLDsa _key;

        internal X509Certificate2 Certificate { get; }
        public AssertionType AssertionType => AssertionType.CertificateWithoutSni;

        internal CompositeCertificateClientCredential(X509Certificate2 certificate, CompositeMLDsa compositeKey)
        {
            Certificate = certificate ?? throw new ArgumentNullException(nameof(certificate));
            _key = compositeKey ?? throw new ArgumentNullException(nameof(compositeKey));
            ClientAssertionSigningProfile.ResolveComposite(certificate, compositeKey);
        }

        public Task<CredentialMaterial> GetCredentialMaterialAsync(
            CredentialContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClientCredentialGuards.ThrowIfMtlsNotSupported(context, "A composite assertion signing credential");

            var jwt = new JsonWebToken(
                context.CryptographyManager, context.ClientId, context.TokenEndpoint,
                context.ExtraClientAssertionClaims, appendDefaultClaims: true);
            string assertion = jwt.Sign(Certificate, _key, context.SendX5C);
            return Task.FromResult(new CredentialMaterial(new Dictionary<string, string>
            {
                { OAuth2Parameter.ClientAssertionType, OAuth2AssertionType.JwtBearer },
                { OAuth2Parameter.ClientAssertion, assertion }
            }, resolvedCertificate: Certificate));
        }
    }
#pragma warning restore SYSLIB5006
}
