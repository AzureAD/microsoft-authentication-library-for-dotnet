// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Formats.Asn1;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

#pragma warning disable SYSLIB5006, SYSLIB0057
internal static class CompositeValidation
{
    internal static async Task<int> RunAsync(string algorithm, string prefix)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(prefix)));
        var parameterSet = algorithm switch
        {
            "ML-DSA-44-ES256" => CompositeMLDsaAlgorithm.MLDsa44WithECDsaP256,
            "ML-DSA-65-ES256" => CompositeMLDsaAlgorithm.MLDsa65WithECDsaP256,
            "ML-DSA-65-ES384" => CompositeMLDsaAlgorithm.MLDsa65WithECDsaP384,
            "ML-DSA-87-ES384" => CompositeMLDsaAlgorithm.MLDsa87WithECDsaP384,
            _ => throw new ArgumentException("Unsupported composite validation algorithm.", nameof(algorithm))
        };
        try
        {
            using (CompositeMLDsa generated = CompositeMLDsa.GenerateKey(parameterSet))
            using (X509Certificate2 certificate = CreateCertificate(generated))
            {
                // Demonstrate a supported import path; never persist or log the private encoding.
                byte[] privateKey = generated.ExportPkcs8PrivateKey();
                CompositeMLDsa imported;
                try
                {
                    imported = CompositeMLDsa.ImportPkcs8PrivateKey(privateKey);
                }
                finally
                {
                    Array.Clear(privateKey, 0, privateKey.Length);
                }
                using (imported)
                {
                    File.WriteAllBytes(prefix + ".cer", certificate.RawData);
                    foreach (bool useImport in new[] { false, true })
                        foreach (bool sendX5C in new[] { false, true })
                        {
                            CompositeMLDsa key = useImport ? imported : generated;
                            using (var transport = new Program.CapturedTransport { RetryFirstPost = true })
                            using (var http = new HttpClient(transport))
                            {
                                transport.Client = http;
                                var app = ConfidentialClientApplicationBuilder.Create(Program.ClientId)
                                    .WithAuthority(Program.Authority)
                                    .WithInstanceDiscovery(false)
                                    .WithExperimentalFeatures()
                                    .WithCertificate(certificate, key, sendX5C)
                                    .WithHttpClientFactory(transport)
                                    .Build();
                                var scopes = new[] { "https://resource.invalid/.default" };
                                AuthenticationResult acquired = await app.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);
                                string[] parts = transport.Assertion.Split('.');
                                using (JsonDocument header = JsonDocument.Parse(Program.Decode(parts[0])))
                                using (JsonDocument payload = JsonDocument.Parse(Program.Decode(parts[1])))
                                using (SHA256 sha = SHA256.Create())
                                {
                                    JsonElement h = header.RootElement;
                                    JsonElement p = payload.RootElement;
                                    byte[] certificateHash = sha.ComputeHash(certificate.RawData);
                                    string thumbprint = Convert.ToBase64String(certificateHash)
                                        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                                    if (h.GetProperty("alg").GetString() != algorithm ||
                                        h.GetProperty("x5t#S256").GetString() != thumbprint ||
                                        acquired.CertificateThumbprint256 != BitConverter.ToString(certificateHash).Replace("-", string.Empty) ||
                                        acquired.BindingCertificate is not null ||
                                        h.TryGetProperty("x5c", out JsonElement chain) != sendX5C ||
                                        sendX5C && chain.GetString() != Convert.ToBase64String(certificate.RawData) ||
                                        p.GetProperty("aud").GetString() != Program.Authority + "/oauth2/v2.0/token" ||
                                        p.GetProperty("iss").GetString() != Program.ClientId ||
                                        p.GetProperty("sub").GetString() != Program.ClientId)
                                    {
                                        throw new InvalidOperationException("Incorrect composite assertion header or payload.");
                                    }
                                }
                                byte[] input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
                                byte[] signature = Program.Decode(parts[2]);
                                if (!key.VerifyData(input, signature) || transport.TokenExchanges != 2)
                                {
                                    throw new InvalidOperationException("Composite assertion or supported STS retry failed.");
                                }
                                AuthenticationResult cached = await app.AcquireTokenForClient(scopes).ExecuteAsync().ConfigureAwait(false);
                                if (transport.TokenExchanges != 2 || certificate.HasPrivateKey ||
                                    cached.CertificateThumbprint256 is not null)
                                {
                                    throw new InvalidOperationException("Cache hit performed an exchange or mutated certificate ownership.");
                                }
                                string name = prefix + (useImport ? "-import" : "-generated") + (sendX5C ? "-x5c" : "-thumbprint");
                                File.WriteAllBytes(name + ".input", input);
                                File.WriteAllBytes(name + ".signature", signature);
                            }
                        }
                }
            }
            File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(new
            {
                status = "PASS",
                algorithm,
                generation = true,
                import = true,
                cache = true,
                retry = true,
                msalTarget = typeof(ConfidentialClientApplicationBuilder).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName
            }));
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(new { status = "FAIL", algorithm, error = ex.GetType().FullName, inner = ex.InnerException?.GetType().FullName }));
            return 1;
        }
    }

    private static X509Certificate2 CreateCertificate(CompositeMLDsa key)
    {
        // CertificateRequest cannot represent this subject key on all validation TFMs.
        // The RSA issuer is only a local fixture issuer, not a composite CA interoperability claim.
        using (RSA issuer = RSA.Create())
        {
            issuer.KeySize = 2048;
            var algorithm = new AsnWriter(AsnEncodingRules.DER);
            using (algorithm.PushSequence())
            {
                algorithm.WriteObjectIdentifier("1.2.840.113549.1.1.11");
                algorithm.WriteNull();
            }
            var tbs = new AsnWriter(AsnEncodingRules.DER);
            using (tbs.PushSequence())
            {
                tbs.WriteInteger(1);
                tbs.WriteEncodedValue(algorithm.Encode());
                tbs.WriteEncodedValue(new X500DistinguishedName("CN=Local composite fixture issuer").RawData);
                using (tbs.PushSequence())
                {
                    tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddMinutes(-1));
                    tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddHours(1));
                }
                tbs.WriteEncodedValue(new X500DistinguishedName("CN=Local composite assertion fixture").RawData);
                tbs.WriteEncodedValue(key.ExportSubjectPublicKeyInfo());
            }
            byte[] data = tbs.Encode();
            var certificate = new AsnWriter(AsnEncodingRules.DER);
            using (certificate.PushSequence())
            {
                certificate.WriteEncodedValue(data);
                certificate.WriteEncodedValue(algorithm.Encode());
                certificate.WriteBitString(issuer.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
            return new X509Certificate2(certificate.Encode());
        }
    }
}
#pragma warning restore SYSLIB5006, SYSLIB0057
