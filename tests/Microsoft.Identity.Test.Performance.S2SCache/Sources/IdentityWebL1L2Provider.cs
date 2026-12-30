// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if USE_IDENTITY_WEB
using System;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.Performance.S2SCache.Harness;
using Microsoft.Identity.Web.TokenCacheProviders.Distributed;

namespace Microsoft.Identity.Test.Performance.S2SCache.Sources
{
    internal sealed class IdentityWebL1L2Provider : IDisposable
    {
        private readonly MsalDistributedTokenCacheAdapter _adapter;
        private readonly bool _ownsDistributedCache;

        public IdentityWebL1L2Provider(TimeSpan l2Latency, FakeDistributedCache distributedCache = null)
        {
            DistributedCache = distributedCache ?? new FakeDistributedCache(l2Latency);
            _ownsDistributedCache = distributedCache is null;
            var options = new MsalDistributedTokenCacheAdapterOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1),
                L1CacheOptions = new MemoryCacheOptions { SizeLimit = 500 * 1024 * 1024 },
            };
            _adapter = new MsalDistributedTokenCacheAdapter(
                DistributedCache,
                Microsoft.Extensions.Options.Options.Create(options),
                NullLogger<MsalDistributedTokenCacheAdapter>.Instance);
        }

        public FakeDistributedCache DistributedCache { get; }

        public void Attach(ITokenCache tokenCache) => _adapter.Initialize(tokenCache);

        public void Dispose()
        {
            if (_ownsDistributedCache)
            {
                DistributedCache.Dispose();
            }
        }
    }
}
#endif
