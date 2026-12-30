# S2S token cache benchmarks: results

These benchmarks call `AcquireTokenForClient` against an in-process fake token endpoint with 5 ms of latency, so
nothing goes over the network. Each scenario ran once on a 16-core machine, and most scenarios were pinned to 4 CPUs.
See [README.md](README.md) for how to run them.

## Takeaways

1. **Caches built on MSAL's serialization callbacks handle cache hits one at a time.** Snapshots, JSON and
   Identity.Web serve a roughly fixed number of hits per second regardless of how many callers there are, so latency
   grows with concurrency. Identity.Web serves about 36k hits/s with 1 caller and about 33k with 2,048 callers; at
   512 callers its median latency is 13 ms.
2. **Waiting callers also drive up memory.** At 2,048 callers, Snapshots, JSON and Identity.Web reach 630–670 MB peak
   managed heap and about 750 MB working set. MSAL in-memory and External stay at about 230–260 MB heap and about
   310–340 MB working set. The callback-based caches allocate 18–46 KB per hit, and that garbage builds up while
   callers queue for the lock.
3. **A slow distributed cache (L2) makes every Identity.Web hit wait.** On each hit, Identity.Web calls L2 while
   holding MSAL's cache lock. With 15 ms of L2 latency, the whole process serves 65 hits/s.
4. **Snapshots and JSON sometimes request a token that is already cached.** With snapshots this happens about once
   every 50–150 requests.
5. **Concurrent misses are not merged.** Callers that ask for the same new token each send their own token request,
   and app instances that share one L2 each refresh the same token.
6. **MSAL's own in-memory cache uses about 3.4 KB per token.** That is twice the JSON size and 2.5 times a minimal
   external cache.
7. **The target is a minimal cache outside MSAL, where MSAL only fetches tokens.** Hits take about 0.2 µs, it never
   refetches a cached token, and it sends one request per new token.

## The caches compared

| Name used below | What it is |
|---|---|
| MSAL in-memory | MSAL's built-in cache, with no serialization callbacks. |
| Snapshots | One in-memory entry per tenant holding an MSAL snapshot, which is restored before each call. |
| JSON | The same, but the entry stores serialized JSON. This is close to Identity.Web's in-memory cache. |
| Identity.Web | The real Identity.Web distributed cache adapter: an in-memory L1 plus a fake in-process L2. |
| External | A minimal cache outside MSAL: one entry per token, and one in-flight request per new token. |

"Median" and "p99" are the latency of one `AcquireTokenForClient` call; 99% of calls finished faster than the p99.
"Token requests" are calls to the fake token endpoint.

## 1. Cache hits

Every token is already cached (1 tenant, 3 audiences).

| Cache | Median, 1 caller | Hits per second, 512 callers | Median, 512 callers | p99, 512 callers | Memory allocated per hit |
|---|---|---|---|---|---|
| MSAL in-memory | 5.3 µs | 279,000 | 6.5 µs | 12 µs | 9.2 KB |
| Snapshots | 9.1 µs | 106,000 | 4.6 ms | 8.4 ms | 18.5 KB |
| JSON | 17.7 µs | 33,000 | 14.3 ms | 33.0 ms | 45.8 KB |
| Identity.Web | 22.0 µs | 38,000 | 13.0 ms | 20.7 ms | 46.0 KB |
| External | 0.2 µs | 6,200,000 | 0.2 µs | < 1 µs | 0.03 KB |

Memory footprint of the whole process during the hit phase, sampled every 50 ms:

| Cache | Peak working set, 512 callers | Peak managed heap, 512 callers | Peak working set, 2,048 callers | Peak managed heap, 2,048 callers |
|---|---|---|---|---|
| MSAL in-memory | 171 MB | 45 MB | 314 MB | 233 MB |
| Snapshots | 271 MB | 190 MB | 753 MB | 655 MB |
| JSON | 265 MB | 198 MB | 747 MB | 669 MB |
| Identity.Web | 263 MB | 181 MB | 758 MB | 630 MB |
| External | 156 MB | 87 MB | 342 MB | 261 MB |

After a full GC at the end of each phase, the live heap was the same for every cache: 16 MB at 512 callers and
60–68 MB at 2,048 callers. That memory belongs mostly to the benchmark's per-caller state, not to the cache; see
section 7 for what the cache itself retains.

## 2. Cache hits while other requests miss

512 callers. Half of the requests are for 10 cached tenants, and half are for new tenants.

| Cache | Requests per second | Cached tenant: median | Cached tenant: p99 | New tenant: median | Token requests for already cached tokens | Peak working set |
|---|---|---|---|---|---|---|
| MSAL in-memory | 21,500 | 0.04 ms | 2.7 ms | 33.6 ms | 0 | 202 MB |
| Snapshots | 39,600 | 3.7 ms | 35.1 ms | 16.4 ms | 66 | 242 MB |
| JSON | 44,100 | 4.0 ms | 17.8 ms | 16.0 ms | 27 | 220 MB |
| Identity.Web | 23,500 | 11.1 ms | 40.4 ms | 28.0 ms | 30 | 238 MB |
| External | 85,500 | < 0.01 ms | < 0.01 ms | 6.7 ms | 0 | 192 MB |

## 3. Token requests for tokens that are already cached

Cached tokens are valid for an hour, so no token request should be needed. Each cell shows how often a request
happened anyway, as "1 in N requests". Higher is better, and "never" is the goal.

| Cache | 1 tenant, 8 callers | 1 tenant, 64 callers | 16 tenants, 8 callers | 16 tenants, 64 callers |
|---|---|---|---|---|
| MSAL in-memory | never | never | never | never |
| Snapshots | 1 in 143 | 1 in 107 | 1 in 143 | 1 in 51 |
| JSON | 1 in 100,000 | 1 in 200,000 | 1 in 6,250 | 1 in 9,524 |
| Identity.Web | 1 in 200,000 | never | 1 in 9,091 | 1 in 11,111 |
| External | never | never | never | never |

## 4. Many callers asking for the same new token

All callers for a token start at the same time, and this is repeated for 16 different tokens. The table shows how
many token requests were sent per token; the ideal is 1. At 512 callers, some callers start after the first response
is already cached, so the count is below 512.

| Cache | 8 callers | 64 callers | 512 callers |
|---|---|---|---|
| MSAL in-memory | 8 | 59 | 130 |
| Snapshots | 8 | 64 | 409 |
| JSON | 8 | 64 | 436 |
| Identity.Web | 8 | 64 | 357 |
| External | 1 | 1 | 1 |

## 5. Slow distributed cache (Identity.Web only)

Cache hits are served from Identity.Web's in-memory L1 while the L2 has added latency. On every L1 hit, Identity.Web
refreshes the L2 entry's sliding expiration (`ReadCacheBytesAsync` in `MsalDistributedTokenCacheAdapter`). It waits for
that call inside MSAL's cache callback, which holds MSAL's cache lock. The other caches have no L2 and are unaffected.

| L2 latency | Hits per second: 1 / 8 / 64 callers | Median: 1 caller | Median: 8 callers | Median: 64 callers |
|---|---|---|---|---|
| 0 ms | 36,300 / 66,400 / 65,100 | 0.02 ms | 0.1 ms | 0.8 ms |
| 15 ms | 65 / 64 / 65 | 15 ms | 125 ms | 990 ms |
| 200 ms | 5 / 5 / 5 | 201 ms | 1.6 s | 7.4 s |

## 6. App instances refreshing the same token (Identity.Web only)

20 app instances share one L2, and each has its own L1 cache. Each instance requests the same token after its refresh
time, which is `refresh_in` (60 s) plus up to 300 s of MSAL's refresh jitter.

| Instances | Token requests (ideal: 1) | L2 reads | L2 writes | Median latency |
|---|---|---|---|---|
| 20 | 20 | 0 | 20 | 0.4 ms |

Every instance refreshed the token itself. Requests stayed fast because MSAL refreshes in the background. This
scenario comes from an earlier run on the same build.

## 7. Memory retained by the cache

Managed memory still held after a full garbage collection, with 20,000 tokens cached. Each token count ran in its own
process. The cost per token stayed flat from 1,000 to 20,000 tokens.

| Cache | Bytes per token | Total |
|---|---|---|
| MSAL in-memory | 3,392 | 64.7 MB |
| Snapshots | 3,600 | 68.7 MB |
| JSON | 1,665 | 31.7 MB |
| Identity.Web | 1,675 (plus 1,168 in L2) | 31.9 MB |
| External | 1,344 | 25.6 MB |

## 8. Cache misses under load

Every request is for a new tenant. In production, a miss is dominated by the network round trip to the token endpoint,
so this scenario mainly shows the CPU and lock cost of the miss path, for example when many tenants arrive at once.

| Cache | Requests per second, 512 callers | Median, 512 callers | Requests per second, 2,048 callers | Median, 2,048 callers | CPU per request, 512 callers | Peak working set, 2,048 callers |
|---|---|---|---|---|---|---|
| MSAL in-memory | 18,700 | 26 ms | 19,300 | 100 ms | 149 µs | 446 MB |
| Snapshots | 33,900 | 12 ms | 26,800 | 75 ms | 71 µs | 479 MB |
| JSON | 17,900 | 24 ms | 14,300 | 141 ms | 146 µs | 394 MB |
| Identity.Web | 17,000 | 28 ms | 15,400 | 127 ms | 118 µs | 428 MB |
| External | 55,600 | 6.2 ms | 46,500 | 21 ms | 63 µs | 355 MB |

MSAL in-memory stops scaling at about 19k requests per second, with heavy lock contention. The suspected cause is
cache-count logging (see #6234); this is not yet confirmed. This scenario is the noisiest: in an earlier run, JSON
reached 35,800 requests per second at 512 callers, twice the figure above.

## Versions and caveats

- All scenarios except fleet ran in one session. MSAL-based caches used MSAL built from `main` at `0aef499b9`; the
  benchmark branch makes no product changes. Identity.Web used `Microsoft.Identity.Web.TokenCache` 4.18.0 with MSAL
  4.92.0 from NuGet, because the Identity.Web package requires a released MSAL version.
- Every cache used a client-secret credential. Cache hits don't use the credential at all.
- Snapshots, JSON and External are minimal implementations, without logging, metrics or eviction. Real caches built the
  same way cost at least as much.
- Identity.Web memory excludes the 1,168 bytes per token held in the fake L2, which would be out of process in
  production. Its 1,000-token measurement read 0 and is not used.
- Each scenario ran once, so there is no variance data. Compare caches against each other within a table rather than
  relying on absolute numbers.
