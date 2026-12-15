# S2S token cache benchmark results

`AcquireTokenForClient` against an in-process fake token endpoint (5 ms latency). Nothing goes over the network.
Single runs on one 16-core machine; most scenarios are pinned to 4 CPUs. See [README.md](README.md) for how to run.

## Takeaways

1. **Caches built on MSAL's serialization callbacks serialize cache hits.** Snapshots, JSON and Identity.Web serve a
   roughly fixed number of hits per second no matter how many callers there are, so latency grows with concurrency.
   Identity.Web: ~36k hits/s with 1 caller and with 2,048 callers; median 13.5 ms at 512 callers.
2. **A slow distributed cache (L2) makes every Identity.Web hit wait.** Each hit waits for an L2 call while holding
   MSAL's cache lock: with 15 ms L2 latency the whole process serves 65 hits/s.
3. **Snapshots and JSON sometimes fetch a token that is already cached.** With snapshots this happens about once every
   80–500 requests.
4. **Concurrent misses are not merged.** Callers asking for the same new token each send a token request, and app
   instances sharing one L2 each refresh the same token.
5. **MSAL's own in-memory cache uses about 3.4 KB per token**, twice the JSON size and 2.5 times a minimal external
   cache.
6. **A minimal cache outside MSAL (MSAL only fetches tokens) is the target:** hits take ~0.2 µs, it never refetches a
   cached token, and it sends one request per new token.

## The caches compared

| Name used below | What it is |
|---|---|
| MSAL in-memory | MSAL's built-in cache, no serialization callbacks. |
| Snapshots | One in-memory entry per tenant holding an MSAL snapshot, restored before each call. |
| JSON | Same, storing serialized JSON. Close to Identity.Web's in-memory cache. |
| Identity.Web | The real Identity.Web distributed cache adapter: in-memory L1 plus a fake in-process L2. |
| External | A minimal cache outside MSAL: one entry per token, one in-flight request per new token. |

"Median" and "p99" are the latency of one `AcquireTokenForClient` call; 99% of calls were faster than p99.
"Token requests" are calls to the fake token endpoint.

## 1. Cache hits

Every token is already cached (1 tenant, 3 audiences).

| Cache | Median, 1 caller | Hits per second, 512 callers | Median, 512 callers | p99, 512 callers | Memory allocated per hit |
|---|---|---|---|---|---|
| MSAL in-memory | 5.4 µs | 239,000 | 6.9 µs | 14 µs | 9.2 KB |
| Snapshots | 9.6 µs | 99,000 | 4.7 ms | 9.2 ms | 18.6 KB |
| JSON | 24.6 µs | 32,000 | 14.5 ms | 43.5 ms | 45.7 KB |
| Identity.Web | 23 µs | 36,600 | 13.5 ms | 21.2 ms | 46.0 KB |
| External | 0.2 µs | 5,500,000 | 0.2 µs | < 1 µs | 0.03 KB |

## 2. Cache hits while other requests miss

512 callers. Half of the requests are for 10 cached tenants, half for new tenants.

| Cache | Requests per second | Cached tenant: median | Cached tenant: p99 | New tenant: median | Token requests for already cached tokens |
|---|---|---|---|---|---|
| MSAL in-memory | 27,700 | 0.04 ms | 1.3 ms | 37.7 ms | 0 |
| Snapshots | 41,300 | 3.5 ms | 17.3 ms | 19.4 ms | 56 |
| JSON | 38,800 | 5.2 ms | 29.6 ms | 17.6 ms | 64 |
| Identity.Web | 22,100 | 11.7 ms | 26.2 ms | 30.1 ms | 21 |
| External | 84,500 | < 0.01 ms | < 0.01 ms | 6.8 ms | 0 |

## 3. Token requests for tokens that are already cached

Cached tokens are valid for an hour, so no token request is needed. Each cell shows how often one happened anyway:
"1 in N requests". Higher is better; "never" is the goal.

| Cache | 1 tenant, 8 callers | 1 tenant, 64 callers | 16 tenants, 8 callers | 16 tenants, 64 callers |
|---|---|---|---|---|
| MSAL in-memory | never | never | never | never |
| Snapshots | 1 in 227 | 1 in 184 | 1 in 505 | 1 in 79 |
| JSON | 1 in 33,333 | 1 in 100,000 | 1 in 7,692 | 1 in 7,407 |
| Identity.Web | 1 in 200,000 | never | 1 in 7,407 | 1 in 8,696 |
| External | never | never | never | never |

## 4. Many callers asking for the same new token

All callers for a token start together; repeated for 16 different tokens. The table shows token requests sent per
token; the ideal is 1. At 512 callers some callers start after the first response is cached, so the count is below 512.

| Cache | 8 callers | 64 callers | 512 callers |
|---|---|---|---|
| MSAL in-memory | 8 | 54 | 75 |
| Snapshots | 8 | 64 | 456 |
| JSON | 8 | 64 | 480 |
| Identity.Web | 8 | 62 | 393 |
| External | 1 | 1 | 1 |

## 5. Slow distributed cache (Identity.Web only)

Cache hits served from Identity.Web's in-memory L1 while the L2 has added latency. On every L1 hit Identity.Web
refreshes the L2 entry's sliding expiration (`ReadCacheBytesAsync` in `MsalDistributedTokenCacheAdapter`) and waits for
it inside MSAL's cache callback, which holds MSAL's cache lock. The other caches have no L2 and are unaffected.

| L2 latency | Hits per second: 1 / 8 / 64 callers | Median: 1 caller | Median: 8 callers | Median: 64 callers |
|---|---|---|---|---|
| 0 ms | 24,700 / 55,600 / 55,200 | 0.04 ms | 0.1 ms | 0.9 ms |
| 15 ms | 65 / 65 / 64 | 15 ms | 125 ms | 990 ms |
| 200 ms | 5 / 5 / 5 | 201 ms | 1.6 s | 7.4 s |

## 6. App instances refreshing the same token (Identity.Web only)

20 app instances with separate L1 caches share one L2. Each requests the same token after its refresh time
(`refresh_in` 60 s, plus up to 300 s of MSAL's refresh jitter).

| Instances | Token requests (ideal: 1) | L2 reads | L2 writes | Median latency |
|---|---|---|---|---|
| 20 | 20 | 0 | 20 | 0.4 ms |

Every instance refreshed the token itself. Requests stayed fast because MSAL refreshes in the background.

## 7. Memory

Managed memory retained with 20,000 tokens cached. Per-token cost was flat from 1,000 to 20,000 tokens.

| Cache | Bytes per token | Total |
|---|---|---|
| MSAL in-memory | 3,392 | 64.7 MB |
| Snapshots | 3,600 | 68.7 MB |
| JSON | 1,665 | 31.7 MB |
| Identity.Web | 1,675 (plus 1,168 in L2) | 31.9 MB |
| External | 1,328 | 25.3 MB |

## 8. Cache misses under load

Every request is for a new tenant. In production a miss is dominated by the network round trip to the token endpoint,
so this mainly shows CPU and lock cost on the miss path, for example when many tenants arrive at once.

| Cache | Requests per second, 512 callers | Median, 512 callers | Requests per second, 2,048 callers | Median, 2,048 callers | CPU per request, 512 callers |
|---|---|---|---|---|---|
| MSAL in-memory | 16,400 | 27 ms | 16,900 | 118 ms | 147 µs |
| Snapshots | 34,900 | 11 ms | 30,900 | 64 ms | 94 µs |
| JSON | 35,800 | 12 ms | 29,600 | 68 ms | 103 µs |
| Identity.Web | 13,800 | 34 ms | 14,200 | 151 ms | 153 µs |
| External | 47,700 | 6.4 ms | 49,800 | 20 ms | 63 µs |

MSAL in-memory stops scaling at about 17k requests per second with heavy lock contention. The suspected cause is
cache-count logging (see #6234); not yet confirmed.

## Versions and caveats

- MSAL-based caches: MSAL built from `main` at `0aef499b9`. Identity.Web: `Microsoft.Identity.Web.TokenCache` 4.18.0
  with MSAL 4.92.0 from NuGet, because the Identity.Web package requires a released MSAL version.
- Sections 1 and 3 for the MSAL-source caches ran with a certificate credential; everything else used a client secret.
  Cache hits don't use the credential.
- Snapshots, JSON and External are minimal implementations without logging, metrics or eviction. Real caches built the
  same way cost at least as much.
- Identity.Web memory excludes the 1,168 bytes per token held in the fake L2, which is out of process in production.
  Its 1,000-token measurement read 0 and is not used.
