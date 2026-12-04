// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#pragma warning disable SYSLIB5006 // Local sample provisioning/verification, never a public contract.
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using KeySigning.ExternalProvider;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.KeySigning;
using Microsoft.Identity.Test.KeySigning;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        string mode = args.Length == 0 ? "mldsa" : args[0];
        if (mode == "rsa")
        {
#if NETFRAMEWORK
            using (RSA key = new RSACng(2048))
#else
            using (RSA key = RSA.Create(2048))
#endif
            using (X509Certificate2 issued = new CertificateRequest("CN=Local RSA sample", key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)))
            using (X509Certificate2 certificate = PublicOnly(issued))
            {
                await Run(certificate, KeySigningProviders.ForRsa(certificate, key, "PS256", "rsa-version-1"),
                    "PS256", (input, signature) => key.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)).ConfigureAwait(false);
            }
        }
        else if (mode == "ecdsa")
        {
            using (ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            using (X509Certificate2 issued = new CertificateRequest("CN=Local ECDSA sample", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)))
            using (X509Certificate2 certificate = PublicOnly(issued))
            {
                await Run(certificate, ExternalEcdsaProvider.Create(certificate, key), "ES256",
                    (input, signature) => key.VerifyData(input, signature, HashAlgorithmName.SHA256)).ConfigureAwait(false);
            }
        }
        else if (mode == "mldsa")
        {
            using (X509Certificate2 certificate = CreateMlDsaCertificate())
            using (MLDsa publicKey = certificate.GetMLDsaPublicKey())
            {
                await Run(certificate, DotNetMlDsaSigningProviders.ForCertificate(certificate, "ML-DSA-65", "ml-dsa-version-1"),
                    "ML-DSA-65", (input, signature) => publicKey.VerifyData(input, signature, Array.Empty<byte>())).ConfigureAwait(false);
            }
        }
        else
        {
            throw new ArgumentException("Select rsa, ecdsa or mldsa.");
        }
    }

    private static async Task Run(X509Certificate2 certificate, Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> provider,
        string algorithm, Func<byte[], byte[], bool> verify)
    {
        using (var transport = new ControlledTransport())
        {
            var app = transport.Builder().WithCertificate(certificate, signingProvider: provider,
                certificateOptions: new CertificateOptions { SendX5C = true }).Build();
            await app.AcquireTokenForClient(ControlledTransport.Scopes).ExecuteAsync().ConfigureAwait(false);
            string assertion = transport.Assertions.Single();
            string[] parts = assertion.Split('.');
            byte[] input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
            string base64 = parts[2].Replace('-', '+').Replace('_', '/');
            byte[] signature = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
            if (!verify(input, signature))
            { throw new CryptographicException("The captured assertion did not verify."); }
            Console.WriteLine("PASS: " + algorithm + "; MSAL-owned assertion; packed consumer; controlled HTTP, not Entra.");
            Console.WriteLine("Assertion bytes=" + Encoding.ASCII.GetByteCount(assertion) + "; encoded form bytes=" +
                Encoding.UTF8.GetByteCount(transport.Bodies.Single()));
        }
    }

    private static X509Certificate2 PublicOnly(X509Certificate2 certificate)
    {
#if NET10_0_OR_GREATER
        return X509CertificateLoader.LoadCertificate(certificate.RawData);
#else
        return new X509Certificate2(certificate.RawData);
#endif
    }

    private static X509Certificate2 CreateMlDsaCertificate()
    {
#if NET10_0_OR_GREATER
        using (MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65))
        {
            return new CertificateRequest("CN=Local ML-DSA sample", key).CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        }
#else
        string directory = Environment.GetEnvironmentVariable("KEYSIGNING_FIXTURES");
        if (string.IsNullOrEmpty(directory))
        { throw new InvalidOperationException("Run KeySigning.Probe and set KEYSIGNING_FIXTURES first."); }
        return new X509Certificate2(File.ReadAllBytes(Path.Combine(directory, "ML-DSA-65.cer.pfx")),
            string.Empty, X509KeyStorageFlags.EphemeralKeySet);
#endif
    }
}
