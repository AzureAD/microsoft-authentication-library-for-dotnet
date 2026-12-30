// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    internal sealed class FakeDistributedCache : IDistributedCache, IDisposable
    {
        private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
        private readonly TimeSpan _latency;
        private long _reads;
        private long _writes;
        private long _refreshes;

        public FakeDistributedCache(TimeSpan latency)
        {
            _latency = latency;
        }

        public int Count => _entries.Count;
        public long Reads => Interlocked.Read(ref _reads);
        public long Writes => Interlocked.Read(ref _writes);
        public long Refreshes => Interlocked.Read(ref _refreshes);
        public long StoredBytes => _entries.Values.Sum(e => (long)e.Value.Length);

        public byte[] Get(string key) => GetAsync(key).GetAwaiter().GetResult();

        public async Task<byte[]> GetAsync(string key, CancellationToken token = default)
        {
            await DelayAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref _reads);
            if (!_entries.TryGetValue(key, out CacheEntry entry) || entry.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                _entries.TryRemove(key, out _);
                return null;
            }

            return entry.Value.ToArray();
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
            SetAsync(key, value, options).GetAwaiter().GetResult();

        public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            await DelayAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref _writes);
            DateTimeOffset? expiresAt = options.AbsoluteExpiration
                ?? (options.AbsoluteExpirationRelativeToNow.HasValue
                    ? DateTimeOffset.UtcNow + options.AbsoluteExpirationRelativeToNow.Value
                    : null);
            _entries[key] = new CacheEntry(value.ToArray(), expiresAt ?? DateTimeOffset.MaxValue);
        }

        public void Refresh(string key) => RefreshAsync(key).GetAwaiter().GetResult();

        public async Task RefreshAsync(string key, CancellationToken token = default)
        {
            await DelayAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref _refreshes);
        }

        public void Remove(string key) => RemoveAsync(key).GetAwaiter().GetResult();

        public async Task RemoveAsync(string key, CancellationToken token = default)
        {
            await DelayAsync(token).ConfigureAwait(false);
            _entries.TryRemove(key, out _);
        }

        public void Dispose() => _entries.Clear();

        private Task DelayAsync(CancellationToken token) =>
            _latency > TimeSpan.Zero ? Task.Delay(_latency, token) : Task.CompletedTask;

        private readonly record struct CacheEntry(byte[] Value, DateTimeOffset ExpiresAt);
    }
}
