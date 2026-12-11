// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

// This executable deliberately exercises existing application certificate loading.
#pragma warning disable SYSLIB0057, SYSLIB5006
internal static class Program
{
    internal const string ClientId = "11111111-2222-3333-4444-555555555555";
    internal const string Authority = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111";

    private static Task<int> Main(string[] args)
    {
        if (args.Length == 1 && (args[0] == "memory-only-package" || args[0] == "memory-only-package-excluded"))
        {
            return InMemoryPackageProbe.RunAsync(args[0] == "memory-only-package-excluded");
        }
        if (args.Length == 2 && args[0] == "deployment")
        {
            return Task.FromResult(DeploymentProbe.Run(args[1]));
        }
        if (args.Length >= 4 && args[0] == "binding-regression")
        {
            return BindingRegressionProbe.RunAsync(args);
        }
        if (args.Length == 3 && args[0] == "live")
        {
            return LiveValidation.RunAsync(args[1], args[2]);
        }
#if NETFRAMEWORK
        if (args.Length > 0 && args[0] == "framework-host")
        {
            return Task.FromResult(FrameworkHostProbe.RunHosted(args));
        }
#endif
        return RunCertificateAsync(args);
    }

    internal static async Task<int> RunCertificateAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: MlDsaValidation <pfx> <output-prefix> [flags=36] [constructor|loader] [symcrypt]");
            return 2;
        }

        string prefix = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(prefix));
        var flags = (X509KeyStorageFlags)(args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 36);
        string loader = args.Length > 3 ? args[3] : "constructor";
        string api = loader == "loader" ? "X509CertificateLoader.LoadPkcs12" : "X509Certificate2..ctor(PFX)";
        var report = new Dictionary<string, object>
        {
            ["os"] = Environment.OSVersion.VersionString,
            ["runtime"] = Environment.Version.ToString(),
            ["processBits"] = IntPtr.Size * 8,
            ["consumerTarget"] = typeof(Program).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName,
            ["msalTarget"] = typeof(ConfidentialClientApplicationBuilder).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName,
            ["msalVersion"] = typeof(ConfidentialClientApplicationBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion,
            ["keySource"] = Path.GetFileName(args[0]),
            ["loadingFlags"] = flags.ToString(),
            ["loadingApi"] = api,
            ["certificateLoad"] = "NOT RUN",
            ["privateKeyAccess"] = "NOT RUN",
            ["withCertificate"] = "NOT RUN",
            ["independentVerification"] = "NOT RUN",
            ["symCryptBinding"] = "NOT RUN",
            ["liveTokenAcquisition"] = "NOT RUN"
        };

        try
        {
            string password = Environment.GetEnvironmentVariable("MSAL_MLDSA_TEST_PASSWORD")
                ?? throw new InvalidOperationException("Set MSAL_MLDSA_TEST_PASSWORD for the test PFX.");
            byte[] pfx = File.ReadAllBytes(args[0]);
            using (X509Certificate2 certificate = loader == "loader"
                ? X509CertificateLoader.LoadPkcs12(pfx, password, flags)
                : new X509Certificate2(pfx, password, flags))
            {
                report["certificateLoad"] = "PASS";
                report["hasPrivateKey"] = certificate.HasPrivateKey;
                report["subjectKeyOid"] = certificate.GetKeyAlgorithm();
                report["issuerSignatureOid"] = certificate.SignatureAlgorithm.Value;
                File.WriteAllBytes(prefix + ".cer", certificate.RawData);

                api = "X509Certificate2.GetMLDsaPrivateKey";
                try
                {
                    using (MLDsa key = certificate.GetMLDsaPrivateKey())
                    {
                        if (key is null || !key.ExportMLDsaPublicKey().SequenceEqual(certificate.GetPublicKey()))
                        {
                            throw new CryptographicException("The associated private key is missing or does not match the certificate.");
                        }
                        report["privateKeyAccess"] = "PASS";
                        report["keyImplementation"] = key.GetType().FullName;
                        if (key is MLDsaCng cng)
                        {
                            using (CngKey providerKey = cng.GetKey())
                            {
                                report["provider"] = providerKey.Provider.Provider;
                                report["exportPolicy"] = providerKey.ExportPolicy.ToString();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    report["privateKeyAccess"] = "FAIL";
                    report["accessError"] = Describe(api, ex);
                }

                api = "WithCertificate(certificate).AcquireTokenForClient(...).ExecuteAsync";
                foreach (bool sendX5C in new[] { false, true })
                {
                    using (var transport = new CapturedTransport())
                    using (var http = new HttpClient(transport))
                    {
                        transport.Client = http;
                        var app = ConfidentialClientApplicationBuilder.Create(ClientId)
                            .WithAuthority(Authority)
                            .WithInstanceDiscovery(false)
                            .WithCertificate(certificate)
                            .WithHttpClientFactory(transport)
                            .Build();
                        await app.AcquireTokenForClient(new[] { "https://resource.invalid/.default" })
                            .WithSendX5C(sendX5C).ExecuteAsync().ConfigureAwait(false);
                        string[] parts = transport.Assertion.Split('.');
                        using (JsonDocument header = JsonDocument.Parse(Decode(parts[0])))
                        using (JsonDocument payload = JsonDocument.Parse(Decode(parts[1])))
                        using (SHA256 sha = SHA256.Create())
                        {
                            string expected = certificate.GetKeyAlgorithm() switch
                            {
                                "2.16.840.1.101.3.4.3.17" => "ML-DSA-44",
                                "2.16.840.1.101.3.4.3.18" => "ML-DSA-65",
                                "2.16.840.1.101.3.4.3.19" => "ML-DSA-87",
                                _ => throw new InvalidOperationException("Expected an ML-DSA certificate.")
                            };
                            JsonElement h = header.RootElement;
                            JsonElement p = payload.RootElement;
                            if (h.GetProperty("alg").GetString() != expected ||
                                h.GetProperty("typ").GetString() != "JWT" ||
                                h.GetProperty("x5t#S256").GetString() != Encode(sha.ComputeHash(certificate.RawData)) ||
                                h.TryGetProperty("x5t", out _) ||
                                h.TryGetProperty("x5c", out JsonElement x5c) != sendX5C ||
                                (sendX5C && x5c.GetString() != Convert.ToBase64String(certificate.RawData)) ||
                                p.GetProperty("iss").GetString() != ClientId ||
                                p.GetProperty("sub").GetString() != ClientId ||
                                p.GetProperty("aud").GetString() != Authority + "/oauth2/v2.0/token" ||
                                string.IsNullOrEmpty(p.GetProperty("jti").GetString()) ||
                                p.GetProperty("exp").GetInt64() <= p.GetProperty("nbf").GetInt64())
                            {
                                throw new InvalidOperationException("Assertion headers or claims are incorrect.");
                            }
                            report["algorithm"] = expected;
                        }
                        string casePrefix = prefix + (sendX5C ? "-x5c" : "-thumbprint");
                        File.WriteAllBytes(casePrefix + ".input", Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
                        File.WriteAllBytes(casePrefix + ".signature", Decode(parts[2]));
                        if (args.Length > 4 && args[4] == "symcrypt")
                        {
                            // Test-only inspection of MSAL's own binding, not runtime-private reflection or an application API.
                            // This is deliberately reported separately from automatic WithCertificate backend selection.
                            api = "Packaged internal SymCrypt binding (explicit validation invocation)";
                            try
                            {
                                using (MLDsa key = certificate.GetMLDsaPrivateKey())
                                {
                                    Type signer = typeof(ConfidentialClientApplicationBuilder).Assembly.GetType(
                                        "Microsoft.Identity.Client.PlatformsCommon.Shared.SymCryptMlDsa", throwOnError: true);
                                    MethodInfo sign = signer.GetMethod("Sign", BindingFlags.Static | BindingFlags.NonPublic);
                                    byte[] input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
                                    byte[] signature = (byte[])sign.Invoke(null, new object[] { key, certificate.GetPublicKey(), input });
                                    File.WriteAllBytes(casePrefix + "-symcrypt.input", input);
                                    File.WriteAllBytes(casePrefix + "-symcrypt.signature", signature);
                                    if (!Equals(report["symCryptBinding"], "FAIL"))
                                    {
                                        report["symCryptBinding"] = "PASS";
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                report["symCryptBinding"] = "FAIL";
                                report["bindingError"] = Describe(api, ex);
                            }
                            api = "WithCertificate(certificate).AcquireTokenForClient(...).ExecuteAsync";
                        }
                    }
                }
                report["withCertificate"] = "PASS";
            }
        }
        catch (Exception ex)
        {
            string failedStage = api.StartsWith("X509", StringComparison.Ordinal) ? "certificateLoad" :
                api.StartsWith("Packaged", StringComparison.Ordinal) ? "symCryptBinding" : "withCertificate";
            report[failedStage] = "FAIL";
            report["error"] = Describe(api, ex);
            return 1;
        }
        finally
        {
            File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(report));
        }
        return Equals(report["symCryptBinding"], "FAIL") ? 1 : 0;
    }

    private static object Describe(string api, Exception exception) => new
    {
        api,
        type = exception.GetType().FullName,
        hresult = "0x" + exception.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
        errorCode = (exception as MsalException)?.ErrorCode,
        message = exception.Message,
        inner = exception.InnerException is null ? null : Describe(api, exception.InnerException)
    };

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Decode(string text)
    {
        string padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight((padded.Length + 3) / 4 * 4, '='));
    }

    internal sealed class CapturedTransport : HttpMessageHandler, IMsalHttpClientFactory
    {
        public HttpClient Client { get; set; }
        public string Assertion { get; private set; }
        public int TokenExchanges { get; private set; }
        public HttpClient GetHttpClient() => Client;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsoluteUri == Authority + "/oauth2/v2.0/token")
            {
                TokenExchanges++;
                string body = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                var form = body.Split('&').Select(p => p.Split(new[] { '=' }, 2))
                    .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace("+", " ")));
                if (form["client_assertion_type"] != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer")
                {
                    throw new InvalidOperationException("Unexpected assertion type.");
                }
                Assertion = form["client_assertion"];
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"captured-transport-only\",\"token_type\":\"Bearer\",\"expires_in\":3600}")
                };
            }
            throw new InvalidOperationException("Unexpected HTTP request. This validation never connects to an identity service.");
        }
    }
}
#pragma warning restore SYSLIB0057, SYSLIB5006
