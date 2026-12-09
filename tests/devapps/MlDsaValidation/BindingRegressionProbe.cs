// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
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

#pragma warning disable SYSLIB5006
internal static class BindingRegressionProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        bool nativeOnly = args[1] == "native-rejected-token";
        bool exportDenied = args[1] == "export-denied" || args[1] == "injected-export-denied";
        var report = new Dictionary<string, object>
        {
            ["status"] = "FAIL", ["verifiedFallback"] = "NOT RUN",
            ["naturalFallback"] = "NOT RUN", ["liveEsts"] = "NOT RUN", ["cache"] = "NOT RUN",
            ["injectedCapabilityFailure"] = !nativeOnly,
            ["msalTarget"] = typeof(ConfidentialClientApplicationBuilder).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName
        };
        try
        {
            if (args[1] == "lazy-loading")
            {
                await VerifyLazyLoadingAsync(args, report).ConfigureAwait(false);
                report["status"] = "PASS";
                return 0;
            }
            if (args[1] == "error-report")
            {
                const string sensitive = "NEVER_REPORT_assertion_password_private_key";
                Assembly wilson = Assembly.Load("Microsoft.IdentityModel.SymCrypt");
                Type stage = wilson.GetType("Microsoft.IdentityModel.SymCrypt.SymCryptFailureStage", true);
                var typed = (Exception)Activator.CreateInstance(wilson.GetType("Microsoft.IdentityModel.SymCrypt.SymCryptException", true),
                    Enum.Parse(stage, "NativeLoad"), new Win32Exception(193, sensitive), null, 193);
                var fallback = new MsalClientException("mldsa_symcrypt_native_load", sensitive, typed);
                var failure = new CryptographicException(sensitive,
                    new AggregateException(sensitive, new PlatformNotSupportedException(sensitive), fallback));
                var errors = LiveValidation.SafeErrorChain(failure);
                string json = JsonSerializer.Serialize(errors);
                if (errors.Count != 6 || json.Contains(sensitive) || !json.Contains("PlatformNotSupportedException") ||
                    !json.Contains("mldsa_symcrypt_native_load") || !json.Contains("\"win32Error\":193"))
                { throw new InvalidOperationException("The bounded report lost a branch or exposed a message."); }
                Exception deep = failure;
                for (int i = 0; i < 20; i++) { deep = new Exception(sensitive, deep); }
                if (LiveValidation.SafeErrorChain(deep).Count != 6) { throw new InvalidOperationException("Report bound was exceeded."); }
                report["errorChain"] = errors;
                report["status"] = "PASS";
                return 0;
            }
            using (X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(args[2],
                Environment.GetEnvironmentVariable("MSAL_MLDSA_TEST_PASSWORD"),
                (X509KeyStorageFlags)(exportDenied ? 32 : 36))) // EphemeralKeySet, optionally Exportable.
            using (MLDsa native = certificate.GetMLDsaPrivateKey())
            using (var key = new CapabilityFailureKey(native))
            {
                MethodInfo sign = GetSigner();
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
                if (exportDenied)
                {
                    if (args[1] == "export-denied" && native is not MLDsaCng)
                    { throw new PlatformNotSupportedException("Real nonexportable-policy coverage requires Windows CNG."); }
                    key.DenyExport = args[1] == "injected-export-denied";
                    report["injectedExportDenial"] = key.DenyExport;
                    CngExportPolicies? policy = null;
                    if (native is MLDsaCng cng)
                    {
                        using (CngKey owner = cng.GetKey()) { policy = owner.ExportPolicy; }
                    }
                    byte[] nativeSignature = (byte[])sign.Invoke(null, new object[] { native, certificate.GetPublicKey(), input, null });
                    if (!native.VerifyData(input, nativeSignature)) { throw new CryptographicException("Native signing failed verification."); }
                    report["nativeSigning"] = "PASS";
                    try
                    {
                        sign.Invoke(null, new object[] { key, certificate.GetPublicKey(), input, null });
                        throw new InvalidOperationException("Provider export denial must remain a failure.");
                    }
                    catch (TargetInvocationException invocation)
                    {
                        var causes = invocation.InnerException?.InnerException as AggregateException;
                        if (causes?.InnerExceptions.Count != 2 || causes.InnerExceptions[0] != key.Failure ||
                            causes.InnerExceptions[1] is not MsalClientException exportFailure ||
                            exportFailure.ErrorCode != "mldsa_symcrypt_export" || key.PrivateExports != 1)
                        { throw new InvalidOperationException("The owning provider must enforce export denial."); }
                        report["errorChain"] = LiveValidation.SafeErrorChain(invocation.InnerException);
                    }
                    if (native is MLDsaCng afterCng)
                    {
                        using (CngKey owner = afterCng.GetKey())
                        {
                            if (owner.ExportPolicy != policy) { throw new InvalidOperationException("Provider export policy changed."); }
                            report["exportPolicy"] = owner.ExportPolicy.ToString();
                        }
                    }
                    report["providerExportAttempts"] = key.PrivateExports;
                    report["exportDenial"] = "PASS";
                    report["status"] = "PASS";
                    return 0;
                }
                byte[] signature;
                try
                {
                    signature = (byte[])sign.Invoke(null, new object[] { nativeOnly ? native : key, certificate.GetPublicKey(), input, null });
                }
                catch (TargetInvocationException invocation) when (args[1] != "rejected-token" && !nativeOnly)
                {
                    var aggregate = invocation.InnerException?.InnerException as AggregateException;
                    if (aggregate is null || aggregate.InnerExceptions.Count != 2 ||
                        aggregate.InnerExceptions[0] != key.Failure)
                    { throw new InvalidOperationException("Both signing causes must remain available."); }
                    Exception fallback = aggregate.InnerExceptions[1];
                    if (fallback is not MsalClientException fallbackError)
                    { throw new InvalidOperationException("Unexpected fallback failure."); }
                    string expectedCode = args[1] == "missing" ? "mldsa_symcrypt_asset_missing" :
                        args[1] == "missing-exports" ? "mldsa_symcrypt_abi" : "mldsa_symcrypt_native_load";
                    if (fallbackError.ErrorCode != expectedCode) { throw new InvalidOperationException("The failure stage was lost."); }
                    if (key.PrivateExports != 0) { throw new InvalidOperationException("Unavailable native code must not trigger private-key export."); }
                    report["providerExportAttempts"] = key.PrivateExports;
                    if (args[1] == "missing")
                    {
                        if (fallback.InnerException?.GetType().FullName != "Microsoft.IdentityModel.SymCrypt.SymCryptException" ||
                            fallback.InnerException.InnerException is not null)
                        { throw new InvalidOperationException("Unexpected missing-asset cause."); }
                    }
                    else if (args[1] != "missing-exports")
                    {
                        if (fallback.InnerException?.InnerException is not Win32Exception win32 || win32.NativeErrorCode != 193)
                        { throw new InvalidOperationException("The bad-image Win32 error was lost."); }
                        report["win32Error"] = win32.NativeErrorCode;
                    }
                    report["nativeCause"] = aggregate.InnerExceptions[0].GetType().FullName;
                    report["fallbackCause"] = fallback.GetType().FullName;
                    report["fallbackErrorCode"] = fallbackError.ErrorCode;
                    report["errorChain"] = LiveValidation.SafeErrorChain(invocation.InnerException);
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

    private static MethodInfo GetSigner() => typeof(ConfidentialClientApplicationBuilder).Assembly.GetType(
        "Microsoft.Identity.Client.PlatformsCommon.Shared.MlDsaCertificateSigner", true)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "Sign" && method.GetParameters().Length == 4 &&
            method.GetParameters()[0].ParameterType == typeof(MLDsa));

    private static string LoadedSymCrypt()
    {
        using (Process process = Process.GetCurrentProcess())
        {
            return process.Modules.Cast<ProcessModule>().SingleOrDefault(module =>
                string.Equals(Path.GetFileName(module.FileName), "symcrypt.dll", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(module.FileName) == "libsymcrypt.so")?.FileName;
        }
    }

    private static void AssertNotLoaded(object lazy)
    {
        if (LoadedSymCrypt() is not null ||
            (lazy is not null && (bool)lazy.GetType().GetProperty("IsValueCreated").GetValue(lazy)))
        { throw new InvalidOperationException("SymCrypt was initialized before an eligible fallback."); }
    }

    private static async Task VerifyLazyLoadingAsync(string[] args, Dictionary<string, object> report)
    {
#if NET462
        object lazy = null;
#else
        Type adapter = Assembly.Load("Microsoft.IdentityModel.SymCrypt").GetType(
            "Microsoft.IdentityModel.SymCrypt.SymCryptNativeModule", true);
        object lazy = adapter.GetField("s_module", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
#endif
        AssertNotLoaded(lazy);
        report["assemblyLoad"] = "PASS";
        ConfidentialClientApplicationBuilder.Create(Program.ClientId).Build();
        AssertNotLoaded(lazy);
        report["applicationConstruction"] = "PASS";

        foreach (string fixture in new[] { args[4], args[5], args[2] })
        {
            using (X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(fixture,
                Environment.GetEnvironmentVariable("MSAL_MLDSA_TEST_PASSWORD"), (X509KeyStorageFlags)36))
            using (var transport = new Program.CapturedTransport())
            using (var http = new HttpClient(transport))
            {
                transport.Client = http;
                var logs = new List<string>();
                var app = ConfidentialClientApplicationBuilder.Create(Program.ClientId)
                    .WithAuthority(Program.Authority).WithInstanceDiscovery(false).WithCertificate(certificate)
                    .WithHttpClientFactory(transport)
                    .WithLogging((level, message, pii) =>
                    {
                        if (!pii && message.Contains("ML-DSA signing backend=")) { logs.Add(message); }
                    }, LogLevel.Info, enablePiiLogging: false).Build();
                AssertNotLoaded(lazy);
                await app.AcquireTokenForClient(new[] { "https://resource.invalid/.default" }).ExecuteAsync().ConfigureAwait(false);
                string[] parts = transport.Assertion.Split('.');
                byte[] input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
                byte[] signature = Program.Decode(parts[2]);
                string algorithm;
                using (JsonDocument header = JsonDocument.Parse(Program.Decode(parts[0])))
                { algorithm = header.RootElement.GetProperty("alg").GetString(); }
                bool verified;
                if (algorithm == "PS256" || algorithm == "RS256")
                {
                    using (RSA key = certificate.GetRSAPublicKey())
                    { verified = key.VerifyData(input, signature, HashAlgorithmName.SHA256,
                        algorithm == "PS256" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1); }
                }
                else if (algorithm == "ES256")
                {
                    using (ECDsa key = certificate.GetECDsaPublicKey())
                    { verified = key.VerifyData(input, signature, HashAlgorithmName.SHA256); }
                }
                else
                {
                    using (MLDsa key = certificate.GetMLDsaPublicKey())
                    { verified = key.VerifyData(input, signature); }
                    if (logs.Count != 1 || !logs[0].Contains("backend=Native; outcome=success"))
                    { throw new InvalidOperationException("Public logging did not identify native signing."); }
                }
                if (!verified) { throw new CryptographicException("The assertion signature is invalid."); }
                AssertNotLoaded(lazy);
                report[algorithm] = "PASS";
            }
        }

        using (X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(args[2],
            Environment.GetEnvironmentVariable("MSAL_MLDSA_TEST_PASSWORD"), (X509KeyStorageFlags)36))
        using (MLDsa native = certificate.GetMLDsaPrivateKey())
        using (var key = new CapabilityFailureKey(native))
        using (var transport = new Program.CapturedTransport())
        using (var http = new HttpClient(transport))
        {
            transport.Client = http;
            MethodInfo sign = GetSigner();
            byte[] input = Encoding.ASCII.GetBytes("eyJhbGciOiJNTC1EU0EifQ.eyJ0ZXN0Ijp0cnVlfQ");
            if (Equals(report["msalTarget"], ".NETFramework,Version=v4.6.2"))
            {
                // Test-only capability injection at the shared signer, inside public token acquisition.
                var app = ConfidentialClientApplicationBuilder.Create(Program.ClientId)
                    .WithAuthority(Program.Authority).WithInstanceDiscovery(false).WithHttpClientFactory(transport)
                    .WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(Encode((byte[])sign.Invoke(null,
                        new object[] { key, certificate.GetPublicKey(), input, null })))).Build();
                try
                {
                    await app.AcquireTokenForClient(new[] { "https://resource.invalid/.default" }).ExecuteAsync().ConfigureAwait(false);
                    throw new InvalidOperationException("net462 fallback must fail.");
                }
                catch (TargetInvocationException error)
                {
                    var causes = error.InnerException?.InnerException as AggregateException;
                    if (causes?.InnerExceptions.Count != 2 || causes.InnerExceptions[0] != key.Failure ||
                        causes.InnerExceptions[1] is not NotSupportedException ||
                        !causes.InnerExceptions[1].Message.Contains("net462"))
                    { throw new InvalidOperationException("The net462 support boundary was lost."); }
                    report["errorChain"] = LiveValidation.SafeErrorChain(error.InnerException);
                }
                AssertNotLoaded(lazy);
                if (key.PrivateExports != 0 || transport.TokenExchanges != 0)
                { throw new InvalidOperationException("net462 exported a key or posted a token request."); }
                report["net462Rejection"] = "PASS";
                report["providerExportAttempts"] = key.PrivateExports;
                report["tokenPostsAfterFailure"] = transport.TokenExchanges;
                report["loadedNativeAsset"] = LoadedSymCrypt();
                return;
            }

            object initialized = null;
            for (int i = 0; i < 3; i++)
            {
#if NET8_0_OR_GREATER
                long allocated = GC.GetAllocatedBytesForCurrentThread();
#endif
                var clock = Stopwatch.StartNew();
                byte[] signature = (byte[])sign.Invoke(null, new object[] { key, certificate.GetPublicKey(), input, null });
                clock.Stop();
                if (i == 0)
                {
                    report["coldFallbackMilliseconds"] = clock.Elapsed.TotalMilliseconds;
#if NET8_0_OR_GREATER
                    report["coldFallbackAllocatedBytes"] = GC.GetAllocatedBytesForCurrentThread() - allocated;
#endif
                    report["coldMeasurementIncludes"] = "First adapter initialization and reflection invocation; no HTTP";
                }
                if (!native.VerifyData(input, signature)) { throw new CryptographicException("Fallback verification failed."); }
                object api = lazy.GetType().GetProperty("Value").GetValue(lazy);
                if (i > 0 && !ReferenceEquals(initialized, api))
                { throw new InvalidOperationException("Native initialization was not reused."); }
                initialized = api;
            }
            report["loadedNativeAsset"] = LoadedSymCrypt() ?? throw new InvalidOperationException("No SymCrypt module loaded.");
            report["verifiedFallback"] = "PASS";
            report["initializationReused"] = "PASS";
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
        internal bool DenyExport { get; set; }
        internal int PrivateExports { get; private set; }
        internal Exception Failure { get; } = new PlatformNotSupportedException("Injected native signing capability failure.");
        internal CapabilityFailureKey(MLDsa key) : base(key.Algorithm) => _key = key;
        protected override void SignDataCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context, Span<byte> destination) => throw Failure;
        protected override void ExportMLDsaPublicKeyCore(Span<byte> destination) => _key.ExportMLDsaPublicKey(destination);
        protected override void ExportMLDsaPrivateKeyCore(Span<byte> destination)
        {
            PrivateExports++;
            if (DenyExport) { throw new CryptographicException("Injected Linux provider export denial."); }
            _key.ExportMLDsaPrivateKey(destination);
        }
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
