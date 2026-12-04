// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#pragma warning disable SYSLIB5006 // Test provisioning and verification only.
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.KeySigning
{
    internal static class TestCredentials
    {
        internal static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> TrackedRsaProvider(
            X509Certificate2 certificate, RSA key, string version, Action release)
        {
            byte[] der = certificate.RawData;
            return _ => Task.FromResult(new ClientAssertionSigningCredential("PS256", der, version, (input, token) =>
            {
                token.ThrowIfCancellationRequested();
                lock (key)
                {
                    return Task.FromResult(key.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                }
            }, release));
        }

        internal static RSA CreateRsa(int bits = 2048)
        {
#if NETFRAMEWORK
            return new RSACng(bits);
#else
            return RSA.Create(bits);
#endif
        }

        internal static X509Certificate2 CreateCertificate(RSA key)
        {
            return new CertificateRequest("CN=Local KeySigning test only", key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        internal static X509Certificate2 CreateCertificate(ECDsa key)
        {
            return new CertificateRequest("CN=Local KeySigning test only", key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        internal static X509Certificate2 PublicOnly(X509Certificate2 certificate)
        {
#if NET10_0_OR_GREATER
            return X509CertificateLoader.LoadCertificate(certificate.RawData);
#else
            return new X509Certificate2(certificate.RawData);
#endif
        }

        internal static X509Certificate2 CreateMlDsaCertificate(string algorithm)
        {
            if (!MLDsa.IsSupported)
            {
                Assert.Inconclusive("The configured OS crypto backend does not support ML-DSA. This is not a pass.");
            }
#if NET10_0_OR_GREATER
            MLDsaAlgorithm selected = algorithm == "ML-DSA-44" ? MLDsaAlgorithm.MLDsa44 :
                algorithm == "ML-DSA-65" ? MLDsaAlgorithm.MLDsa65 : MLDsaAlgorithm.MLDsa87;
            using (MLDsa key = MLDsa.GenerateKey(selected))
            {
                return new CertificateRequest("CN=Local KeySigning test only", key)
                    .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            }
#else
            string directory = Environment.GetEnvironmentVariable("KEYSIGNING_FIXTURES");
            if (string.IsNullOrEmpty(directory))
            {
                Assert.Inconclusive("Provision ephemeral fixtures with KeySigning.Probe and set KEYSIGNING_FIXTURES.");
            }
            return new X509Certificate2(File.ReadAllBytes(Path.Combine(directory, algorithm + ".cer.pfx")),
                string.Empty, X509KeyStorageFlags.EphemeralKeySet);
#endif
        }

        internal static bool VerifyMlDsa(X509Certificate2 certificate, byte[] input, byte[] signature)
        {
            using (MLDsa publicKey = certificate.GetMLDsaPublicKey())
            {
                return publicKey.VerifyData(input, signature, Array.Empty<byte>());
            }
        }

        internal static byte[] Decode(string value)
        {
            string base64 = value.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        }

        internal static byte[] Input(string assertion)
        {
            string[] parts = assertion.Split('.');
            Assert.HasCount(3, parts);
            return Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        }

        internal static byte[] Signature(string assertion) => Decode(assertion.Split('.')[2]);

        internal static void VerifyHeader(string assertion, X509Certificate2 certificate, string algorithm, bool sendX5C)
        {
            using (JsonDocument header = JsonDocument.Parse(Decode(assertion.Split('.')[0])))
            {
                Assert.AreEqual(algorithm, header.RootElement.GetProperty("alg").GetString());
                Assert.AreEqual("JWT", header.RootElement.GetProperty("typ").GetString());
                Assert.IsFalse(header.RootElement.TryGetProperty("x5t", out _));
                using (SHA256 hash = SHA256.Create())
                {
                    CollectionAssert.AreEqual(hash.ComputeHash(certificate.RawData), Decode(header.RootElement.GetProperty("x5t#S256").GetString()));
                }
                Assert.AreEqual(sendX5C, header.RootElement.TryGetProperty("x5c", out JsonElement x5c));
                if (sendX5C)
                {
                    Assert.AreEqual(JsonValueKind.Array, x5c.ValueKind);
                    Assert.AreEqual(1, x5c.GetArrayLength());
                    Assert.AreEqual(Convert.ToBase64String(certificate.RawData), x5c[0].GetString());
                }
            }
            using (JsonDocument payload = JsonDocument.Parse(Decode(assertion.Split('.')[1])))
            {
                Assert.AreEqual(ControlledTransport.Endpoint, payload.RootElement.GetProperty("aud").GetString());
                Assert.AreEqual(ControlledTransport.ClientId, payload.RootElement.GetProperty("iss").GetString());
                Assert.AreEqual(ControlledTransport.ClientId, payload.RootElement.GetProperty("sub").GetString());
                Assert.AreEqual(600L, payload.RootElement.GetProperty("exp").GetInt64() - payload.RootElement.GetProperty("nbf").GetInt64());
            }
        }

        internal static void VerifyWithOpenSsl(X509Certificate2 certificate, string assertion)
        {
            string executable = Environment.GetEnvironmentVariable("KEYSIGNING_OPENSSL");
            if (string.IsNullOrWhiteSpace(executable))
            {
                Assert.Inconclusive("Set KEYSIGNING_OPENSSL to an OpenSSL 3.5+ executable for independent verification.");
            }
            string directory = Path.Combine(Path.GetTempPath(), "msal-keysigning-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string cert = Path.Combine(directory, "certificate.der");
                string key = Path.Combine(directory, "public.pem");
                string input = Path.Combine(directory, "input.bin");
                string signature = Path.Combine(directory, "signature.bin");
                File.WriteAllBytes(cert, certificate.RawData);
                File.WriteAllBytes(input, Input(assertion));
                File.WriteAllBytes(signature, Signature(assertion));
                Run(executable, "x509 -inform DER -in \"" + cert + "\" -pubkey -noout -out \"" + key + "\"");
                Run(executable, "pkeyutl -verify -pubin -inkey \"" + key + "\" -rawin -in \"" + input + "\" -sigfile \"" + signature + "\"");
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static void Run(string executable, string arguments)
        {
            using (Process process = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }))
            {
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                Assert.IsTrue(process.WaitForExit(30000), "The independent verifier timed out.");
                Assert.AreEqual(0, process.ExitCode, "OpenSSL verification failed: " + output + error);
            }
        }
    }
}
