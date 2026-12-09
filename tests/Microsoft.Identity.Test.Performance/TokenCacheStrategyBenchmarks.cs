// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters.Json;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Cache;

namespace Microsoft.Identity.Test.Performance
{
    [Config(typeof(StrategyConfig))]
    [GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
    [CategoriesColumn]
    public class TokenCacheStrategyBenchmarks
    {
        private const string ClientId = "snapshot-benchmark";
        private static readonly string[] s_tenants =
        {
            "11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222"
        };
        private static readonly string s_cachedToken = new string('x', 3000);
        private static readonly string s_refreshedToken = new string('y', 3000);

        private readonly ConcurrentDictionary<string, byte[]> _jsonPartitions = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TokenCacheSnapshot> _snapshotPartitions = new ConcurrentDictionary<string, TokenCacheSnapshot>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string Tenant, string Scope), AuthenticationResult> _externalTokens =
            new ConcurrentDictionary<(string Tenant, string Scope), AuthenticationResult>();
        private readonly Dictionary<string, byte[]> _warmJson = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _expiredJson = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, TokenCacheSnapshot> _warmSnapshots = new Dictionary<string, TokenCacheSnapshot>(StringComparer.Ordinal);
        private readonly Dictionary<string, TokenCacheSnapshot> _expiredSnapshots = new Dictionary<string, TokenCacheSnapshot>(StringComparer.Ordinal);
        private readonly Dictionary<(string Tenant, string Scope), AuthenticationResult> _warmTokens =
            new Dictionary<(string Tenant, string Scope), AuthenticationResult>();
        private readonly Dictionary<(string Tenant, string Scope), AuthenticationResult> _expiredTokens =
            new Dictionary<(string Tenant, string Scope), AuthenticationResult>();
        private readonly string[] _hitScopes = { "api://resource-0/.default" };
        private string[] _missScopes;
        private IConfidentialClientApplication _jsonApp;
        private IConfidentialClientApplication _snapshotApp;
        private IConfidentialClientApplication _externalApp;
        private TokenEndpoint _endpoint;
        private int _next;
        private int _externalMsalCalls;
        private int _jsonWrites;
        private int _snapshotWrites;
        private int _requestsBeforeIteration;

        [Params(1, 10, 100)]
        public int TokensPerPartition { get; set; }

        [GlobalSetup]
        public async Task SetupAsync()
        {
            if (TokensPerPartition <= 0)
            {
                throw new InvalidOperationException("Cache strategy benchmarks require a positive token count.");
            }

            _missScopes = new[] { $"api://resource-{TokensPerPartition}/.default" };
            CreateFixtures();
            _endpoint = new TokenEndpoint();
            _jsonApp = CreateApplication();
            _snapshotApp = CreateApplication();
            _externalApp = CreateApplication(disableInternalCache: true);

            _jsonApp.AppTokenCache.SetBeforeAccess(args =>
                args.TokenCache.DeserializeMsalV3(_jsonPartitions[args.SuggestedCacheKey], shouldClearExistingCache: true));
            _jsonApp.AppTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    _jsonPartitions[args.SuggestedCacheKey] = args.TokenCache.SerializeMsalV3();
                    _jsonWrites++;
                }
            });
            _snapshotApp.AppTokenCache.SetBeforeAccess(args =>
                ((ITokenCacheSnapshotProvider)args.TokenCache).RestoreSnapshot(_snapshotPartitions[args.SuggestedCacheKey]));
            _snapshotApp.AppTokenCache.SetAfterAccess(args =>
            {
                if (args.HasStateChanged)
                {
                    _snapshotPartitions[args.SuggestedCacheKey] = ((ITokenCacheSnapshotProvider)args.TokenCache).CreateSnapshot();
                    _snapshotWrites++;
                }
            });
            await ValidateStrategiesAsync().ConfigureAwait(false);
            ResetWarmCache();
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            _endpoint?.Dispose();
        }

        [IterationSetup(Targets = new[] { nameof(JsonCacheMiss), nameof(SnapshotCacheMiss), nameof(ExternalCacheMiss) })]
        public void ResetCacheMiss()
        {
            ResetWarmCache();
            _requestsBeforeIteration = _endpoint.RequestCount;
        }

        [IterationSetup(Targets = new[] { nameof(JsonExpiredRefresh), nameof(SnapshotExpiredRefresh), nameof(ExternalExpiredRefresh) })]
        public void ResetExpiredCache()
        {
            ResetStores(_expiredJson, _expiredSnapshots, _expiredTokens);
            _requestsBeforeIteration = _endpoint.RequestCount;
        }

        [IterationCleanup(Targets = new[]
        {
            nameof(JsonCacheMiss), nameof(SnapshotCacheMiss), nameof(ExternalCacheMiss),
            nameof(JsonExpiredRefresh), nameof(SnapshotExpiredRefresh), nameof(ExternalExpiredRefresh)
        })]
        public void VerifyRefillIteration()
        {
            if (_endpoint.RequestCount - _requestsBeforeIteration != 1)
            {
                throw new InvalidOperationException("Each miss/refresh iteration must perform exactly one token request.");
            }
        }

        [Benchmark(Baseline = true)]
        [BenchmarkCategory("WarmHit")]
        public Task<AuthenticationResult> JsonWarmHit() => AcquireAsync(_jsonApp, _hitScopes);

        [Benchmark]
        [BenchmarkCategory("WarmHit")]
        public Task<AuthenticationResult> SnapshotWarmHit() => AcquireAsync(_snapshotApp, _hitScopes);

        [Benchmark]
        [BenchmarkCategory("WarmHit")]
        public Task<AuthenticationResult> ExternalWarmHit() => AcquireExternalAsync(_hitScopes);

        [Benchmark(Baseline = true)]
        [BenchmarkCategory("CacheMiss")]
        public Task<AuthenticationResult> JsonCacheMiss() => AcquireAsync(_jsonApp, _missScopes);

        [Benchmark]
        [BenchmarkCategory("CacheMiss")]
        public Task<AuthenticationResult> SnapshotCacheMiss() => AcquireAsync(_snapshotApp, _missScopes);

        [Benchmark]
        [BenchmarkCategory("CacheMiss")]
        public Task<AuthenticationResult> ExternalCacheMiss() => AcquireExternalAsync(_missScopes);

        [Benchmark(Baseline = true)]
        [BenchmarkCategory("ExpiredRefresh")]
        public Task<AuthenticationResult> JsonExpiredRefresh() => AcquireAsync(_jsonApp, _hitScopes);

        [Benchmark]
        [BenchmarkCategory("ExpiredRefresh")]
        public Task<AuthenticationResult> SnapshotExpiredRefresh() => AcquireAsync(_snapshotApp, _hitScopes);

        [Benchmark]
        [BenchmarkCategory("ExpiredRefresh")]
        public Task<AuthenticationResult> ExternalExpiredRefresh() => AcquireExternalAsync(_hitScopes);

        private Task<AuthenticationResult> AcquireAsync(IConfidentialClientApplication app, string[] scopes)
        {
            return app.AcquireTokenForClient(scopes)
                .WithTenantId(s_tenants[_next++ & 1])
                .ExecuteAsync();
        }

        private async Task<AuthenticationResult> AcquireExternalAsync(string[] scopes)
        {
            string tenant = s_tenants[_next++ & 1];
            // This cache belongs to one app/authority and uses one scope per request.
            var key = (tenant, scopes[0]);
            if (_externalTokens.TryGetValue(key, out AuthenticationResult cached) &&
                cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
            {
                return cached;
            }

            _externalMsalCalls++;
            AuthenticationResult result = await _externalApp.AcquireTokenForClient(scopes)
                .WithTenantId(tenant)
                .ExecuteAsync()
                .ConfigureAwait(false);
            _externalTokens[key] = result;
            return result;
        }

        private IConfidentialClientApplication CreateApplication(bool disableInternalCache = false)
        {
            var builder = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithClientSecret("synthetic-benchmark-credential")
                .WithAuthority($"https://login.microsoftonline.com/{s_tenants[0]}")
                .WithInstanceDiscovery(false)
                .WithLegacyCacheCompatibility(false)
                .WithHttpClientFactory(_endpoint);
            if (disableInternalCache)
            {
                builder.WithCacheOptions(CacheOptions.DisableInternalCacheOptions);
            }
            return builder.Build();
        }

        private void CreateFixtures()
        {
            var seed = new TokenCacheSnapshotBenchmarks { TokensPerPartition = TokensPerPartition };
            var cache = ConfidentialClientApplicationBuilder.Create(ClientId).Build().AppTokenCache;
            var serializer = (ITokenCacheSerializer)cache;
            var provider = (ITokenCacheSnapshotProvider)cache;
            foreach (string tenant in s_tenants)
            {
                string key = CacheKeyFactory.GetAppTokenCacheItemKey(ClientId, tenant, "");
                byte[] bytes = seed.CreatePartition(tenant);
                _warmJson.Add(key, bytes);
                serializer.DeserializeMsalV3(bytes, true);
                _warmSnapshots.Add(key, provider.CreateSnapshot());

                JsonNode expired = JsonNode.Parse(bytes);
                expired["AccessToken"]["0"]["expires_on"] = "0";
                expired["AccessToken"]["0"]["extended_expires_on"] = "0";
                byte[] expiredBytes = Encoding.UTF8.GetBytes(expired.ToJsonString());
                _expiredJson.Add(key, expiredBytes);
                serializer.DeserializeMsalV3(expiredBytes, true);
                _expiredSnapshots.Add(key, provider.CreateSnapshot());

                foreach (JsonNode token in JsonNode.Parse(bytes)["AccessToken"].AsObject().Select(pair => pair.Value))
                {
                    string scope = token["target"].GetValue<string>();
                    DateTimeOffset expiry = DateTimeOffset.FromUnixTimeSeconds(long.Parse(
                        token["expires_on"].GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
                    _warmTokens.Add((tenant, scope), CreateResult(tenant, scope, expiry));
                    _expiredTokens.Add((tenant, scope), CreateResult(
                        tenant, scope, string.Equals(scope, _hitScopes[0], StringComparison.Ordinal) ? DateTimeOffset.UnixEpoch : expiry));
                }
            }
        }

        private static AuthenticationResult CreateResult(string tenant, string scope, DateTimeOffset expiry)
        {
            return new AuthenticationResult(
                s_cachedToken, false, null, expiry, expiry, tenant, null, null, new[] { scope }, Guid.Empty);
        }

        private void ResetWarmCache()
        {
            ResetStores(_warmJson, _warmSnapshots, _warmTokens);
        }

        private void ResetStores(
            Dictionary<string, byte[]> json,
            Dictionary<string, TokenCacheSnapshot> snapshots,
            Dictionary<(string Tenant, string Scope), AuthenticationResult> tokens)
        {
            _jsonPartitions.Clear();
            _snapshotPartitions.Clear();
            _externalTokens.Clear();
            foreach (var pair in json)
            {
                _jsonPartitions[pair.Key] = pair.Value;
            }
            foreach (var pair in snapshots)
            {
                _snapshotPartitions[pair.Key] = pair.Value;
            }
            foreach (var pair in tokens)
            {
                _externalTokens[pair.Key] = pair.Value;
            }
            _next = 0;
        }

        private async Task ValidateStrategiesAsync()
        {
            ResetWarmCache();
            await ValidateOperationAsync(JsonWarmHit, _hitScopes, false, false).ConfigureAwait(false);
            await ValidateOperationAsync(SnapshotWarmHit, _hitScopes, false, false).ConfigureAwait(false);
            await ValidateOperationAsync(ExternalWarmHit, _hitScopes, false, true).ConfigureAwait(false);

            ResetCacheMiss();
            await ValidateOperationAsync(JsonCacheMiss, _missScopes, true, false).ConfigureAwait(false);
            await ValidateOperationAsync(SnapshotCacheMiss, _missScopes, true, false).ConfigureAwait(false);
            await ValidateOperationAsync(ExternalCacheMiss, _missScopes, true, true).ConfigureAwait(false);

            ResetExpiredCache();
            await ValidateOperationAsync(JsonExpiredRefresh, _hitScopes, true, false).ConfigureAwait(false);
            await ValidateOperationAsync(SnapshotExpiredRefresh, _hitScopes, true, false).ConfigureAwait(false);
            await ValidateOperationAsync(ExternalExpiredRefresh, _hitScopes, true, true).ConfigureAwait(false);
        }

        private async Task ValidateOperationAsync(
            Func<Task<AuthenticationResult>> operation, string[] scopes, bool expectNetwork, bool external)
        {
            int requestsBefore = _endpoint.RequestCount;
            int msalCallsBefore = _externalMsalCalls;
            int writesBefore = _jsonWrites + _snapshotWrites;
            _next = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int tenant = 0; tenant < s_tenants.Length; tenant++)
                {
                    AuthenticationResult result = await operation().ConfigureAwait(false);
                    string expectedToken = expectNetwork ? s_refreshedToken : s_cachedToken;
                    if (!string.Equals(result.AccessToken, expectedToken, StringComparison.Ordinal) ||
                        !string.Equals(result.TenantId, s_tenants[tenant], StringComparison.Ordinal) ||
                        !result.Scopes.SequenceEqual(scopes) ||
                        result.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(5))
                    {
                        throw new InvalidOperationException("Cache strategy benchmark returned an unexpected token.");
                    }
                    int expectedRequests = expectNetwork ? (pass == 0 ? tenant + 1 : s_tenants.Length) : 0;
                    if (_endpoint.RequestCount - requestsBefore != expectedRequests ||
                        _externalMsalCalls - msalCallsBefore != (external ? expectedRequests : 0) ||
                        _jsonWrites + _snapshotWrites - writesBefore != (external ? 0 : expectedRequests))
                    {
                        throw new InvalidOperationException("Cache strategy benchmark did not preserve the expected hit, network, and persistence behavior.");
                    }
                }
            }
        }

        private sealed class TokenEndpoint : HttpMessageHandler, IMsalHttpClientFactory
        {
            private readonly HttpClient _client;
            private readonly string _response = JsonSerializer.Serialize(new
            {
                access_token = s_refreshedToken,
                token_type = "Bearer",
                expires_in = 3600
            });

            public TokenEndpoint()
            {
                _client = new HttpClient(this, disposeHandler: false);
            }

            public int RequestCount { get; private set; }

            public HttpClient GetHttpClient() => _client;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request.Method != HttpMethod.Post ||
                    !string.Equals(request.RequestUri.Host, "login.microsoftonline.com", StringComparison.Ordinal) ||
                    !s_tenants.Any(tenant => string.Equals(
                        request.RequestUri.AbsolutePath, $"/{tenant}/oauth2/v2.0/token", StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException("Cache strategy benchmarks must only call the mocked token endpoint.");
                }
                RequestCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_response, Encoding.UTF8, "application/json")
                });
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

        public sealed class StrategyConfig : ManualConfig
        {
            public StrategyConfig()
            {
                AddExporter(new TokenCacheStrategyExporter(), JsonExporter.Full);
            }
        }
    }
}
