# S2S token cache benchmark results

MSAL built from `main` (`0aef499b9`). Fake token endpoint with 5 ms latency, 4 pinned CPUs, client secret unless
noted. Single runs. See [README.md](README.md) for the cache modes and how to run.

## Takeaways

- Caching tokens outside MSAL (MSAL only fetches) is fastest in every scenario.
- Serialization callbacks (snapshot or JSON) run inside MSAL's cache lock, so cache hits queue up under load.
- With snapshots, an already cached token is sometimes fetched again. It is rare with JSON and never happens with
  MSAL's in-memory cache or the external cache.
- MSAL's in-memory cache stops scaling at ~17k cold requests/s with heavy lock contention. The suspected cause is
  cache-count logging (see #6234); not yet confirmed.

## Cold acquisition (new tenant on every request): req/s (p50)

| Callers | InMemory | SnapshotsOn | SnapshotsOff | ExternalCache |
|---|---|---|---|---|
| 64 | 9.6k | 10.4k | 10.3k | 11.3k |
| 512 | 16.4k (27 ms) | 34.9k (11 ms) | 35.8k (12 ms) | 47.7k (6.4 ms) |
| 2048 | 16.9k (118 ms) | 30.9k (64 ms) | 29.6k (68 ms) | 49.8k (20 ms) |

With a certificate, every mode tops out at ~3.6–4.9k req/s, which hides the cache differences.

## Warm hit

| | InMemory | SnapshotsOn | SnapshotsOff | ExternalCache |
|---|---|---|---|---|
| 1 caller, time per hit (BenchmarkDotNet `--short`) | 4.3 µs | 7.0 µs | 12.8 µs | 0.07 µs |
| 1 caller, allocated per hit | 9.1 KB | 14.1 KB | 27.5 KB | 32 B |
| 512 callers, p50 | 0.007 ms | 4.7 ms | 14.5 ms | ~0 |

## Mixed load (512 callers, half cached tenants, half new)

| | InMemory | SnapshotsOn | SnapshotsOff | ExternalCache |
|---|---|---|---|---|
| req/s | 27.7k | 41.3k | 38.8k | 84.5k |
| Cached-tenant p50 | 0.038 ms | 3.5 ms | 5.2 ms | ~0 |

## Refetches of cached tokens (race scenario)

| InMemory | SnapshotsOn | SnapshotsOff | ExternalCache |
|---|---|---|---|
| 0 | 1 in 79–505 requests | 1 in 7.4k–100k requests | 0 |

## Caveats

- The partitioned modes are minimal (no logging, metrics or L2), so real consumer caches cost at least this much.
- `ExternalCache` is a bare-bones cache, so it is a lower bound.
