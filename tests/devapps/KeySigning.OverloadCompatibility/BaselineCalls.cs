// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;

internal static class BaselineCalls
{
    internal static void Compile(ConfidentialClientApplicationBuilder builder, X509Certificate2 certificate,
        CertificateOptions certificateOptions, Func<AssertionRequestOptions, Task<X509Certificate2>> callback)
    {
        builder.WithCertificate(certificate);
        builder.WithCertificate(default);
        builder.WithCertificate(certificate, true);
        builder.WithCertificate(certificate, sendX5C: true);
        builder.WithCertificate(certificate, certificateOptions);
        builder.WithCertificate(certificate, certificateOptions: null);
        builder.WithCertificate(certificate, null);
        builder.WithCertificate(certificate, default(bool));
        builder.WithCertificate(certificate, default(CertificateOptions));
        builder.WithCertificate(certificate: certificate, sendX5C: default);
        builder.WithCertificate(certificate: certificate, certificateOptions: default);
        builder.WithCertificate(default(X509Certificate2), null);
        builder.WithCertificate(null, null);
        builder.WithCertificate(callback, null);
        builder.WithCertificate(default(Func<AssertionRequestOptions, Task<X509Certificate2>>), null);
        builder.WithCertificate(Resolve, certificateOptions);
        builder.WithCertificate(_ => Task.FromResult(certificate), default);
#pragma warning disable VSTHRD114 // Compile-only probes for existing null/default callback binding.
        builder.WithCertificate(_ => null, null);
        builder.WithCertificate(_ => default, null);
#pragma warning restore VSTHRD114
        builder.WithCertificate(_ => throw new InvalidOperationException(), null);
        builder.WithCertificate(async _ => { await Task.Yield(); return certificate; }, null);
        builder.WithCertificate(certificateProvider: callback, certificateOptions: default);
        ConfidentialClientApplicationBuilderExtensions.WithCertificate(builder, null, null);
    }

    internal static string[] Bindings(ConfidentialClientApplicationBuilder builder)
    {
        Func<X509Certificate2, ConfidentialClientApplicationBuilder> one = builder.WithCertificate;
        Func<X509Certificate2, bool, ConfidentialClientApplicationBuilder> boolean = builder.WithCertificate;
        Func<X509Certificate2, CertificateOptions, ConfidentialClientApplicationBuilder> options = builder.WithCertificate;
        Func<Func<AssertionRequestOptions, Task<X509Certificate2>>, CertificateOptions, ConfidentialClientApplicationBuilder> dynamic = builder.WithCertificate;
        Func<ConfidentialClientApplicationBuilder, Func<AssertionRequestOptions, Task<X509Certificate2>>, CertificateOptions,
            ConfidentialClientApplicationBuilder> qualified = ConfidentialClientApplicationBuilderExtensions.WithCertificate;
        return new[] { Describe(one), Describe(boolean), Describe(options), Describe(dynamic), Describe(qualified) };
    }

    private static string Describe(Delegate binding)
    {
        var method = binding.Method;
        return method.DeclaringType.FullName + "." + method.Name + "(" +
            string.Join(",", Array.ConvertAll(method.GetParameters(), parameter => parameter.ParameterType.ToString())) + ")";
    }

    private static Task<X509Certificate2> Resolve(AssertionRequestOptions options) => Task.FromResult<X509Certificate2>(null);
}
