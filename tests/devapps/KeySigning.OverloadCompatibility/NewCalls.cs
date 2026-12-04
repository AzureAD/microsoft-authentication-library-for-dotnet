// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;

internal static class NewCalls
{
    internal static void Compile(ConfidentialClientApplicationBuilder builder, X509Certificate2 certificate,
        CertificateOptions options, Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> provider)
    {
        builder.WithCertificate(certificate, signingProvider: provider);
        builder.WithCertificate(certificate, signingProvider: provider, certificateOptions: options);
        builder.WithCertificate(certificateOptions: new CertificateOptions { SendX5C = true },
            certificate: certificate, signingProvider: provider);
        builder.WithCertificate(certificate, signingProvider: provider, certificateOptions: default);
        builder.WithCertificate(certificateOptions: null, signingProvider: provider);
        builder.WithCertificate(signingProvider: provider, certificateOptions: options);
        Func<X509Certificate2, Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>>, CertificateOptions,
            ConfidentialClientApplicationBuilder> pinned = builder.WithCertificate;
        Func<CertificateOptions, Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>>,
            ConfidentialClientApplicationBuilder> dynamic = builder.WithCertificate;
        GC.KeepAlive(pinned);
        GC.KeepAlive(dynamic);
    }
}
