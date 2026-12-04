// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;

internal static class Program
{
    private static void Main()
    {
        var builder = ConfidentialClientApplicationBuilder.Create("22222222-2222-2222-2222-222222222222");
        foreach (string binding in BaselineCalls.Bindings(builder))
        { Console.WriteLine(binding); }
#if NETFRAMEWORK
        using (RSA key = new RSACng(2048))
#else
        using (RSA key = RSA.Create(2048))
#endif
        using (X509Certificate2 certificate = new CertificateRequest("CN=Local overload compatibility", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)))
#if NET10_0_OR_GREATER
        using (X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData))
#else
        using (var publicOnly = new X509Certificate2(certificate.RawData))
#endif
        {
            Action[] legacy = {
                () => builder.WithCertificate(publicOnly),
                () => builder.WithCertificate(publicOnly, true),
                () => builder.WithCertificate(publicOnly, sendX5C: true),
                () => builder.WithCertificate(publicOnly, new CertificateOptions()),
                () => builder.WithCertificate(publicOnly, certificateOptions: null),
                () => builder.WithCertificate(publicOnly, null)
            };
            foreach (Action configure in legacy)
            {
                bool rejected = false;
                try
                { configure(); }
                catch (MsalClientException) { rejected = true; }
                if (!rejected)
                { throw new InvalidOperationException("Legacy private-key validation changed."); }
            }
        }
        Console.WriteLine("PASS: baseline method-group targets and six legacy private-key checks.");
    }
}
