// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Test.Integration.HeadlessTests
{
    // Only used by the serial, opt-in lab exchange. Never retain a signed assertion, proof or token.
    internal sealed class FicExchangeDiagnostics : DelegatingHandler, IMsalHttpClientFactory
    {
        private readonly HttpClient _client;
        private readonly StringBuilder _trace = new();

        internal FicExchangeDiagnostics() : base(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            _client = new HttpClient(this, disposeHandler: false);
        }

        public HttpClient GetHttpClient() => _client;
        internal string Status { get; private set; }
        internal string Transcript => _trace.Length == 0 ? "No token POST observed." : _trace.ToString();

        internal void Reset()
        {
            Status = null;
            _trace.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            _trace.AppendLine($"{request.Method} {request.RequestUri.AbsoluteUri} HTTP/{request.Version}");
            var body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _ = request.Content.Headers.ContentLength;
            AppendHeaders(request.Headers);
            AppendHeaders(request.Content.Headers);
            _trace.AppendLine().AppendLine(string.Join("&", body.Split('&').Select(RedactField)));
            _trace.AppendLine();

            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            Status = $"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}";
            _trace.AppendLine(Status);
            AppendHeaders(response.Headers);
            AppendHeaders(response.Content.Headers);
            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _trace.AppendLine().AppendLine(SafeBody(text));
            if (response.Headers.TryGetValues("x-ms-request-id", out var ids))
            {
                Status += ", x-ms-request-id=" + ids.First();
            }

            string proof = body.Split('&').FirstOrDefault(field => field.StartsWith("req_cnf_proof=", StringComparison.Ordinal));
            if (proof != null)
            {
                using var header = JsonDocument.Parse(Base64UrlHelpers.DecodeBytes(proof.Split('=', 2)[1].Split('.')[0]));
                var jwt = header.RootElement;
                _trace.AppendLine($"Redacted proof: alg={jwt.GetProperty("alg")}, typ={jwt.GetProperty("typ")}, x5c count={jwt.GetProperty("x5c").GetArrayLength()}");
            }

            return response;
        }

        private void AppendHeaders(HttpHeaders headers)
        {
            foreach (var header in headers.NonValidated)
            {
                bool sensitive = header.Key.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Contains("auth", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Contains("token", StringComparison.OrdinalIgnoreCase);
                foreach (var value in header.Value)
                {
                    _trace.AppendLine($"{header.Key}: {(sensitive ? "[REDACTED]" : value)}");
                }
            }
        }

        private static string RedactField(string field)
        {
            string name = field.Split('=', 2)[0];
            return name is "client_id" or "client_assertion_type" or "scope" or "grant_type" or "token_type" or "client_info"
                ? field : name + "=[REDACTED]";
        }

        private static string SafeBody(string text)
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                if (json.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var fields = json.RootElement.EnumerateObject().ToArray();
                    if (fields.All(p => p.Name is "error" or "error_description" or "error_codes" or "timestamp"
                        or "trace_id" or "correlation_id" or "error_uri" or "suberror"))
                    {
                        return Regex.Replace(text, @"[A-Za-z0-9_=-]{64,}", "[REDACTED]");
                    }

                    return JsonSerializer.Serialize(fields.ToDictionary(p => p.Name, p =>
                        p.Name is "token_type" or "expires_in" or "ext_expires_in" ? p.Value.ToString() : "[REDACTED]"));
                }
            }
            catch (JsonException)
            {
                // A non-OAuth response may contain credentials. Preserve only status and headers.
            }

            return "[REDACTED]";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _client.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
