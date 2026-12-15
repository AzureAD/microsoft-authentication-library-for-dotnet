# S2S token cache benchmarks

Measures `AcquireTokenForClient` (service-to-service app tokens) under load with different token cache configurations.
Everything runs in-process against a fake token endpoint; no network calls are made.

The headline scenarios are **cache hits** (`warm`), **hits while other requests miss** (`mixed`) and **unneeded token
requests for cached tokens** (`race`): in production almost every request is a cache hit, so cache overhead there matters
most. Cache misses (`cold`) are reported last. In production a miss is dominated by the network round trip to the token
endpoint, so `cold` is mainly useful for the miss path's CPU, allocations and lock contention (for example, a startup
burst across many tenants). It uses a distinct tenant per request so future request coalescing cannot merge requests.

## Cache modes

| Mode | What it models |
|---|---|
| `MsalInMemory` | MSAL's default in-memory app token cache, no serialization callbacks. |
| `MsalSnapshotsOn` | A minimal partitioned L1 provider: one `MemoryCache` entry per `SuggestedCacheKey` holding an MSAL snapshot (`ITokenCacheSnapshotProvider`). `BeforeAccess` restores the partition (or clears on a miss); `AfterAccess` stores it when state changed. |
| `MsalSnapshotsOff` | Same provider, storing `SerializeMsalV3` JSON instead. Closest to Identity.Web's in-memory token cache provider (JSON, clear on miss). No L2. |
| `ExternalCache` | One `MemoryCache` entry per token outside MSAL, refreshed at half lifetime, single-flight on misses. MSAL runs with `CacheOptions.DisableInternalCacheOptions` and only fetches tokens. |
| `IdentityWebL1L2` | Optional build mode using the real Identity.Web `MsalDistributedTokenCacheAdapter` and `MemoryCache` L1 with an in-process fake `IDistributedCache` L2. |
| `MsalAppTokenStore` | MSAL's experimental app token store (`WithAppTokenStore`), in memory only. Available when built against this repo's MSAL source. |
| `MsalAppTokenStoreL2` | The app token store with the in-process fake L2 as its distributed store. Results: [RESULTS-APP-TOKEN-STORE.md](RESULTS-APP-TOKEN-STORE.md). |

The partitioned modes add no consumer logging, metrics, entry sizing, or L2 (distributed cache) I/O, so real consumer
caches built on the same callbacks cost at least as much. The optional Identity.Web mode includes the real adapter's L1
and serialization callbacks. Its fake L2 supports configurable latency and is shared across simulated app instances.

All modes use a logger that mirrors Identity.Web's `ILogger` adapter at Warning: only Critical, Error and Warning are
enabled (`LogAlways` maps to Trace and is disabled). All modes use a client secret, so no client assertion is signed on
token requests and results reflect cache cost.

## Scenarios

| Scenario | Shape | Defaults |
|---|---|---|
| `warm` | All tokens cached (3 audiences per tenant); 2 s warm-up, then a 10 s timed closed loop. Any token endpoint call is a refetch. | tenants 1 and 100; callers 1/8/64/512/2048; 4 CPUs |
| `mixed` | 50% of requests hit 10 cached tenants, 50% are first-time tenants. Reports cached-tenant and new-tenant latency separately and *unneeded token requests* (token endpoint calls for tenants that were already cached). | callers 8/64/512; 20,000 requests; 4 CPUs |
| `race` | Warm cache, tokens valid for an hour. Counts token endpoint calls while the token is cached and reports how often one happens. | callers 1/8/64 x tenants 1/16; 200,000 requests (20,000 for 1 caller); all CPUs |
| `same-key` | Synchronized callers request the same new key; each batch then moves to a distinct new key. Reports token endpoint calls per key and latency. | 16 keys; 8/64/512 callers per key |
| `l2` | Cache hits under fake L2 latency. Only `IdentityWebL1L2` and `MsalAppTokenStoreL2` have an L2; other modes are controls. | L2 0/15/200 ms; callers 1/8/64 |
| `fleet` | Modes with an L2 only: several app instances share one L2, stay idle until every cached token is past its refresh time, then each makes one request at the same moment. Counts token endpoint and L2 operations. | 20 instances; `refresh_in` 60 s; ~6 minutes |
| `fleet-steady` | Modes with an L2 only: several app instances share one L2 and keep calling (one request per instance every 100 ms) across the refresh time. Counts token endpoint and L2 operations. | 20 instances; `refresh_in` 330 s; 300 s of traffic |
| `memory` | Retained managed heap after full compacting GC for N distinct tokens, one process per N; the fake L2 payload bytes are excluded. | 1k/10k/20k tokens |
| `cold` | Every request is a first-time tenant; reports throughput, latency, CPU and allocations per request. Network-bound in production; see above. | callers 1/8/64/512/2048; 20,000 requests per level (1,000 for 1 caller); 4 CPUs |

## Build and run

```powershell
dotnet build tests\Microsoft.Identity.Test.Performance.S2SCache -c Release
$bench = "tests\Microsoft.Identity.Test.Performance.S2SCache\bin\Release\net10.0\Microsoft.Identity.Test.Performance.S2SCache.exe"

# All scenarios and modes (~45 minutes). Results: artifacts\s2s-cache-bench\<timestamp>\results.md and results.jsonl
& $bench run

# Quick end-to-end check
& $bench run --smoke

# Headline only
& $bench run --scenarios cold

# BenchmarkDotNet: single-caller warm hit and cold acquisition per mode
& $bench bdn --short

# Build the optional Identity.Web L1+L2 baseline (uses MSAL package 4.92.0 by default)
dotnet build tests\Microsoft.Identity.Test.Performance.S2SCache -c Release -p:UseIdentityWeb=true
& $bench run --scenarios same-key,l2,memory --modes IdentityWebL1L2

# Slow fleet refresh scenarios (~11 minutes; use --smoke only to check wiring, not refresh behavior)
& $bench run --scenarios fleet,fleet-steady --modes IdentityWebL1L2

# The same with the app token store (default build)
& $bench run --scenarios fleet,fleet-steady --modes MsalAppTokenStoreL2
```

Options (`run`): `--scenarios`, `--modes`, `--cpus 4`,
`--no-pin`, `--out <dir>`, and per-scenario overrides `--callers`, `--requests`, `--tenants`, `--latency-ms` (default 5),
`--keys`, `--entries`, `--l2-latencies-ms`, `--instances`, `--refresh-in-seconds`, `--refresh-wait-seconds`, `--duration-seconds`, `--interval-ms`, `--warmup-seconds`,
`--measure-seconds`.

To benchmark another MSAL version:

- a released package: `-p:MsalVersion=4.92.0`;
- another checkout (for example a PR worktree): `-p:MsalProjectPath=<path to Microsoft.Identity.Client.csproj>`, built
  with a separate `--artifacts-path` so outputs do not overwrite this checkout's build.

## Methodology

- Each (scenario, mode) runs in a fresh child process. Pinned scenarios start the child with
  `DOTNET_PROCESSOR_COUNT=<cpus>` and set its processor affinity to the first `<cpus>` CPUs, so the CPU budget is the
  same on every machine.
- Server GC (concurrent), tiered PGO. Each child opts out of Windows power throttling and raises the timer resolution to
  1 ms so the fake endpoint's `Task.Delay` latency is honored, then measures `Task.Delay(5)`; if it still exceeds 8 ms
  (the default tick is 15.6 ms) the child aborts instead of reporting skewed latencies. The measured value is recorded
  per child in the report and in every result row.
- Each child first runs a short miss/hit load on a throwaway source to get past JIT tiering.
- Closed loop: each caller issues its next request when the previous one completes and yields before every request so
  callers interleave on the thread pool. Latencies are recorded per caller in log-linear histograms (~1.6% precision)
  and merged.
- Per phase: a full GC, then process CPU time, allocated bytes, GC counts and pause time, monitor lock contentions, and
  token endpoint calls are captured as deltas.
- Memory footprint per phase: a dedicated thread samples the process working set and the managed heap (including
  uncollected garbage) every 50 ms and records the peaks; at the end of the phase a full GC records the live heap. All
  three include the runtime and the benchmark itself, which are the same for every cache mode. With Server GC the
  managed heap can grow well beyond live data before a collection, so allocation rate shows up in the peaks.
- `same-key` releases all callers for a key together and waits for that batch to complete before moving to the next key.
  This distinguishes single-flight behavior from the `cold` scenario, where every request has a unique key.
- `fleet` waits until every instance's cached token is past its refresh time, then releases one request per instance.
  It runs for modes with an L2 (`IdentityWebL1L2` in the optional Identity.Web build, `MsalAppTokenStoreL2` in the
  default build) and is skipped for the others. Its token endpoint and L2 are fakes, but MSAL's token clock is real.
  MSAL adds up to 300 seconds of jitter to `refresh_in`, so the default wait is `refresh_in + 302 seconds`. `--smoke`
  shortens the wait to two seconds and only validates scenario wiring.
- `fleet-steady` warms every instance, then keeps all of them calling for `--duration-seconds`. With `refresh_in`
  330 s, MSAL's app token cache can refresh from 30 s after a token is issued; the app token store refreshes between
  165 s and 495 s, at a point chosen once per token.
- `memory` records live-heap growth over the post-startup baseline. The orchestrator starts a fresh child process for
  each token count, because objects from an earlier count in the same process skew the next measurement. For the fake
  L2 modes it subtracts stored serialized payload bytes, but retains dictionary/runtime overhead; use it for relative
  comparisons, not exact sizing.
- Every response is checked against the tenant and audience requested (the fake token's signature segment encodes
  both); mismatches are reported as errors.

## Caveats

- CPU per request is in-process CPU only. It includes the fake token endpoint's work on misses (token creation, JSON),
  which is identical across modes. At 1 caller, CPU per request is dominated by idle thread-pool spinning and is not
  meaningful.
- Results are from single runs; repeat runs to judge variance before drawing fine-grained conclusions.
- Absolute numbers depend on the machine; compare modes and caller levels within one run.
- The Identity.Web package baseline uses MSAL 4.92.0 by default and cannot be combined with a project-reference MSAL
  source build in the same binary. Use it as a released baseline; use the default build to measure an MSAL source change.
- Cancellation is not benchmarked directly. The `l2` scenario exposes lock queueing as latency; cancellation behavior
  should be verified by a deterministic test, not by adding cancellation noise to the performance run.
