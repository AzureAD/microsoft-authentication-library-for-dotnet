// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    /// <summary>
    /// In-process token endpoint. Never touches the network; any request it does not recognize is counted and rejected.
    /// </summary>
    internal sealed class FakeEsts : HttpMessageHandler, IMsalHttpClientFactory
    {
        private const string TokenPathSuffix = "/oauth2/v2.0/token";

        private const string InstanceDiscoveryResponse =
            "{\"tenant_discovery_endpoint\":\"https://login.microsoftonline.com/tenant/.well-known/openid-configuration\"," +
            "\"api-version\":\"1.1\",\"metadata\":[{\"preferred_network\":\"login.microsoftonline.com\"," +
            "\"preferred_cache\":\"login.windows.net\",\"aliases\":[\"login.microsoftonline.com\",\"login.windows.net\"," +
            "\"login.microsoft.com\",\"sts.windows.net\"]}]}";

        private readonly HttpClient _httpClient;
        private readonly TimeSpan _latency;
        private readonly int _expiresInSeconds;
        private readonly int? _refreshInSeconds;
        private long _tokenCalls;
        private long _discoveryCalls;
        private long _unexpectedCalls;

        public FakeEsts(TimeSpan latency, int expiresInSeconds = BenchConstants.DefaultExpiresInSeconds, int? refreshInSeconds = null)
        {
            _latency = latency;
            _expiresInSeconds = expiresInSeconds;
            _refreshInSeconds = refreshInSeconds;
            _httpClient = new HttpClient(this, disposeHandler: false);
        }

        public long TokenCalls => Interlocked.Read(ref _tokenCalls);

        public long DiscoveryCalls => Interlocked.Read(ref _discoveryCalls);

        public long UnexpectedCalls => Interlocked.Read(ref _unexpectedCalls);

        public HttpClient GetHttpClient() => _httpClient;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith(TokenPathSuffix, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _tokenCalls);
                string body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                int audience = Audiences.FromScope(FormValue(body, "scope"));
                string clientId = FormValue(body, "client_id");
                int tenantEnd = path.IndexOf('/', 1);
                string tenant = tenantEnd > 1 ? path.Substring(1, tenantEnd - 1) : null;
                if (audience < 0 || tenant is null || clientId is null)
                {
                    Interlocked.Increment(ref _unexpectedCalls);
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                }

                if (_latency > TimeSpan.Zero)
                {
                    await Task.Delay(_latency, cancellationToken).ConfigureAwait(false);
                }

                string token = FakeTokens.Create(tenant, audience, clientId, DateTimeOffset.UtcNow, _expiresInSeconds);
                string refreshIn = _refreshInSeconds.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $",\"refresh_in\":{_refreshInSeconds.Value}")
                    : string.Empty;
                string json = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{{\"token_type\":\"Bearer\",\"expires_in\":{_expiresInSeconds},\"ext_expires_in\":{_expiresInSeconds}{refreshIn},\"access_token\":\"{token}\"}}");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }

            if (path.EndsWith("/discovery/instance", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _discoveryCalls);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InstanceDiscoveryResponse, Encoding.UTF8, "application/json") };
            }

            Interlocked.Increment(ref _unexpectedCalls);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _httpClient.Dispose();
            }

            base.Dispose(disposing);
        }

        private static string FormValue(string body, string name)
        {
            foreach (string pair in body.Split('&'))
            {
                int separator = pair.IndexOf('=');
                if (separator == name.Length && pair.StartsWith(name, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(pair.Substring(separator + 1).Replace('+', ' '));
                }
            }

            return null;
        }
    }
}
