// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#pragma warning disable SYSLIB5006 // Feasibility tooling deliberately exercises the experimental ML-DSA API.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

internal static class Program
{
    private static void Main(string[] args)
    {
        string directory = args[0];
        Directory.CreateDirectory(directory);
        Console.WriteLine("OS: " + Environment.OSVersion);
        Console.WriteLine("Runtime: " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        Console.WriteLine("Architecture: " + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        Console.WriteLine("MLDsa.IsSupported: " + MLDsa.IsSupported);
        foreach (MLDsaAlgorithm algorithm in new[] { MLDsaAlgorithm.MLDsa44, MLDsaAlgorithm.MLDsa65, MLDsaAlgorithm.MLDsa87 })
        {
            using (MLDsa key = MLDsa.GenerateKey(algorithm))
            {
                byte[] data = Encoding.ASCII.GetBytes("MSAL KeySigning feasibility; not a token");
                byte[] signature = key.SignData(data, Array.Empty<byte>());
                if (!key.VerifyData(data, signature, Array.Empty<byte>()))
                {
                    throw new CryptographicException("Raw ML-DSA verification failed.");
                }

                string path = Path.Combine(directory, algorithm.Name + ".cer");
#if NET10_0_OR_GREATER
                var request = new CertificateRequest("CN=Local KeySigning feasibility only", key);
                using (X509Certificate2 issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)))
                {
                    File.WriteAllBytes(path, issued.RawData);
                    File.WriteAllBytes(path + ".signature", signature);
                    // Ephemeral local test provisioning only; the signing adapters never export private keys.
                    File.WriteAllBytes(path + ".pfx", issued.Export(X509ContentType.Pfx));
                }
                using (X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(path)))
#else
                using (var certificate = new X509Certificate2(File.ReadAllBytes(path)))
#endif
                using (MLDsa publicKey = certificate.GetMLDsaPublicKey())
                {
                    if (publicKey is null || !publicKey.VerifyData(data, File.ReadAllBytes(path + ".signature"), Array.Empty<byte>()))
                    {
                        throw new CryptographicException("Certificate public-key verification failed.");
                    }
                    Console.WriteLine(algorithm.Name + ": raw signing PASS; DER loading PASS; certificate public key PASS; signature bytes=" + signature.Length + "; key type=" + key.GetType().FullName);
                }
            }
        }
    }
}
