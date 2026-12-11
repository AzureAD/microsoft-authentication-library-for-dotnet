// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Formats.Asn1;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

#pragma warning disable SYSLIB5006, SYSLIB0057
internal static class InMemoryPackageProbe
{
    // No PFX, private key, assertion, or token is written to disk or sent over the network.
    internal static async Task<int> RunAsync(bool expectNativeMissing = false)
    {
        try
        {
            foreach (MLDsaAlgorithm algorithm in new[] { MLDsaAlgorithm.MLDsa44, MLDsaAlgorithm.MLDsa65, MLDsaAlgorithm.MLDsa87 })
            {
                CngKey provider = null;
#if NETFRAMEWORK
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
#else
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
#endif
                {
                    var parameters = new CngKeyCreationParameters
                    {
                        ExportPolicy = CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport
                    };
                    parameters.Parameters.Add(new CngProperty("ParameterSetName",
                        Encoding.Unicode.GetBytes(algorithm.Name.Substring("ML-DSA-".Length) + "\0"), CngPropertyOptions.None));
                    provider = CngKey.Create(new CngAlgorithm("ML-DSA"), "SymCrypt-Package-Test-" + Guid.NewGuid().ToString("N"), parameters);
                }
                using (provider)
                    try
                    {
#if NETFRAMEWORK
                        using (MLDsa key = new MLDsaCng(provider))
#else
                        using (MLDsa key = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? new MLDsaCng(provider) : MLDsa.GenerateKey(algorithm))
#endif
                        using (X509Certificate2 publicCertificate = CreatePublicCertificate(algorithm, key.ExportMLDsaPublicKey()))
                        using (X509Certificate2 certificate = publicCertificate.CopyWithPrivateKey(key))
                        using (var transport = new Capture(key))
                        using (var client = new HttpClient(transport))
                        {
                            transport.Client = client;
                            var app = ConfidentialClientApplicationBuilder.Create(Program.ClientId)
                                .WithAuthority(Program.Authority).WithInstanceDiscovery(false)
                                .WithHttpClientFactory(transport).WithCertificate(certificate).Build();
                            AuthenticationResult result = await app.AcquireTokenForClient(new[] { "https://graph.microsoft.com/.default" })
                                .ExecuteAsync().ConfigureAwait(false);
                            if (transport.Posts != 1 || string.IsNullOrEmpty(result.AccessToken))
                                throw new Exception("Normal token API did not use the captured transport.");
                            using (var unsupported = new UnsupportedSigningKey(key))
                            {
                                PackageSignerInjection.Install(app, unsupported);
#if NET462
                            try { await app.AcquireTokenForClient(new[] { "https://graph.microsoft.com/.default" }).WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false); }
                            catch (CryptographicException failure)
                            {
                                var aggregate = failure.InnerException as AggregateException;
                                if (aggregate?.InnerExceptions[1] is not NotSupportedException || unsupported.Exports != 0 || transport.Posts != 1) throw;
                                Console.WriteLine(algorithm.Name + ": normal-token-api=PASS; injected-token-rejection=PASS; exports=0; failure-posts=0");
                                continue;
                            }
                            throw new Exception("net462 fallback unexpectedly succeeded.");
#else
                                if (expectNativeMissing)
                                {
                                    try
                                    {
                                        await app.AcquireTokenForClient(new[] { "https://graph.microsoft.com/.default" })
                                            .WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
                                    }
                                    catch (CryptographicException failure)
                                    {
                                        var causes = failure.InnerException as AggregateException;
                                        if (causes?.InnerExceptions[1] is not MsalClientException missing ||
                                            missing.ErrorCode != "mldsa_symcrypt_asset_missing" || unsupported.Exports != 0 || transport.Posts != 1)
                                            throw;
                                        Console.WriteLine(algorithm.Name + ": native-token-api=PASS; excluded-native-fallback=EXPECTED_FAILURE; exports=0; failure-posts=0");
                                        continue;
                                    }
                                    throw new Exception("Excluded native assets unexpectedly allowed fallback.");
                                }
                                result = await app.AcquireTokenForClient(new[] { "https://graph.microsoft.com/.default" })
                                    .WithForceRefresh(true).ExecuteAsync().ConfigureAwait(false);
                                if (transport.Posts != 2 || unsupported.Exports != 1 || string.IsNullOrEmpty(result.AccessToken))
                                    throw new Exception("Forced same-key normal token API fallback failed.");
                                Console.WriteLine(algorithm.Name + ": normal-token-api=PASS; injected-token-api-fallback=PASS; natural-fallback=NOT_RUN; live-ESTS=NOT_RUN");
#endif
                            }
                        }
                    }
                    finally { provider?.Delete(); }
            }
            return 0;
        }
        catch (Exception failure)
        {
            Console.Error.WriteLine("FAIL type=" + failure.GetType().FullName + "; hresult=" + failure.HResult);
            Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(LiveValidation.SafeErrorChain(failure)));
            return 1;
        }
    }

    private static X509Certificate2 CreatePublicCertificate(MLDsaAlgorithm algorithm, byte[] publicKey)
    {
        using (RSA issuer = RSA.Create())
        {
            issuer.KeySize = 2048;
            var signatureAlgorithm = new AsnWriter(AsnEncodingRules.DER);
            using (signatureAlgorithm.PushSequence())
            { signatureAlgorithm.WriteObjectIdentifier("1.2.840.113549.1.1.11"); signatureAlgorithm.WriteNull(); }
            var tbs = new AsnWriter(AsnEncodingRules.DER);
            using (tbs.PushSequence())
            {
                using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                { tbs.WriteInteger(2); }
                tbs.WriteInteger(1);
                tbs.WriteEncodedValue(signatureAlgorithm.Encode());
                tbs.WriteEncodedValue(new X500DistinguishedName("CN=Memory-only test").RawData);
                using (tbs.PushSequence())
                { tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(-1)); tbs.WriteUtcTime(DateTimeOffset.UtcNow.AddDays(1)); }
                tbs.WriteEncodedValue(new X500DistinguishedName("CN=Memory-only test").RawData);
                using (tbs.PushSequence())
                {
                    using (tbs.PushSequence())
                        tbs.WriteObjectIdentifier(algorithm.Name == "ML-DSA-44" ? "2.16.840.1.101.3.4.3.17" :
                            algorithm.Name == "ML-DSA-65" ? "2.16.840.1.101.3.4.3.18" : "2.16.840.1.101.3.4.3.19");
                    tbs.WriteBitString(publicKey);
                }
            }
            byte[] encoded = tbs.Encode();
            var certificate = new AsnWriter(AsnEncodingRules.DER);
            using (certificate.PushSequence())
            {
                certificate.WriteEncodedValue(encoded);
                certificate.WriteEncodedValue(signatureAlgorithm.Encode());
                certificate.WriteBitString(issuer.SignData(encoded, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
            return new X509Certificate2(certificate.Encode());
        }
    }

    private sealed class Capture : HttpMessageHandler, IMsalHttpClientFactory
    {
        private readonly MLDsa _key;
        internal int Posts;
        internal HttpClient Client;
        internal Capture(MLDsa key) { _key = key; }
        public HttpClient GetHttpClient() => Client;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                throw new Exception("Unexpected network request.");
            string body = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            string assertion = null;
            foreach (string field in body.Split('&'))
                if (field.StartsWith("client_assertion=", StringComparison.Ordinal))
                    assertion = Uri.UnescapeDataString(field.Substring("client_assertion=".Length));
            string[] parts = assertion.Split('.');
            string encoded = parts[2].Replace('-', '+').Replace('_', '/');
            byte[] signature = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
            if (!_key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature))
                throw new Exception("Captured token assertion failed verification.");
            Posts++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"synthetic-test-result\",\"token_type\":\"Bearer\",\"expires_in\":3600}")
            };
        }
    }

    private sealed class UnsupportedSigningKey : MLDsa
    {
        private readonly MLDsa _key;
        internal int Exports;
        internal UnsupportedSigningKey(MLDsa key) : base(key.Algorithm) { _key = key; }
        protected override void SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination) => throw new PlatformNotSupportedException();
        protected override void ExportMLDsaPrivateKeyCore(Span<byte> destination) { Exports++; _key.ExportMLDsaPrivateKey(destination); }
        protected override void ExportMLDsaPublicKeyCore(Span<byte> destination) => _key.ExportMLDsaPublicKey(destination);
        protected override void ExportMLDsaPrivateSeedCore(Span<byte> destination) => throw new NotSupportedException();
        protected override bool TryExportPkcs8PrivateKeyCore(Span<byte> destination, out int bytesWritten) => throw new NotSupportedException();
        protected override bool VerifyDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
        protected override void SignPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string oid, Span<byte> destination) => throw new NotSupportedException();
        protected override bool VerifyPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string oid, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
        protected override void SignMuCore(ReadOnlySpan<byte> mu, Span<byte> destination) => throw new NotSupportedException();
        protected override bool VerifyMuCore(ReadOnlySpan<byte> mu, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
    }
}
