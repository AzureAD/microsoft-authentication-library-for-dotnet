// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheTests
{
    /// <summary>Which cache AcquireTokenForClient uses.</summary>
    public enum AppTokenCacheMode
    {
        /// <summary>MSAL's app token cache; with an L2, an Identity.Web-style L1+L2 provider over serialization callbacks.</summary>
        Legacy,

        /// <summary>The experimental app token store.</summary>
        Store,
    }

    internal static class AppTokenTestApps
    {
        internal const string ClientId = "4b4c0d3a-5f7c-4d38-9d3a-2a0b5bfa5c11";
        internal const string HomeTenant = "7f3e9b4e-2c3a-4f6d-9a71-0c5f1c2d3e4f";
        internal static readonly string[] Scopes = { "api://resource-a/.default" };

        internal static IConfidentialClientApplication Create(
            AppTokenCacheMode mode,
            FakeTokenEndpoint tokenEndpoint,
            InMemoryAppTokenL2 l2 = null,
            Action<AppTokenStoreOptions> configureStore = null)
        {
            ConfidentialClientApplicationBuilder builder = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority("https://login.microsoftonline.com/" + HomeTenant)
                .WithClientSecret("fake-secret")
                .WithHttpClientFactory(tokenEndpoint)
                .WithLegacyCacheCompatibility(false);

            if (mode == AppTokenCacheMode.Store)
            {
                var options = new AppTokenStoreOptions { DistributedStore = l2 };
                configureStore?.Invoke(options);
                builder = builder.WithExperimentalFeatures().WithAppTokenStore(options);
            }

            IConfidentialClientApplication app = builder.Build();

            if (mode == AppTokenCacheMode.Legacy && l2 is not null)
            {
                new IdentityWebStyleAppCacheProvider(l2).Attach(app.AppTokenCache);
            }

            return app;
        }

        internal static async Task WaitUntilAsync(Func<bool> condition, string message)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    Assert.Fail("Timed out waiting: " + message);
                }

                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Waits until no new token request has arrived for 300 ms, so fire-and-forget background refreshes are counted.
        /// </summary>
        internal static async Task SettleAsync(FakeTokenEndpoint tokenEndpoint)
        {
            int last = -1;
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                int current = tokenEndpoint.TokenRequests;
                if (current == last && tokenEndpoint.InFlight == 0)
                {
                    return;
                }

                last = current;
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
    }

    internal sealed class FakeTokenResponse
    {
        internal int ExpiresIn { get; set; } = 3600;
        internal long? RefreshIn { get; set; }
        internal string Error { get; set; }

        internal static FakeTokenResponse Valid(int expiresIn = 3600, long? refreshIn = null) =>
            new FakeTokenResponse { ExpiresIn = expiresIn, RefreshIn = refreshIn };

        internal static FakeTokenResponse Failure(string error) => new FakeTokenResponse { Error = error };
    }

    /// <summary>
    /// In-process token endpoint. Each response carries a unique access token. Requests can be held at a gate.
    /// </summary>
    internal sealed class FakeTokenEndpoint : HttpMessageHandler, IMsalHttpClientFactory
    {
        private const string InstanceDiscoveryResponse =
            "{\"tenant_discovery_endpoint\":\"https://login.microsoftonline.com/tenant/.well-known/openid-configuration\"," +
            "\"api-version\":\"1.1\",\"metadata\":[{\"preferred_network\":\"login.microsoftonline.com\"," +
            "\"preferred_cache\":\"login.windows.net\",\"aliases\":[\"login.microsoftonline.com\",\"login.windows.net\"," +
            "\"login.microsoft.com\",\"sts.windows.net\"]}]}";

        private readonly HttpClient _httpClient;
        private int _tokenRequests;
        private int _inFlight;
        private volatile TaskCompletionSource<bool> _gate;

        public FakeTokenEndpoint()
        {
            _httpClient = new HttpClient(this, disposeHandler: false);
        }

        /// <summary>Chooses the response for the n-th token request (1-based) for a scope.</summary>
        public Func<int, string, FakeTokenResponse> Respond { get; set; } = (_, _) => FakeTokenResponse.Valid();

        public int TokenRequests => Volatile.Read(ref _tokenRequests);

        public int InFlight => Volatile.Read(ref _inFlight);

        public HttpClient GetHttpClient() => _httpClient;

        /// <summary>Holds token requests until <see cref="OpenGate"/> is called.</summary>
        public void CloseGate() => _gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OpenGate() => _gate?.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/discovery/instance", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, InstanceDiscoveryResponse);
            }

            if (request.Method != HttpMethod.Post || !path.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            int number = Interlocked.Increment(ref _tokenRequests);
            Interlocked.Increment(ref _inFlight);
            try
            {
                string body = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                string scope = FormValue(body, "scope");
                string tenant = path.Substring(1, path.IndexOf('/', 1) - 1);

                TaskCompletionSource<bool> gate = _gate;
                if (gate is not null)
                {
                    var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (cancellationToken.Register(() => canceled.TrySetResult(true)))
                    {
                        await Task.WhenAny(gate.Task, canceled.Task).ConfigureAwait(false);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }

                FakeTokenResponse response = Respond(number, scope);
                if (response.Error is not null)
                {
                    return Json(HttpStatusCode.BadRequest, "{\"error\":\"" + response.Error + "\",\"error_description\":\"fake failure\"}");
                }

                string refreshIn = response.RefreshIn.HasValue
                    ? ",\"refresh_in\":" + response.RefreshIn.Value.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                string expiresIn = response.ExpiresIn.ToString(CultureInfo.InvariantCulture);
                return Json(
                    HttpStatusCode.OK,
                    "{\"token_type\":\"Bearer\",\"expires_in\":" + expiresIn + ",\"ext_expires_in\":" + expiresIn + refreshIn +
                    ",\"access_token\":\"at-" + number.ToString(CultureInfo.InvariantCulture) + "-" + tenant + "\"}");
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                OpenGate();
                _httpClient.Dispose();
            }

            base.Dispose(disposing);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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

    /// <summary>A distributed store (L2) shared by several application instances in one test.</summary>
    internal sealed class InMemoryAppTokenL2 : IAppTokenDistributedStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _values = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        private int _reads;
        private int _writes;

        public int Count => _values.Count;
        public int Reads => Volatile.Read(ref _reads);
        public int Writes => Volatile.Read(ref _writes);
        public bool Fail { get; set; }

        public Task<byte[]> GetAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            if (Fail)
            {
                throw new InvalidOperationException("L2 is down.");
            }

            return Task.FromResult(_values.TryGetValue(key, out byte[] value) ? value : null);
        }

        public Task SetAsync(string key, byte[] value, DateTimeOffset absoluteExpiration, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _writes);
            if (Fail)
            {
                throw new InvalidOperationException("L2 is down.");
            }

            _values[key] = value;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Models Identity.Web's distributed token cache adapter over MSAL's serialization callbacks: an in-memory L1 per
    /// partition (SuggestedCacheKey) that expires at SuggestedCacheExpiry, and an L2 that is read only on an L1 miss.
    /// </summary>
    internal sealed class IdentityWebStyleAppCacheProvider
    {
        private readonly ConcurrentDictionary<string, L1Entry> _l1 = new ConcurrentDictionary<string, L1Entry>(StringComparer.Ordinal);
        private readonly InMemoryAppTokenL2 _l2;

        public IdentityWebStyleAppCacheProvider(InMemoryAppTokenL2 l2)
        {
            _l2 = l2;
        }

        public void Attach(ITokenCache cache)
        {
            cache.SetBeforeAccessAsync(OnBeforeAccessAsync);
            cache.SetAfterAccessAsync(OnAfterAccessAsync);
        }

        private async Task OnBeforeAccessAsync(TokenCacheNotificationArgs args)
        {
            byte[] bytes;
            if (_l1.TryGetValue(args.SuggestedCacheKey, out L1Entry entry) && entry.ExpiresOn > DateTimeOffset.UtcNow)
            {
                bytes = entry.Bytes;
            }
            else
            {
                bytes = await _l2.GetAsync(args.SuggestedCacheKey, args.CancellationToken).ConfigureAwait(false);
                if (bytes is not null)
                {
                    _l1[args.SuggestedCacheKey] = new L1Entry(bytes, DateTimeOffset.UtcNow.AddHours(1));
                }
            }

            args.TokenCache.DeserializeMsalV3(bytes, shouldClearExistingCache: true);
        }

        private async Task OnAfterAccessAsync(TokenCacheNotificationArgs args)
        {
            if (!args.HasStateChanged)
            {
                return;
            }

            byte[] bytes = args.TokenCache.SerializeMsalV3();
            DateTimeOffset expiresOn = args.SuggestedCacheExpiry ?? DateTimeOffset.UtcNow.AddHours(1);
            _l1[args.SuggestedCacheKey] = new L1Entry(bytes, expiresOn);
            await _l2.SetAsync(args.SuggestedCacheKey, bytes, expiresOn, args.CancellationToken).ConfigureAwait(false);
        }

        private sealed class L1Entry
        {
            public L1Entry(byte[] bytes, DateTimeOffset expiresOn)
            {
                Bytes = bytes;
                ExpiresOn = expiresOn;
            }

            public byte[] Bytes { get; }
            public DateTimeOffset ExpiresOn { get; }
        }
    }
}
