// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

#pragma warning disable SYSLIB5006
internal static class BindingRegressionProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        bool nativeOnly = args[1] == "native-rejected-token";
        var report = new Dictionary<string, object>
        {
            ["status"] = "FAIL", ["verifiedFallback"] = "NOT RUN",
            ["naturalFallback"] = "NOT RUN", ["liveEsts"] = "NOT RUN", ["cache"] = "NOT RUN",
            ["injectedCapabilityFailure"] = !nativeOnly
        };
        try
        {
            using (X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(args[2],
                Environment.GetEnvironmentVariable("MSAL_MLDSA_TEST_PASSWORD"),
                (X509KeyStorageFlags)36)) // Exportable + EphemeralKeySet; the latter is absent from net462 reference assemblies.
            using (MLDsa native = certificate.GetMLDsaPrivateKey())
            using (var key = new CapabilityFailureKey(native))
            {
                MethodInfo sign = typeof(ConfidentialClientApplicationBuilder).Assembly.GetType(
                    "Microsoft.Identity.Client.PlatformsCommon.Shared.MlDsaCertificateSigner", true)
                    .GetMethod("Sign", BindingFlags.Static | BindingFlags.NonPublic, null,
                        new[] { typeof(MLDsa), typeof(byte[]), typeof(byte[]) }, null);
                const string client = "11111111-2222-3333-4444-555555555555";
                const string authority = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111";
                const string endpoint = authority + "/oauth2/v2.0/token";
                string header;
                using (SHA256 sha = SHA256.Create())
                {
                    header = Encode(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                    {
                        ["alg"] = native.Algorithm.Name, ["typ"] = "JWT",
                        ["x5t#S256"] = Encode(sha.ComputeHash(certificate.RawData))
                    }));
                }
                string payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    iss = client, sub = client, aud = endpoint, jti = Guid.NewGuid().ToString(),
                    nbf = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
                }));
                byte[] input = Encoding.ASCII.GetBytes(header + "." + payload);
                byte[] signature;
                try
                {
                    signature = (byte[])sign.Invoke(null, new object[] { nativeOnly ? native : key, certificate.GetPublicKey(), input });
                }
                catch (TargetInvocationException invocation) when (args[1] != "rejected-token" && !nativeOnly)
                {
                    var aggregate = invocation.InnerException?.InnerException as AggregateException;
                    if (aggregate is null || aggregate.InnerExceptions.Count != 2 ||
                        aggregate.InnerExceptions[0] != key.Failure)
                    { throw new InvalidOperationException("Both signing causes must remain available."); }
                    Exception fallback = aggregate.InnerExceptions[1];
                    if (fallback is not PlatformNotSupportedException)
                    { throw new InvalidOperationException("Unexpected fallback failure."); }
                    if (args[1] == "missing")
                    {
                        if (fallback.InnerException is not null) { throw new InvalidOperationException("Unexpected missing-asset cause."); }
                    }
                    else
                    {
                        if (fallback.InnerException is not Win32Exception win32 || win32.NativeErrorCode != 193)
                        { throw new InvalidOperationException("The bad-image Win32 error was lost."); }
                        report["win32Error"] = win32.NativeErrorCode;
                    }
                    report["nativeCause"] = aggregate.InnerExceptions[0].GetType().FullName;
                    report["fallbackCause"] = fallback.GetType().FullName;
                    report["status"] = "PASS";
                    return 0;
                }
                if (args[1] != "rejected-token" && !nativeOnly) { throw new InvalidOperationException("The invalid asset unexpectedly loaded."); }
                report["backend"] = nativeOnly ? "Native" : "SymCrypt";
                if (!nativeOnly) { report["nativeCapabilityError"] = "0x" + key.Failure.HResult.ToString("X8"); }
                if (nativeOnly)
                {
                    byte[] tampered = (byte[])signature.Clone();
                    tampered[0] ^= 1;
                    if (SymCryptSignatureVerifier.Verify(certificate, input, tampered))
                    { throw new CryptographicException("Independent verification accepted a tampered signature."); }
                    report["tamperRejection"] = "PASS";
                }
                var configuration = new LiveValidation.Configuration
                {
                    Algorithm = native.Algorithm.Name, Authority = authority, ClientId = client, SendX5C = false
                };
                using (var transport = new LiveValidation.VerifiedTransport(configuration, certificate, report,
                    (stage, api) => { }, new RejectedTokenTransport(report)))
                using (var http = new HttpClient(transport))
                using (var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    ["client_assertion"] = header + "." + payload + "." + Encode(signature)
                }))
                using (HttpResponseMessage response = await http.PostAsync(endpoint, content).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.Unauthorized ||
                        !Equals(report["verifiedFallback"], nativeOnly ? "NOT RUN" : "PASS") ||
                        !Equals(report["naturalFallback"], "NOT RUN"))
                    { throw new InvalidOperationException("Fallback, injection and service acceptance were conflated."); }
                    report["liveEsts"] = "FAIL";
                    report["status"] = "PASS";
                }
            }
            return 0;
        }
        catch (Exception exception)
        {
            report["errorType"] = exception.GetType().FullName;
            report["hresult"] = "0x" + exception.HResult.ToString("X8");
            return 1;
        }
        finally
        {
            File.WriteAllText(args[3], JsonSerializer.Serialize(report));
        }
    }

    private sealed class RejectedTokenTransport : HttpMessageHandler
    {
        private readonly Dictionary<string, object> _report;
        internal RejectedTokenTransport(Dictionary<string, object> report) => _report = report;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Equals(_report["assertionVerification"], "PASS") ||
                (Equals(_report["backend"], "SymCrypt") && !Equals(_report["verifiedFallback"], "PASS")))
            { throw new InvalidOperationException("Verified fallback must be recorded before the token response."); }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }

    private sealed class CapabilityFailureKey : MLDsa
    {
        private readonly MLDsa _key;
        internal Exception Failure { get; } = new PlatformNotSupportedException("Injected native signing capability failure.");
        internal CapabilityFailureKey(MLDsa key) : base(key.Algorithm) => _key = key;
        protected override void SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination) => throw Failure;
        protected override void ExportMLDsaPublicKeyCore(Span<byte> destination) => _key.ExportMLDsaPublicKey(destination);
        protected override void ExportMLDsaPrivateKeyCore(Span<byte> destination) => _key.ExportMLDsaPrivateKey(destination);
        protected override void ExportMLDsaPrivateSeedCore(Span<byte> destination) => throw new NotSupportedException();
        protected override bool TryExportPkcs8PrivateKeyCore(Span<byte> destination, out int bytesWritten) => throw new NotSupportedException();
        protected override bool VerifyDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
        protected override void SignPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, Span<byte> destination) => throw new NotSupportedException();
        protected override bool VerifyPreHashCore(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> context, string hashAlgorithmOid, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
        protected override void SignMuCore(ReadOnlySpan<byte> externalMu, Span<byte> destination) => throw new NotSupportedException();
        protected override bool VerifyMuCore(ReadOnlySpan<byte> externalMu, ReadOnlySpan<byte> signature) => throw new NotSupportedException();
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
#pragma warning restore SYSLIB5006
