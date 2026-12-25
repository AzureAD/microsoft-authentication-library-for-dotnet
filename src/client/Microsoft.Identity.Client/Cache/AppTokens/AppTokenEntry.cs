// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Threading;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Internal;

namespace Microsoft.Identity.Client.Cache.AppTokens
{
    /// <summary>
    /// One cached app token. Immutable except for access tracking and refresh back-off.
    /// </summary>
    internal sealed class AppTokenEntry
    {
        private long _lastAccessTimestamp;
        private long _refreshNotBeforeTicks;

        internal AppTokenEntry(MsalAccessTokenCacheItem item, long refreshAtTicks, long estimatedSize)
        {
            Item = item;
            UsableUntilTicks = (item.ExpiresOn - Constants.AccessTokenExpirationBuffer).UtcTicks;
            RefreshAtTicks = refreshAtTicks;
            EstimatedSize = estimatedSize;
            _lastAccessTimestamp = Stopwatch.GetTimestamp();
        }

        internal MsalAccessTokenCacheItem Item { get; }

        /// <summary>UTC ticks after which the token is no longer served, matching MSAL's 5-minute expiration buffer.</summary>
        internal long UsableUntilTicks { get; }

        /// <summary>UTC ticks of this instance's proactive refresh point (refresh_on plus a jitter sampled once), or MaxValue.</summary>
        internal long RefreshAtTicks { get; }

        internal long EstimatedSize { get; }

        internal long LastAccessTimestamp => Volatile.Read(ref _lastAccessTimestamp);

        internal bool IsUsable(long nowTicks) => nowTicks < UsableUntilTicks;

        internal bool IsRefreshDue(long nowTicks) =>
            nowTicks >= RefreshAtTicks && nowTicks >= Volatile.Read(ref _refreshNotBeforeTicks);

        /// <summary>
        /// Records a hit for least-recently-used eviction. Writes at most about once a second per entry to avoid
        /// contention on hot entries.
        /// </summary>
        internal void Touch()
        {
            long now = Stopwatch.GetTimestamp();
            if (now - Volatile.Read(ref _lastAccessTimestamp) > Stopwatch.Frequency)
            {
                Volatile.Write(ref _lastAccessTimestamp, now);
            }
        }

        /// <summary>
        /// Postpones the next proactive refresh attempt, for example after the token endpoint failed.
        /// </summary>
        internal void DeferRefreshUntil(long utcTicks) => Volatile.Write(ref _refreshNotBeforeTicks, utcTicks);
    }
}
