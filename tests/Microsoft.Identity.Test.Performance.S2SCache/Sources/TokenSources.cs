// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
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
    }

    /// <summary>Client credential used for the fake token endpoint.</summary>
    public enum CredentialKind
    {
        /// <summary>Self-signed RSA-2048 certificate; MSAL signs a client assertion on every token request.</summary>
        Certificate,

        /// <summary>Client secret; removes assertion signing from the miss path to isolate cache costs.</summary>
        Secret,
    }

    internal interface ITokenSource : IDisposable
    {
        /// <param name="tenant">Tenant to request, or null for the application's home tenant (no WithTenantId).</param>
        /// <param name="audience">Index into <see cref="Audiences"/>.</param>
        ValueTask<string> GetTokenAsync(string tenant, int audience, CancellationToken cancellationToken);

        /// <summary>Entries in the cache layer outside MSAL, or -1 when MSAL owns the cache.</summary>
        int CacheEntries { get; }
    }

    internal static class TokenSourceFactory
    {
        private static readonly Lazy<X509Certificate2> s_certificate = new(CreateCertificate);

        public static ITokenSource Create(CacheMode mode, FakeEsts ests, CredentialKind credential) => mode switch
        {
            CacheMode.MsalInMemory => new MsalTokenSource(CreateApp(ests, credential, disableInternalCache: false), l1: null),
            CacheMode.MsalSnapshotsOn => new MsalTokenSource(CreateApp(ests, credential, disableInternalCache: false), new PartitionedL1Provider(useSnapshots: true)),
            CacheMode.MsalSnapshotsOff => new MsalTokenSource(CreateApp(ests, credential, disableInternalCache: false), new PartitionedL1Provider(useSnapshots: false)),
            CacheMode.ExternalCache => new ExternalCacheTokenSource(CreateApp(ests, credential, disableInternalCache: true)),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };

        private static IConfidentialClientApplication CreateApp(FakeEsts ests, CredentialKind credential, bool disableInternalCache)
        {
            var builder = ConfidentialClientApplicationBuilder.Create(Guid.NewGuid().ToString())
                .WithAuthority(BenchConstants.AuthorityHost + BenchConstants.HomeTenant)
                .WithHttpClientFactory(ests)
                .WithLegacyCacheCompatibility(false)
                .WithLogging(new WarningIdentityLogger(), enablePiiLogging: false);

            builder = credential == CredentialKind.Certificate
                ? builder.WithCertificate(s_certificate.Value)
                : builder.WithClientSecret(BenchConstants.FakeClientCredential);

            if (disableInternalCache)
            {
                builder = builder.WithCacheOptions(CacheOptions.DisableInternalCacheOptions);
            }

            return builder.Build();
        }

        private static X509Certificate2 CreateCertificate()
        {
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=msal-s2s-cache-benchmark", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), password: null, X509KeyStorageFlags.EphemeralKeySet);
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

        public MsalTokenSource(IConfidentialClientApplication app, PartitionedL1Provider l1)
        {
            _app = app;
            _l1 = l1;
            _l1?.Attach(app.AppTokenCache);
        }

        public int CacheEntries => _l1?.Count ?? -1;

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

        public void Dispose() => _l1?.Dispose();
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
