// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.PlatformsCommon.Interfaces;

namespace Microsoft.Identity.Client.Cache.AppTokens
{
    /// <summary>
    /// Bounded in-memory store of app tokens (L1) with an optional distributed store (L2).
    /// Cache hits take no locks. Concurrent requests for the same key share one in-flight acquisition or refresh.
    /// </summary>
    internal sealed class AppTokenStore
    {
        internal const string DistributedKeyPrefix = "msal.app_token.v1.";

        /// <summary>Delay before retrying a failed proactive refresh; the cached token is served meanwhile.</summary>
        internal static readonly TimeSpan RefreshRetryDelay = TimeSpan.FromSeconds(30);

        // Approximate retained size of an entry, excluding strings: the access token item, its scope set,
        // the dictionary node and the key. Calibrate with the S2S cache memory benchmark.
        private const long EntryOverheadBytes = 1200;

        private readonly ConcurrentDictionary<AppTokenKey, AppTokenEntry> _entries = new ConcurrentDictionary<AppTokenKey, AppTokenEntry>();
        private readonly ConcurrentDictionary<AppTokenKey, Task<AppTokenEntry>> _inFlight = new ConcurrentDictionary<AppTokenKey, Task<AppTokenEntry>>();
        private readonly object _randomLock = new object();
        private readonly Random _random = new Random();
        private long _estimatedBytes;
        private int _evicting;

        internal AppTokenStore(AppTokenStoreOptions options)
        {
            SizeLimitInBytes = options.SizeLimitInBytes;
            DistributedStore = options.DistributedStore;
        }

        internal long SizeLimitInBytes { get; }

        internal IAppTokenDistributedStore DistributedStore { get; }

        internal int Count => _entries.Count;

        internal long EstimatedSizeInBytes => Interlocked.Read(ref _estimatedBytes);

        internal static long UtcNowTicks => DateTime.UtcNow.Ticks;

        internal bool TryGet(in AppTokenKey key, out AppTokenEntry entry)
        {
            if (_entries.TryGetValue(key, out entry))
            {
                entry.Touch();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Creates an entry for this application instance. The refresh jitter is sampled once per entry so that, under
        /// load, the refresh point does not drift to the earliest jitter value, and instances sharing an L2 refresh at
        /// different times. The jitter is at most 5 minutes and at most half of the time between caching and refresh_on.
        /// </summary>
        internal AppTokenEntry CreateEntry(MsalAccessTokenCacheItem item)
        {
            long refreshAtTicks = long.MaxValue;
            if (item.RefreshOn.HasValue)
            {
                long refreshOnTicks = item.RefreshOn.Value.UtcTicks;
                long halfWindowTicks = Math.Max(0, (refreshOnTicks - item.CachedAt.UtcTicks) / 2);
                long maxJitterTicks = Math.Min(TimeSpan.FromSeconds(Constants.DefaultJitterRangeInSeconds).Ticks, halfWindowTicks);
                refreshAtTicks = refreshOnTicks + NextJitterTicks(maxJitterTicks);
            }

            long estimatedSize = EntryOverheadBytes +
                (2L * ((item.Secret?.Length ?? 0) + (item.ScopeString?.Length ?? 0) + (item.CacheKey?.Length ?? 0)));

            return new AppTokenEntry(item, refreshAtTicks, estimatedSize);
        }

        /// <summary>
        /// Whether <paramref name="candidate"/> was issued no earlier than <paramref name="current"/>. Compared in whole
        /// seconds, because tokens read from the distributed store carry second-precision timestamps.
        /// </summary>
        internal static bool IsSameAgeOrNewer(MsalAccessTokenCacheItem candidate, MsalAccessTokenCacheItem current) =>
            candidate.CachedAt.ToUnixTimeSeconds() >= current.CachedAt.ToUnixTimeSeconds();

        internal static bool IsSameToken(MsalAccessTokenCacheItem first, MsalAccessTokenCacheItem second) =>
            string.Equals(first.Secret, second.Secret, StringComparison.Ordinal);

        /// <summary>
        /// Adds or replaces the entry for a key, unless the stored token is newer. An entry for the same token is kept,
        /// so that its refresh point and retry state are preserved.
        /// </summary>
        internal void Set(in AppTokenKey key, AppTokenEntry entry)
        {
            while (true)
            {
                if (_entries.TryGetValue(key, out AppTokenEntry existing))
                {
                    if (IsSameToken(existing.Item, entry.Item) || !IsSameAgeOrNewer(entry.Item, existing.Item))
                    {
                        return;
                    }

                    if (_entries.TryUpdate(key, entry, existing))
                    {
                        Interlocked.Add(ref _estimatedBytes, entry.EstimatedSize - existing.EstimatedSize);
                        break;
                    }
                }
                else if (_entries.TryAdd(key, entry))
                {
                    Interlocked.Add(ref _estimatedBytes, entry.EstimatedSize);
                    break;
                }
            }

            EvictIfNeeded();
        }

        /// <summary>
        /// Registers <paramref name="flight"/> as the in-flight acquisition for a key. Returns false, with the flight already
        /// registered in <paramref name="current"/>, when another caller owns the key.
        /// </summary>
        internal bool TryAddFlight(in AppTokenKey key, Task<AppTokenEntry> flight, out Task<AppTokenEntry> current)
        {
            current = _inFlight.GetOrAdd(key, _ => flight);
            return current == flight;
        }

        internal void RemoveFlight(in AppTokenKey key, Task<AppTokenEntry> flight) =>
            ((ICollection<KeyValuePair<AppTokenKey, Task<AppTokenEntry>>>)_inFlight).Remove(
                new KeyValuePair<AppTokenKey, Task<AppTokenEntry>>(key, flight));

        internal async Task<AppTokenEntry> ReadDistributedAsync(
            AppTokenKey key,
            ICryptographyManager cryptographyManager,
            ILoggerAdapter logger,
            CancellationToken cancellationToken)
        {
            if (DistributedStore is null)
            {
                return null;
            }

            try
            {
                byte[] bytes = await DistributedStore.GetAsync(GetDistributedKey(key, cryptographyManager), cancellationToken)
                    .ConfigureAwait(false);
                if (bytes is null || bytes.Length == 0)
                {
                    return null;
                }

                MsalAccessTokenCacheItem item = MsalAccessTokenCacheItem.FromJsonString(Encoding.UTF8.GetString(bytes));
                if (!string.Equals(item.ClientId, key.ClientId, StringComparison.Ordinal))
                {
                    logger.Warning("[AppTokenStore] Ignoring a distributed store entry issued to a different client.");
                    return null;
                }

                return CreateEntry(item);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Warning($"[AppTokenStore] Reading the distributed store failed with {ex.GetType().Name}; treating it as a miss.");
                return null;
            }
        }

        internal async Task WriteDistributedAsync(
            AppTokenKey key,
            MsalAccessTokenCacheItem item,
            ICryptographyManager cryptographyManager,
            ILoggerAdapter logger,
            CancellationToken cancellationToken)
        {
            if (DistributedStore is null)
            {
                return;
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(item.ToJsonString());
                await DistributedStore.SetAsync(GetDistributedKey(key, cryptographyManager), bytes, item.ExpiresOn, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Warning($"[AppTokenStore] Writing the distributed store failed with {ex.GetType().Name}; the token stays in memory only.");
            }
        }

        internal static string GetDistributedKey(AppTokenKey key, ICryptographyManager cryptographyManager) =>
            DistributedKeyPrefix + cryptographyManager.CreateBase64UrlEncodedSha256Hash(key.ToCanonicalString());

        private long NextJitterTicks(long maxJitterTicks)
        {
            if (maxJitterTicks <= 0)
            {
                return 0;
            }

            double sample;
            lock (_randomLock)
            {
                sample = _random.NextDouble();
            }

            return (long)(((2 * sample) - 1) * maxJitterTicks);
        }

        /// <summary>
        /// When over the size limit, removes unusable entries and then the least recently used ones until the store is at
        /// 90% of the limit. Only one thread evicts at a time; others continue without waiting.
        /// </summary>
        private void EvictIfNeeded()
        {
            if (Interlocked.Read(ref _estimatedBytes) <= SizeLimitInBytes ||
                Interlocked.CompareExchange(ref _evicting, 1, 0) != 0)
            {
                return;
            }

            try
            {
                long targetBytes = SizeLimitInBytes - (SizeLimitInBytes / 10);
                long nowTicks = UtcNowTicks;
                KeyValuePair<AppTokenKey, AppTokenEntry>[] snapshot = _entries.ToArray();

                foreach (KeyValuePair<AppTokenKey, AppTokenEntry> pair in snapshot)
                {
                    if (!pair.Value.IsUsable(nowTicks))
                    {
                        TryRemove(pair);
                    }
                }

                if (Interlocked.Read(ref _estimatedBytes) <= targetBytes)
                {
                    return;
                }

                foreach (KeyValuePair<AppTokenKey, AppTokenEntry> pair in snapshot
                    .Where(p => p.Value.IsUsable(nowTicks))
                    .OrderBy(p => p.Value.LastAccessTimestamp))
                {
                    if (Interlocked.Read(ref _estimatedBytes) <= targetBytes)
                    {
                        break;
                    }

                    TryRemove(pair);
                }
            }
            finally
            {
                Volatile.Write(ref _evicting, 0);
            }
        }

        private void TryRemove(KeyValuePair<AppTokenKey, AppTokenEntry> pair)
        {
            if (((ICollection<KeyValuePair<AppTokenKey, AppTokenEntry>>)_entries).Remove(pair))
            {
                Interlocked.Add(ref _estimatedBytes, -pair.Value.EstimatedSize);
            }
        }
    }
}
