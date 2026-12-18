# App token store prototype: results

The prototype adds an experimental, opt-in cache for `AcquireTokenForClient`:

```csharp
var app = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithClientSecret(secret)
    .WithExperimentalFeatures()
    .WithAppTokenStore(new AppTokenStoreOptions { DistributedStore = myL2 }) // L2 is optional
    .Build();
```

It keeps one entry per token (no partitions, no serialization on hits), bounded by size (10 MiB by default). Concurrent
requests for the same token share one token request. The refresh point is chosen once per token, and the L2 is read
before any token request, including a proactive refresh.

The benchmarks use the same harness and machine as [RESULTS.md](RESULTS.md): an in-process fake token endpoint with
5 ms latency, 16 cores, most scenarios pinned to 4 CPUs, one run per scenario. The store is compared with MSAL's
in-memory cache and a minimal external cache from the same run, and with Identity.Web's L1+L2 cache for the fleet
scenarios.

## Takeaways

1. **App instances sharing an L2 refresh a token once instead of about 7 times each.** With 20 instances under steady
   traffic for 300 s, the store sent 1 token request; Identity.Web sent 141.
2. **Concurrent requests for the same new token send one token request.** MSAL's in-memory cache sent up to 94.
3. **Hits are cheaper than MSAL's in-memory cache: 15–70% more hits per second and about 30% less memory allocated.**
   Hits still run MSAL's request pipeline (6.5 KB and about 6 µs of CPU per hit), so they remain more than 10 times
   slower than a cache outside MSAL.
4. **Hits are not slowed by misses.** With 512 callers and half the requests missing, the store served 68k requests/s
   (MSAL in-memory: 27k); cached-tenant p99 dropped from 0.67 ms to 0.025 ms.
5. **A slow L2 doesn't affect hits.** Hits never read the L2.
6. **Each cached token takes 2.4 KB instead of 3.4 KB.** The store's size estimate is within about 2% of measured
   memory.
7. **Not solved: a synchronized refresh after idle.** When all instances become due at once and then make one request
   each, 16 of 20 still refreshed. Fixing this needs a distributed lease.

## Regression tests

`AppTokenRefreshRegressionTests` runs each scenario against MSAL's app token cache and the store. The token-cache rows
are expected to fail until the bug is fixed there.

| Scenario | App token cache | Store |
|---|---|---|
| 20 concurrent requests for one uncached token | 20 token requests | 1 |
| 20 hits past `refresh_on` | 21 (one refresh per hit) | 2 |
| 40 hits, `refresh_in` 150 s | 11 (refreshes long before `refresh_on`) | 1 |
| Instance B refreshed the token into L2; instance A's token becomes due | 3 (A refreshes again) | 2 (A uses B's token) |
| Expired token kept in L1 by another valid token for the tenant | 4 (L2 never read) | 3 |
| Failed refresh, then 10 more hits | 12 (retried on every hit) | 2 (retried after 30 s) |
| Failed refresh still serves the cached token | passes | passes |

## 1. Cache hits

1 tenant, 3 audiences.

| Cache | Median, 1 caller | Hits/s, 512 callers | Median, 512 callers | p99, 512 callers | CPU per hit, 512 callers | Allocated per hit |
|---|---|---|---|---|---|---|
| MSAL in-memory | 5.3 µs | 352,000 | 6.5 µs | 14 µs | 7.8 µs | 9.2 KB |
| Store | 4.2 µs | 407,000 | 5.1 µs | 19 µs | 6.5 µs | 6.5 KB |
| Store + L2 | 3.9 µs | 472,000 | 4.9 µs | 10 µs | 5.9 µs | 6.5 KB |
| External | 0.1 µs | 6,389,000 | 0.2 µs | < 1 µs | 0.5 µs | 0.03 KB |

The store and store + L2 rows differ only by run-to-run noise; hits don't touch the L2.

## 2. Cache hits while other requests miss

512 callers. Half of the requests are for 10 cached tenants, and half are for new tenants.

| Cache | Requests/s | Cached tenant: median | Cached tenant: p99 | New tenant: median | New tenant: p99 |
|---|---|---|---|---|---|
| MSAL in-memory | 27,300 | 0.037 ms | 0.67 ms | 34.1 ms | 82.8 ms |
| Store | 68,000 | 0.008 ms | 0.025 ms | 7.1 ms | 25.7 ms |
| Store + L2 | 69,000 | 0.007 ms | 0.019 ms | 7.3 ms | 23.9 ms |
| External | 83,700 | < 0.001 ms | 0.001 ms | 7.1 ms | 17.6 ms |

## 3. Many callers asking for the same new token

Token requests per token (ideal: 1), over 16 tokens.

| Cache | 8 callers | 64 callers | 512 callers |
|---|---|---|---|
| MSAL in-memory | 8 | 62 | 94 |
| Store | 1 | 1 | 1 |
| Store + L2 | 1 | 1 | 1 |
| External | 1 | 1 | 1 |

No cache sent a token request for a token that was already cached (the `race` scenario).

## 4. Slow L2

Hits per second with 1 / 8 / 64 callers. The store reads the L2 only on a miss, so its hits don't depend on L2 latency.
Identity.Web, from [RESULTS.md](RESULTS.md) section 5, calls the L2 on every hit.

| L2 latency | Store + L2 | Identity.Web |
|---|---|---|
| 0 ms | 133,000 / 461,000 / 375,000 | 36,300 / 66,400 / 65,100 |
| 15 ms | 207,000 / 472,000 / 462,000 | 65 / 64 / 65 |
| 200 ms | 228,000 / 463,000 / 423,000 | 5 / 5 / 5 |

## 5. App instances refreshing the same token

20 app instances share one L2; each has its own in-memory cache.

| Scenario | Identity.Web: token requests | Store + L2: token requests |
|---|---|---|
| Steady traffic: every instance calls every 100 ms for 300 s; `refresh_in` 330 s | 141 | 1 |
| Synchronized burst: all instances idle until past the refresh time, then one call each | 20 | 16 |

Under steady traffic, MSAL's app token cache picks a new random refresh point on every hit, so each instance refreshes
soon after 30 s from when the token was issued, and it never checks the L2 for a token another instance already
refreshed. The store picks one refresh point per token, between 165 s and 495 s here, and reads the L2 first: the first
instance to reach its refresh point refreshed the token, and the 10 others that reached theirs within the 300 s found
it in L2.

## 6. Memory retained by the cache

20,000 tokens, managed memory after a full garbage collection. The cost per token was the same at 1,000 and 10,000
tokens.

| Cache | Bytes per token | Total |
|---|---|---|
| MSAL in-memory | 3,392 | 64.7 MB |
| Store | 2,416 | 46.1 MB |
| Store + L2 | 2,686 (plus 858 in the fake L2) | 51.2 MB |
| External | 1,328 | 25.3 MB |

## 7. Cache misses under load

Every request is for a new tenant.

| Cache | Requests/s, 512 callers | Median, 512 callers | Requests/s, 2,048 callers | Median, 2,048 callers | Lock contentions, 2,048 callers |
|---|---|---|---|---|---|
| MSAL in-memory | 21,800 | 19.7 ms | 20,000 | 88 ms | 4,330 |
| Store | 39,400 | 7.5 ms | 47,800 | 18 ms | 116 |
| Store + L2 | 38,500 | 8.1 ms | 29,800 | 31 ms | 96 |
| External | 44,000 | 7.4 ms | 42,200 | 23 ms | 50 |

With an L2, each miss also reads and writes the L2 entry as JSON (about 9 KB more allocated per miss).

## Known gaps

- Hits run the whole MSAL request pipeline. Answering hits before the pipeline starts would bring them close to the
  external cache.
- Entries hold a full `MsalAccessTokenCacheItem`. A smaller entry would bring memory close to the external cache.
- A synchronized refresh after idle still costs about one token request per instance (section 5).
- A background refresh that uses the L2 token is still reported as a token request in telemetry.
- Requests that use `WithAppTokenProvider` don't use the store yet.

## Versions

MSAL built from branch `bgavril/s2s-cache-prototype` (`b39b5020f`). Identity.Web used
`Microsoft.Identity.Web.TokenCache` 4.18.0 with MSAL 4.92.0. Results are in `artifacts\full-store`,
`artifacts\fleet-store` and `artifacts\fleet-idweb` when run locally.
