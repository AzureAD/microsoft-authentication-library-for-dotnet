// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.Performance.S2SCache.Harness;
using Microsoft.IdentityModel.Abstractions;

namespace Microsoft.Identity.Test.Performance.S2SCache.Sources
{
    /// <summary>How app tokens are cached.</summary>
    /// <remarks>
    /// The two partitioned modes share one minimal provider and differ only in what each partition stores. They model the
    /// shape of consumer token caches, not any specific implementation: they add no consumer logging, metrics, sizing or L2,
    /// so real consumer caches cost at least this much.
    /// </remarks>
    public enum CacheMode
    {
        /// <summary>MSAL's default in-memory app token cache, no serialization callbacks (best case for MSAL today).</summary>
        MsalInMemory,

        /// <summary>
        /// Partitioned L1 provider storing an MSAL snapshot (ITokenCacheSnapshotProvider) per SuggestedCacheKey. Models a
        /// consumer cache with snapshots enabled; Identity.Web does not use snapshots today.
        /// </summary>
        MsalSnapshotsOn,

        /// <summary>
        /// Partitioned L1 provider storing SerializeMsalV3 JSON per SuggestedCacheKey, clearing MSAL's working cache on a
        /// miss. Closest to Identity.Web's in-memory token cache provider; no L2 (distributed cache) reads or writes.
        /// </summary>
        MsalSnapshotsOff,

        /// <summary>One MemoryCache entry per token outside MSAL, single-flight on misses; MSAL only fetches tokens.</summary>
        ExternalCache,

#if USE_IDENTITY_WEB
        /// <summary>Identity.Web's distributed adapter with an in-process fake L2 and its real MemoryCache L1.</summary>
        IdentityWebL1L2,
#endif

#if MSAL_APP_TOKEN_STORE
        /// <summary>MSAL's experimental app token store (WithAppTokenStore), in memory only.</summary>
        MsalAppTokenStore,

        /// <summary>MSAL's experimental app token store with the in-process fake L2 as its distributed store.</summary>
        MsalAppTokenStoreL2,
#endif
    }

    internal interface ITokenSource : IDisposable
    {
        /// <param name="tenant">Tenant to request, or null for the application's home tenant (no WithTenantId).</param>
        /// <param name="audience">Index into <see cref="Audiences"/>.</param>
        ValueTask<string> GetTokenAsync(string tenant, int audience, CancellationToken cancellationToken);

        /// <summary>Entries in the cache layer outside MSAL, or -1 when MSAL owns the cache.</summary>
        int CacheEntries { get; }

        long L2Reads { get; }
        long L2Writes { get; }
        long L2Refreshes { get; }
        long L2StoredBytes { get; }
    }

    internal static class TokenSourceFactory
    {
        public static ITokenSource Create(
            CacheMode mode,
            FakeEsts ests,
            double l2LatencyMs = 0,
            FakeDistributedCache sharedL2 = null) => mode switch
            {
                CacheMode.MsalInMemory => new MsalTokenSource(CreateApp(ests, disableInternalCache: false), l1: null),
                CacheMode.MsalSnapshotsOn => new MsalTokenSource(CreateApp(ests, disableInternalCache: false), new PartitionedL1Provider(useSnapshots: true)),
                CacheMode.MsalSnapshotsOff => new MsalTokenSource(CreateApp(ests, disableInternalCache: false), new PartitionedL1Provider(useSnapshots: false)),
                CacheMode.ExternalCache => new ExternalCacheTokenSource(CreateApp(ests, disableInternalCache: true)),
#if USE_IDENTITY_WEB
            CacheMode.IdentityWebL1L2 => CreateIdentityWebSource(ests, l2LatencyMs, sharedL2),
#endif
#if MSAL_APP_TOKEN_STORE
                CacheMode.MsalAppTokenStore => new AppTokenStoreTokenSource(ests, l2: null),
                CacheMode.MsalAppTokenStoreL2 => new AppTokenStoreTokenSource(ests, sharedL2 ?? new FakeDistributedCache(TimeSpan.FromMilliseconds(l2LatencyMs))),
#endif
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };

        /// <summary>Whether instances of this mode can share a distributed cache.</summary>
        public static bool HasL2(CacheMode mode) =>
#if USE_IDENTITY_WEB
            mode == CacheMode.IdentityWebL1L2 ||
#endif
#if MSAL_APP_TOKEN_STORE
            mode == CacheMode.MsalAppTokenStoreL2 ||
#endif
            false;

#if USE_IDENTITY_WEB
        private static ITokenSource CreateIdentityWebSource(FakeEsts ests, double l2LatencyMs, FakeDistributedCache sharedL2)
        {
            var provider = new IdentityWebL1L2Provider(TimeSpan.FromMilliseconds(l2LatencyMs), sharedL2);
            return new MsalTokenSource(CreateApp(ests, disableInternalCache: false), provider);
        }
#endif

        private static IConfidentialClientApplication CreateApp(FakeEsts ests, bool disableInternalCache)
        {
            return CreateBuilder(ests, disableInternalCache).Build();
        }

        internal static ConfidentialClientApplicationBuilder CreateBuilder(FakeEsts ests, bool disableInternalCache)
        {
            var builder = ConfidentialClientApplicationBuilder.Create(BenchConstants.FakeClientId)
                .WithAuthority(BenchConstants.AuthorityHost + BenchConstants.HomeTenant)
                .WithClientSecret(BenchConstants.FakeClientSecret)
                .WithHttpClientFactory(ests)
                .WithLegacyCacheCompatibility(false)
                .WithLogging(new WarningIdentityLogger(), enablePiiLogging: false);

            if (disableInternalCache)
            {
                builder = builder.WithCacheOptions(CacheOptions.DisableInternalCacheOptions);
            }

            return builder;
        }
    }

    /// <summary>
    /// Mirrors Identity.Web's ILogger adapter with the minimum level set to Warning. The adapter maps LogAlways to Trace,
    /// so only Critical, Error and Warning are enabled. Entries are counted and discarded.
    /// </summary>
    internal sealed class WarningIdentityLogger : IIdentityLogger
    {
        private const int MessagePrefixLength = 120;
        private static readonly ConcurrentDictionary<string, long> s_messages = new(StringComparer.Ordinal);
        private static long s_entries;

        public static long Entries => Interlocked.Read(ref s_entries);

        public static IEnumerable<KeyValuePair<string, long>> TopMessages(int count) =>
            s_messages.OrderByDescending(m => m.Value).Take(count);

        public bool IsEnabled(EventLogLevel eventLogLevel) =>
            eventLogLevel is EventLogLevel.Critical or EventLogLevel.Error or EventLogLevel.Warning;

        public void Log(LogEntry entry)
        {
            Interlocked.Increment(ref s_entries);
            string message = entry.Message ?? string.Empty;
            int start = message.IndexOf(']', StringComparison.Ordinal) + 1;
            string key = entry.EventLogLevel + ": " + message.Substring(start, Math.Min(MessagePrefixLength, message.Length - start)).Trim();
            s_messages.AddOrUpdate(key, 1, static (_, count) => count + 1);
        }
    }

    internal sealed class MsalTokenSource : ITokenSource
    {
        private readonly IConfidentialClientApplication _app;
        private readonly PartitionedL1Provider _l1;
#if USE_IDENTITY_WEB
        private readonly IdentityWebL1L2Provider _identityWeb;
#endif

        public MsalTokenSource(IConfidentialClientApplication app, PartitionedL1Provider l1)
        {
            _app = app;
            _l1 = l1;
            _l1?.Attach(app.AppTokenCache);
        }

#if USE_IDENTITY_WEB
        public MsalTokenSource(IConfidentialClientApplication app, IdentityWebL1L2Provider identityWeb)
        {
            _app = app;
            _identityWeb = identityWeb;
            _identityWeb.Attach(app.AppTokenCache);
        }
#endif

#if USE_IDENTITY_WEB
        public int CacheEntries => _l1?.Count ?? _identityWeb?.DistributedCache.Count ?? -1;
#else
        public int CacheEntries => _l1?.Count ?? -1;
#endif

#if USE_IDENTITY_WEB
        public long L2Reads => _identityWeb?.DistributedCache.Reads ?? 0;
        public long L2Writes => _identityWeb?.DistributedCache.Writes ?? 0;
        public long L2Refreshes => _identityWeb?.DistributedCache.Refreshes ?? 0;
        public long L2StoredBytes => _identityWeb?.DistributedCache.StoredBytes ?? 0;
#else
        public long L2Reads => 0;
        public long L2Writes => 0;
        public long L2Refreshes => 0;
        public long L2StoredBytes => 0;
#endif

        public async ValueTask<string> GetTokenAsync(string tenant, int audience, CancellationToken cancellationToken)
        {
            var builder = _app.AcquireTokenForClient(Audiences.Scopes[audience]);
            if (tenant != null)
            {
                builder = builder.WithTenantId(tenant);
            }

            AuthenticationResult result = await builder.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return result.AccessToken;
        }

        public void Dispose()
        {
            _l1?.Dispose();
#if USE_IDENTITY_WEB
            _identityWeb?.Dispose();
#endif
        }
    }

    /// <summary>
    /// Minimal partitioned in-memory L1 token cache provider (no L2): one MemoryCache entry per SuggestedCacheKey. Before
    /// every access it replaces MSAL's working cache with the stored partition (clearing on a miss, as Identity.Web does),
    /// and after a write it stores the partition again.
    /// </summary>
    internal sealed class PartitionedL1Provider : IDisposable
    {
        private readonly MemoryCache _l1 = new(new MemoryCacheOptions { SizeLimit = BenchConstants.CacheSizeLimit });
        private readonly bool _useSnapshots;

        public PartitionedL1Provider(bool useSnapshots)
        {
            _useSnapshots = useSnapshots;
        }

        public int Count => _l1.Count;

        public void Attach(ITokenCache cache)
        {
            cache.SetBeforeAccessAsync(OnBeforeAccessAsync);
            cache.SetAfterAccessAsync(OnAfterAccessAsync);
        }

        public void Dispose() => _l1.Dispose();

        private Task OnBeforeAccessAsync(TokenCacheNotificationArgs args)
        {
            _l1.TryGetValue(args.SuggestedCacheKey, out object stored);
            if (_useSnapshots)
            {
                ((ITokenCacheSnapshotProvider)args.TokenCache).RestoreSnapshot(stored as TokenCacheSnapshot);
            }
            else
            {
                args.TokenCache.DeserializeMsalV3(stored as byte[], shouldClearExistingCache: true);
            }

            return Task.CompletedTask;
        }

        private Task OnAfterAccessAsync(TokenCacheNotificationArgs args)
        {
            if (!args.HasStateChanged)
            {
                return Task.CompletedTask;
            }

            if (!args.HasTokens)
            {
                _l1.Remove(args.SuggestedCacheKey);
                return Task.CompletedTask;
            }

            object value = _useSnapshots
                ? ((ITokenCacheSnapshotProvider)args.TokenCache).CreateSnapshot()
                : args.TokenCache.SerializeMsalV3();
            var options = new MemoryCacheEntryOptions { Size = 1 };
            if (args.SuggestedCacheExpiry.HasValue)
            {
                options.AbsoluteExpiration = args.SuggestedCacheExpiry.Value;
            }

            _l1.Set(args.SuggestedCacheKey, value, options);
            return Task.CompletedTask;
        }
    }

#if MSAL_APP_TOKEN_STORE
    /// <summary>MSAL's experimental app token store, optionally with the fake L2 as its distributed store.</summary>
    internal sealed class AppTokenStoreTokenSource : ITokenSource
    {
        // Large enough to hold as many tokens as the other modes' entry limit (BenchConstants.CacheSizeLimit).
        private const long SizeLimitInBytes = BenchConstants.CacheSizeLimit * 8L * 1024;

        private readonly IConfidentialClientApplication _app;
        private readonly FakeDistributedCache _l2;

        public AppTokenStoreTokenSource(FakeEsts ests, FakeDistributedCache l2)
        {
            _l2 = l2;
            var options = new AppTokenStoreOptions
            {
                SizeLimitInBytes = SizeLimitInBytes,
                DistributedStore = l2 is null ? null : new DistributedCacheAppTokenStore(l2),
            };
            _app = TokenSourceFactory.CreateBuilder(ests, disableInternalCache: false)
                .WithExperimentalFeatures()
                .WithAppTokenStore(options)
                .Build();
        }

        public int CacheEntries => -1;
        public long L2Reads => _l2?.Reads ?? 0;
        public long L2Writes => _l2?.Writes ?? 0;
        public long L2Refreshes => _l2?.Refreshes ?? 0;
        public long L2StoredBytes => _l2?.StoredBytes ?? 0;

        public async ValueTask<string> GetTokenAsync(string tenant, int audience, CancellationToken cancellationToken)
        {
            var builder = _app.AcquireTokenForClient(Audiences.Scopes[audience]);
            if (tenant != null)
            {
                builder = builder.WithTenantId(tenant);
            }

            AuthenticationResult result = await builder.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return result.AccessToken;
        }

        public void Dispose()
        {
        }

        private sealed class DistributedCacheAppTokenStore : IAppTokenDistributedStore
        {
            private readonly IDistributedCache _cache;

            public DistributedCacheAppTokenStore(IDistributedCache cache)
            {
                _cache = cache;
            }

            public Task<byte[]> GetAsync(string key, CancellationToken cancellationToken) => _cache.GetAsync(key, cancellationToken);

            public Task SetAsync(string key, byte[] value, DateTimeOffset absoluteExpiration, CancellationToken cancellationToken) =>
                _cache.SetAsync(key, value, new DistributedCacheEntryOptions { AbsoluteExpiration = absoluteExpiration }, cancellationToken);
        }
    }
#endif
    /// <summary>
    /// Token cache outside MSAL: one MemoryCache entry per (tenant, audience), served until half of the token lifetime has
    /// elapsed; concurrent misses for the same key share one MSAL call. MSAL's internal cache is disabled.
    /// </summary>
    internal sealed class ExternalCacheTokenSource : ITokenSource
    {
        private readonly IConfidentialClientApplication _app;
        private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = BenchConstants.CacheSizeLimit });
        private readonly ConcurrentDictionary<TokenKey, Lazy<Task<CachedToken>>> _inflight = new();

        public ExternalCacheTokenSource(IConfidentialClientApplication app)
        {
            _app = app;
        }

        public int CacheEntries => _cache.Count;
        public long L2Reads => 0;
        public long L2Writes => 0;
        public long L2Refreshes => 0;
        public long L2StoredBytes => 0;

        public ValueTask<string> GetTokenAsync(string tenant, int audience, CancellationToken cancellationToken)
        {
            var key = new TokenKey(tenant, audience);
            if (TryGetFresh(key, out CachedToken cached))
            {
                return new ValueTask<string>(cached.AccessToken);
            }

            return new ValueTask<string>(AcquireAsync(key));
        }

        public void Dispose() => _cache.Dispose();

        private bool TryGetFresh(TokenKey key, out CachedToken token) =>
            _cache.TryGetValue(key, out token) && DateTimeOffset.UtcNow < token.RefreshAt;

        private async Task<string> AcquireAsync(TokenKey key)
        {
            Lazy<Task<CachedToken>> fetch = _inflight.GetOrAdd(
                key,
                static (k, self) => new Lazy<Task<CachedToken>>(() => self.FetchAsync(k)),
                this);
            try
            {
                CachedToken token = await fetch.Value.ConfigureAwait(false);
                return token.AccessToken;
            }
            finally
            {
                _inflight.TryRemove(new KeyValuePair<TokenKey, Lazy<Task<CachedToken>>>(key, fetch));
            }
        }

        private async Task<CachedToken> FetchAsync(TokenKey key)
        {
            if (TryGetFresh(key, out CachedToken cached))
            {
                return cached;
            }

            var builder = _app.AcquireTokenForClient(Audiences.Scopes[key.Audience]);
            if (key.Tenant != null)
            {
                builder = builder.WithTenantId(key.Tenant);
            }

            AuthenticationResult result = await builder.ExecuteAsync(CancellationToken.None).ConfigureAwait(false);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var token = new CachedToken(result.AccessToken, now + TimeSpan.FromTicks((result.ExpiresOn - now).Ticks / 2));
            _cache.Set(key, token, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = result.ExpiresOn });
            return token;
        }

        private readonly record struct TokenKey(string Tenant, int Audience);

        private sealed record CachedToken(string AccessToken, DateTimeOffset RefreshAt);
    }
}
