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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

#pragma warning disable SYSLIB5006
internal static class LiveValidation
{
    internal sealed class Configuration
    {
        public Configuration() { }
        public string CredentialId { get; set; }
        public string Algorithm { get; set; }
        public string Authority { get; set; }
        public string DataCenter { get; set; }
        public string[] AdditionalEndpointOrigins { get; set; }
        public string ClientId { get; set; }
        public string[] Scopes { get; set; }
        public bool SendX5C { get; set; }
        public string PfxPath { get; set; }
        public string PasswordEnvironmentVariable { get; set; }
        public string LoadingFlags { get; set; } = "EphemeralKeySet";
        public string StoreLocation { get; set; } = "LocalMachine";
        public string StoreName { get; set; } = "My";
        public string Thumbprint { get; set; }
        public string Commit { get; set; }
        public string PackageSha256 { get; set; }
    }

    internal static async Task<int> RunAsync(string configurationPath, string reportPath, string credentialId = null)
    {
        Configuration configuration = new Configuration();
        var report = new Dictionary<string, object>
        {
            ["os"] = Environment.OSVersion.VersionString,
            ["actualRuntime"] = Environment.Version.ToString(),
            ["processBits"] = IntPtr.Size * 8,
#if NETFRAMEWORK
            ["processArchitecture"] = IntPtr.Size == 4 ? "X86" : Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"),
            ["installedFramework"] = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Version", null),
#else
            ["processArchitecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
#endif
            ["consumerTarget"] = typeof(LiveValidation).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName,
            ["msalVersion"] = typeof(ConfidentialClientApplicationBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion,
            ["load"] = "NOT RUN",
            ["access"] = "NOT RUN",
            ["nativeSigning"] = "NOT RUN",
            ["backend"] = "NOT RUN",
            ["assertionVerification"] = "NOT RUN",
            ["liveEsts"] = "NOT RUN",
            ["cache"] = "NOT RUN",
        };
        string stage = "configuration";
        string api = "Read and validate live configuration";
        var signingEvents = new List<string>();
        try
        {
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(configurationPath)))
            {
                JsonElement element = document.RootElement.ValueKind == JsonValueKind.Array
                    ? document.RootElement.EnumerateArray().Single(c => c.GetProperty("CredentialId").GetString() == credentialId)
                    : document.RootElement;
                configuration = JsonSerializer.Deserialize<Configuration>(element.GetRawText())
                    ?? throw new ArgumentException("A configuration object is required.");
            }
            if (string.IsNullOrWhiteSpace(configuration.PfxPath))
            { configuration.PfxPath = null; }
            if (!new[] { "ML-DSA-44", "ML-DSA-65", "ML-DSA-87", "ES256", "ES384" }.Contains(configuration.Algorithm) ||
                string.IsNullOrWhiteSpace(configuration.PfxPath) == string.IsNullOrWhiteSpace(configuration.Thumbprint))
            {
                throw new ArgumentException("Specify a supported assertion algorithm and exactly one PFX or store credential.");
            }
            report["commit"] = SafeIdentifier(configuration.Commit);
            report["packageSha256"] = SafeIdentifier(configuration.PackageSha256);
            report["credentialId"] = SafeIdentifier(configuration.CredentialId);
            report["credentialSource"] = string.IsNullOrEmpty(configuration.PfxPath) ? "Windows certificate store" : "Configured encrypted PFX";
            report["algorithm"] = configuration.Algorithm;
            report["sendX5C"] = configuration.SendX5C;
            if (configuration.DataCenter is not null && SafeIdentifier(configuration.DataCenter) is null)
            {
                throw new ArgumentException("The requested data-center routing value is invalid.");
            }
            report["requestedDataCenter"] = configuration.DataCenter;
            var extraQueryParameters = new Dictionary<string, (string Value, bool IncludeInCacheKey)>();
            if (configuration.DataCenter is not null)
            {
                extraQueryParameters.Add("dc", (configuration.DataCenter, false));
            }
            report["loadingFlags"] = string.IsNullOrEmpty(configuration.PfxPath) ? "Existing store policy" : configuration.LoadingFlags;
            bool mlDsa = configuration.Algorithm.StartsWith("ML-DSA-", StringComparison.Ordinal);
            report["nativeMlDsaSupported"] = MLDsa.IsSupported;
            if (mlDsa && !MLDsa.IsSupported)
            {
                report["providerSupport"] = "UNSUPPORTED";
                report["liveEsts"] = "BLOCKED";
                report["reason"] = "The native provider does not support ML-DSA; this required case was not passed or skipped.";
                return 2;
            }
            stage = "load";
            api = string.IsNullOrEmpty(configuration.PfxPath) ? "X509Store.Certificates (exact thumbprint)" : "X509CertificateLoader.LoadPkcs12FromFile";
            using (X509Certificate2 certificate = LoadCertificate(configuration))
            {
                report["load"] = "PASS";
                report["subjectKeyOid"] = certificate.GetKeyAlgorithm();
                report["issuerSignatureOid"] = certificate.SignatureAlgorithm.Value;
                report["certificateThumbprint"] = certificate.Thumbprint;
                string thumbprint256;
                using (SHA256 sha = SHA256.Create())
                {
                    thumbprint256 = BitConverter.ToString(sha.ComputeHash(certificate.RawData)).Replace("-", "");
                }
                report["certificateThumbprint256"] = thumbprint256;
                report["hasPrivateKey"] = certificate.HasPrivateKey;
                stage = "access";
                api = "X509Certificate2.GetMLDsaPrivateKey";
                if (mlDsa)
                {
                    using (MLDsa key = certificate.GetMLDsaPrivateKey())
                    {
                        if (key is null)
                        {
                            report["accessReason"] = "The supported accessor returned no private key";
                            throw new CryptographicException("No certificate-associated ML-DSA key.");
                        }
                        api = "MLDsa.ExportMLDsaPublicKey / X509Certificate2.GetPublicKey (matching check)";
                        if (key.Algorithm.Name != configuration.Algorithm ||
                            !key.ExportMLDsaPublicKey().SequenceEqual(certificate.GetPublicKey()))
                        {
                            report["accessReason"] = "Missing or mismatched certificate-associated key";
                            throw new CryptographicException("The certificate-associated ML-DSA key does not match the configured credential.");
                        }
                        report["keyImplementation"] = key.GetType().FullName;
                        if (key is MLDsaCng cng)
                        {
                            api = "MLDsaCng.GetKey / CngKey.Provider";
                            using (CngKey providerKey = cng.GetKey())
                            {
                                report["provider"] = providerKey.Provider.Provider;
                            }
                        }
                    }
                }
                else
                {
                    api = "X509Certificate2.GetECDsaPrivateKey / public-key matching";
                    using (ECDsa key = certificate.GetECDsaPrivateKey())
                    using (ECDsa publicKey = certificate.GetECDsaPublicKey())
                    {
                        if (key is null || publicKey is null)
                        { throw new CryptographicException("The certificate-associated ECDSA key is missing."); }
                        byte[] curve = configuration.Algorithm == "ES256"
                            ? new byte[] { 6, 8, 42, 134, 72, 206, 61, 3, 1, 7 }
                            : new byte[] { 6, 5, 43, 129, 4, 0, 34 };
                        byte[] challenge = new byte[32];
                        using (RandomNumberGenerator random = RandomNumberGenerator.Create()) { random.GetBytes(challenge); }
                        if (!certificate.GetKeyAlgorithmParameters().SequenceEqual(curve) ||
                            !publicKey.VerifyData(challenge, key.SignData(challenge, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256))
                        { throw new CryptographicException("The ECDSA algorithm or key does not match."); }
                        report["keyImplementation"] = key.GetType().FullName;
                    }
                }
                report["access"] = "PASS";

                if (string.IsNullOrWhiteSpace(configuration.Authority) || string.IsNullOrWhiteSpace(configuration.ClientId) ||
                    configuration.Scopes is null || configuration.Scopes.Length == 0 ||
                    configuration.Scopes.Any(string.IsNullOrWhiteSpace))
                {
                    report["liveEsts"] = "BLOCKED";
                    report["reason"] = "Authorized authority, client ID and scopes were not supplied; no endpoint was contacted.";
                    return 2;
                }
                stage = "configuration";
                api = "Validate authorized authority";
                var authority = new Uri(configuration.Authority, UriKind.Absolute);
                if (authority.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(authority.UserInfo))
                {
                    throw new ArgumentException("The configured authority must be HTTPS without user information.");
                }

                using (var transport = new VerifiedTransport(configuration, certificate, report,
                    (nextStage, nextApi) => { stage = nextStage; api = nextApi; }))
                using (var http = new HttpClient(transport) { Timeout = TimeSpan.FromMinutes(2) })
                using (var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
                {
                    transport.Client = http;
                    var application = ConfidentialClientApplicationBuilder.Create(configuration.ClientId)
                        .WithAuthority(configuration.Authority, validateAuthority: false)
                        .WithInstanceDiscovery(false)
                        .WithCertificate(certificate)
                        .WithLogging((_, message, pii) =>
                        {
                            if (pii)
                            { return; }
                            if (message.IndexOf("ML-DSA signing backend=Native;", StringComparison.Ordinal) < 0)
                            { return; }
                            signingEvents.Add("Native");
                            report["backend"] = "Native";
                            report["nativeSigning"] = message.IndexOf("; outcome=success;", StringComparison.Ordinal) >= 0 ? "PASS" : "FAIL";
                        }, LogLevel.Info, enablePiiLogging: false)
                        .WithHttpClientFactory(transport)
                        .Build();
                    stage = "request";
                    api = "WithCertificate.AcquireTokenForClient.ExecuteAsync";
                    Guid correlation = Guid.NewGuid();
                    report["correlationId"] = correlation;
                    AuthenticationResult first = await application.AcquireTokenForClient(configuration.Scopes)
                        .WithExtraQueryParameters(extraQueryParameters)
                        .WithSendX5C(configuration.SendX5C).WithForceRefresh(true).WithCorrelationId(correlation)
                        .ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                    if (transport.TokenExchanges == 0 ||
                        first.AuthenticationResultMetadata.TokenSource != TokenSource.IdentityProvider ||
                        string.IsNullOrEmpty(first.AccessToken) || !Equals(report["assertionVerification"], "PASS") ||
                        !Equals(report["backend"], "Native") || !Equals(report["nativeSigning"], "PASS") ||
                        signingEvents.Count != (mlDsa ? 1 : 0) ||
                        first.CertificateThumbprint256 != thumbprint256)
                    {
                        throw new InvalidOperationException("A verified, real token-endpoint exchange was required.");
                    }
                    report["liveEsts"] = "PASS";
                    report["resultCertificate"] = "PASS";
                    stage = "cache";
                    api = "Subsequent AcquireTokenForClient.ExecuteAsync";
                    int exchanges = transport.TokenExchanges;
                    int signatures = signingEvents.Count;
                    AuthenticationResult cached = await application.AcquireTokenForClient(configuration.Scopes)
                        .WithExtraQueryParameters(extraQueryParameters)
                        .WithSendX5C(configuration.SendX5C).ExecuteAsync(cancellation.Token).ConfigureAwait(false);
                    if (cached.AuthenticationResultMetadata.TokenSource != TokenSource.Cache ||
                        transport.TokenExchanges != exchanges || signingEvents.Count != signatures ||
                        cached.CertificateThumbprint256 is not null)
                    {
                        throw new InvalidOperationException("The subsequent acquisition did not use the token cache.");
                    }
                    report["cache"] = "PASS";
                    report["tokenExchanges"] = transport.TokenExchanges;
                }
            }
            return 0;
        }
        catch (Exception exception)
        {
            report[stage] = "FAIL";
            report["failedApi"] = api;
            // Exception messages and service bodies can contain assertions or other credentials.
            report["errorType"] = exception.GetType().FullName;
            report["hresult"] = "0x" + exception.HResult.ToString("X8");
            report["errorChain"] = SafeErrorChain(exception);
            if (exception is MsalException msal)
            {
                report["msalErrorCode"] = SafeIdentifier(msal.ErrorCode);
                if (Guid.TryParse(msal.CorrelationId, out Guid serviceCorrelation))
                {
                    report["serviceCorrelationId"] = serviceCorrelation;
                }
            }
            if (exception is MsalServiceException service)
            {
                report["httpStatus"] = service.StatusCode;
                try
                {
                    using (JsonDocument body = JsonDocument.Parse(service.ResponseBody ?? "{}"))
                    {
                        if (body.RootElement.ValueKind == JsonValueKind.Object &&
                            body.RootElement.TryGetProperty("error_codes", out JsonElement codes) &&
                            codes.ValueKind == JsonValueKind.Array)
                        {
                            report["serviceErrorCodes"] = codes.EnumerateArray().Take(16)
                                .Where(c => c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out _))
                                .Select(c => c.GetInt64()).ToArray();
                            if (((long[])report["serviceErrorCodes"]).Contains(5002738))
                            {
                                report["serviceFailureCategory"] = "UnsupportedAssertionAlgorithm";
                                Match supported = Regex.Match(service.Message,
                                    @"Supported signing algorithms are: '(?<algorithms>[A-Za-z0-9, _-]{1,256})'",
                                    RegexOptions.IgnoreCase);
                                if (supported.Success) { report["serviceSupportedAlgorithms"] = supported.Groups["algorithms"].Value; }
                            }
                        }
                    }
                }
                catch (JsonException) { }
            }
            return 1;
        }
        finally
        {
            report["signingEvents"] = signingEvents;
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(report));
        }
    }

    private static string SafeIdentifier(string value) =>
        value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_.-]{1,128}\z") ? value : null;

    private static X509Certificate2 LoadCertificate(Configuration configuration)
    {
        if (!string.IsNullOrEmpty(configuration.PfxPath))
        {
            string password = string.IsNullOrEmpty(configuration.PasswordEnvironmentVariable)
                ? null : Environment.GetEnvironmentVariable(configuration.PasswordEnvironmentVariable);
            if (!string.IsNullOrEmpty(configuration.PasswordEnvironmentVariable) && password is null)
            {
                throw new InvalidOperationException("The configured PFX password environment variable is missing.");
            }
            return X509CertificateLoader.LoadPkcs12FromFile(configuration.PfxPath, password,
                (X509KeyStorageFlags)Enum.Parse(typeof(X509KeyStorageFlags), configuration.LoadingFlags));
        }
        using (var store = new X509Store(configuration.StoreName,
            (StoreLocation)Enum.Parse(typeof(StoreLocation), configuration.StoreLocation)))
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            X509Certificate2Collection certificates = store.Certificates;
            try
            {
                X509Certificate2[] matches = certificates.Cast<X509Certificate2>().Where(c =>
                    string.Equals(c.Thumbprint, configuration.Thumbprint, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                { throw new CryptographicException("Expected exactly one configured store certificate."); }
                return new X509Certificate2(matches[0]);
            }
            finally { foreach (X509Certificate2 certificate in certificates) { certificate.Dispose(); } }
        }
    }

    internal sealed class VerifiedTransport : DelegatingHandler, IMsalHttpClientFactory
    {
        private readonly Configuration _configuration;
        private readonly X509Certificate2 _certificate;
        private readonly Dictionary<string, object> _report;
        private readonly Action<string, string> _setStage;
        private readonly HashSet<string> _allowedOrigins;
        internal HttpClient Client { get; set; }
        internal int TokenExchanges { get; private set; }

        internal VerifiedTransport(Configuration configuration, X509Certificate2 certificate, Dictionary<string, object> report,
            Action<string, string> setStage, HttpMessageHandler testTransport = null)
            : base(testTransport ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            _configuration = configuration;
            _certificate = certificate;
            _report = report;
            _setStage = setStage;
            _allowedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string value in new[] { configuration.Authority }.Concat(configuration.AdditionalEndpointOrigins ?? Array.Empty<string>()))
            {
                var uri = new Uri(value, UriKind.Absolute);
                if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
                {
                    throw new ArgumentException("Only explicitly configured HTTPS endpoint origins are permitted.");
                }
                _allowedOrigins.Add(uri.GetLeftPart(UriPartial.Authority));
            }
        }

        public HttpClient GetHttpClient() => Client;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _setStage("request", "Validate configured endpoint origin");
            if (request.RequestUri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(request.RequestUri.UserInfo) ||
                !_allowedOrigins.Contains(request.RequestUri.GetLeftPart(UriPartial.Authority)))
            {
                throw new InvalidOperationException("The request is outside the configured authority origin.");
            }
            if (request.Method == HttpMethod.Post)
            {
                if (_configuration.DataCenter is not null)
                {
                    string[] routes = request.RequestUri.Query.TrimStart('?').Split('&')
                        .Select(value => value.Split(new[] { '=' }, 2))
                        .Where(pair => Uri.UnescapeDataString(pair[0]) == "dc" && pair.Length == 2)
                        .Select(pair => Uri.UnescapeDataString(pair[1])).ToArray();
                    if (routes.Length != 1 || routes[0] != _configuration.DataCenter)
                    {
                        throw new InvalidOperationException("The token request did not include the configured data-center route.");
                    }
                    _report["dataCenterRouting"] = "PASS";
                }
                _setStage("assertionVerification", "Validate outgoing JWS headers, claims and signature");
                _report["assertionVerification"] = "FAIL";
                var form = (await request.Content.ReadAsStringAsync().ConfigureAwait(false)).Split('&')
                    .Select(p => p.Split(new[] { '=' }, 2))
                    .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace("+", " ")));
                if (form["grant_type"] != "client_credentials" ||
                    form["client_assertion_type"] != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer")
                {
                    throw new CryptographicException("Unexpected token request.");
                }
                string[] parts = form["client_assertion"].Split('.');
                if (parts.Length != 3)
                { throw new CryptographicException("Invalid compact assertion."); }
                byte[] input = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
                byte[] signature = Decode(parts[2]);
                using (JsonDocument header = JsonDocument.Parse(Decode(parts[0])))
                using (JsonDocument payload = JsonDocument.Parse(Decode(parts[1])))
                using (SHA256 sha = SHA256.Create())
                {
                    JsonElement h = header.RootElement;
                    JsonElement p = payload.RootElement;
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (h.GetProperty("alg").GetString() != _configuration.Algorithm ||
                        h.GetProperty("typ").GetString() != "JWT" ||
                        h.GetProperty("x5t#S256").GetString() != Encode(sha.ComputeHash(_certificate.RawData)) ||
                        h.TryGetProperty("x5t", out _) ||
                        h.TryGetProperty("x5c", out JsonElement x5c) != _configuration.SendX5C ||
                        (_configuration.SendX5C && x5c.GetString() != Convert.ToBase64String(_certificate.RawData)) ||
                        p.GetProperty("iss").GetString() != _configuration.ClientId ||
                        p.GetProperty("sub").GetString() != _configuration.ClientId ||
                        p.GetProperty("aud").GetString() != request.RequestUri.GetLeftPart(UriPartial.Path) ||
                        !Guid.TryParse(p.GetProperty("jti").GetString(), out _) ||
                        p.GetProperty("nbf").GetInt64() > now + 60 ||
                        p.GetProperty("exp").GetInt64() <= now ||
                        p.GetProperty("exp").GetInt64() > now + 3600)
                    {
                        throw new CryptographicException("Assertion headers or claims do not match the configured credential and endpoint.");
                    }
                }
                bool verified;
                if (_configuration.Algorithm == "ES256" || _configuration.Algorithm == "ES384")
                {
                    using (ECDsa publicKey = _certificate.GetECDsaPublicKey())
                    {
                        verified = publicKey is not null && publicKey.VerifyData(input, signature,
                            _configuration.Algorithm == "ES256" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384);
                    }
                    _report["verifier"] = "Native ECDSA public-key verification";
                    _report["backend"] = "Native";
                    _report["nativeSigning"] = verified ? "PASS" : "FAIL";
                }
                else if (Equals(_report["backend"], "Native"))
                {
                    using (MLDsa publicKey = _certificate.GetMLDsaPublicKey())
                    {
                        verified = publicKey is not null && publicKey.VerifyData(input, signature);
                    }
                    _report["verifier"] = "Native ML-DSA public-key verification";
                }
                else
                { throw new InvalidOperationException("No actual signing backend was observed."); }
                if (!verified)
                { throw new CryptographicException("Outgoing assertion verification failed."); }
                _report["assertionVerification"] = "PASS";
                TokenExchanges++;
                _report["tokenExchanges"] = TokenExchanges;
                _setStage("liveEsts", "HttpClientHandler.SendAsync (token endpoint)");
            }
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (request.Method == HttpMethod.Post)
            {
                _report["httpStatus"] = (int)response.StatusCode;
                if (response.Headers.TryGetValues("x-ms-ests-server", out IEnumerable<string> servers))
                {
                    string server = servers.FirstOrDefault();
                    if (server is not null && Regex.IsMatch(server, @"\A[A-Za-z0-9 ._:,()/\-]{1,256}\z"))
                    { _report["estsServer"] = server; }
                }
            }
            return response;
        }
    }

    internal static List<Dictionary<string, object>> SafeErrorChain(Exception exception)
    {
        const int Limit = 5;
        var errors = new List<Dictionary<string, object>>();
        var pending = new Queue<Exception>();
        pending.Enqueue(exception);
        while (pending.Count != 0 && errors.Count < Limit)
        {
            Exception current = pending.Dequeue();
            var error = new Dictionary<string, object>
            {
                ["type"] = current.GetType().FullName,
                ["hresult"] = "0x" + current.HResult.ToString("X8")
            };
            if (current is System.ComponentModel.Win32Exception win32) { error["win32Error"] = win32.NativeErrorCode; }
            if (current.InnerException is System.ComponentModel.Win32Exception innerWin32) { error["win32Error"] = innerWin32.NativeErrorCode; }
            if (current is MsalException msal) { error["msalErrorCode"] = SafeIdentifier(msal.ErrorCode); }
            errors.Add(error);
            IEnumerable<Exception> children = current is AggregateException aggregate ? aggregate.InnerExceptions :
                current.InnerException is null ? Array.Empty<Exception>() : new[] { current.InnerException };
            foreach (Exception child in children.Take(Limit - errors.Count - pending.Count)) { pending.Enqueue(child); }
        }
        return errors;
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string text)
    {
        string padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight((padded.Length + 3) / 4 * 4, '='));
    }
}
#pragma warning restore SYSLIB5006
