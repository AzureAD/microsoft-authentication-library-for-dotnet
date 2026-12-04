// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Identity.Test.KeySigning;

internal static class Program
{
    private static async Task Main()
    {
#if NETFRAMEWORK
        using (RSA key = new RSACng(2048))
#else
        using (RSA key = RSA.Create(2048))
#endif
        using (X509Certificate2 certificate = new CertificateRequest("CN=Local legacy sample", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)))
        using (var transport = new ControlledTransport())
        {
            var app = transport.Builder().WithCertificate(certificate).Build();
            await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);
            if (transport.Assertions.Count != 1)
            { throw new InvalidOperationException("No assertion was captured."); }
            Console.WriteLine("PASS: unchanged WithCertificate; packed MSAL core only; controlled HTTP, not Entra.");
        }
    }
}
