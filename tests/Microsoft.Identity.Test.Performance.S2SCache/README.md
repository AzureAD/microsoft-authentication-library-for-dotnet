# S2S token cache benchmarks

Measures `AcquireTokenForClient` (service-to-service app tokens) under load with different token cache configurations.
Everything runs in-process against a fake token endpoint; no network calls are made.

The headline scenario is **acquisition under load** (`cold`): every request targets a tenant that no other request
uses, so each request is a cache miss that must reach the token endpoint. Because requests are distinct, future
request coalescing cannot merge them and inflate results.

## Cache modes

| Mode | What it models |
|---|---|
| `MsalInMemory` | MSAL's default in-memory app token cache, no serialization callbacks. |
| `MsalSnapshotsOn` | A minimal partitioned L1 provider: one `MemoryCache` entry per `SuggestedCacheKey` holding an MSAL snapshot (`ITokenCacheSnapshotProvider`). `BeforeAccess` restores the partition (or clears on a miss); `AfterAccess` stores it when state changed. |
| `MsalSnapshotsOff` | Same provider, storing `SerializeMsalV3` JSON instead. Closest to Identity.Web's in-memory token cache provider (JSON, clear on miss). No L2. |
| `ExternalCache` | One `MemoryCache` entry per token outside MSAL, refreshed at half lifetime, single-flight on misses. MSAL runs with `CacheOptions.DisableInternalCacheOptions` and only fetches tokens. |

The partitioned modes add no consumer logging, metrics, entry sizing, or L2 (distributed cache) I/O, so real consumer
caches built on the same callbacks cost at least as much. Identity.Web's distributed adapter additionally reads L2 on an
L1 miss and writes L2 (synchronously by default) inside MSAL's cache lock; that is not modeled here.

All modes use a logger that mirrors Identity.Web's `ILogger` adapter at Warning: only Critical, Error and Warning are
enabled (`LogAlways` maps to Trace and is disabled).

## Scenarios

| Scenario | Shape | Defaults |
|---|---|---|
| `cold` | Every request is a first-time tenant; reports throughput, latency, CPU and allocations per request, token endpoint calls per request (expected 1.0). | callers 1/8/64/512/2048; 20,000 requests per level (1,000 for 1 caller); 4 CPUs |
| `mixed` | 50% of requests hit 10 cached tenants, 50% are first-time tenants. Reports warm and new-tenant latency separately and *warm refetches* (token endpoint calls for tenants that were already cached). | callers 8/64/512; 20,000 requests; 4 CPUs |
| `warm` | All tokens cached (3 audiences per tenant); 2 s warm-up, then a 10 s timed closed loop. Any token endpoint call is a refetch. | tenants 1 and 100; callers 1/8/64/512/2048; 4 CPUs |
| `race` | Warm cache, tokens valid for an hour. Counts token endpoint calls while the token is cached and reports "requests per refetch". | callers 1/8/64 x tenants 1/16; 200,000 requests (20,000 for 1 caller); all CPUs |

## Build and run

```powershell
dotnet build tests\Microsoft.Identity.Test.Performance.S2SCache -c Release
$bench = "tests\Microsoft.Identity.Test.Performance.S2SCache\bin\Release\net10.0\Microsoft.Identity.Test.Performance.S2SCache.exe"

# All scenarios and modes (~30 minutes). Results: artifacts\s2s-cache-bench\<timestamp>\results.md and results.jsonl
& $bench run

# Quick end-to-end check
& $bench run --smoke

# Headline only, isolating cache costs from client-assertion signing
& $bench run --scenarios cold --credential Secret

# BenchmarkDotNet: single-caller warm hit and cold acquisition per mode
& $bench bdn --short
```

Options (`run`): `--scenarios`, `--modes`, `--credential Certificate|Secret` (default `Certificate`), `--cpus 4`,
`--no-pin`, `--out <dir>`, and per-scenario overrides `--callers`, `--requests`, `--tenants`, `--latency-ms` (default 5),
`--warmup-seconds`, `--measure-seconds`. For BenchmarkDotNet, set `S2S_BENCH_CREDENTIAL=Secret` to change the credential.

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
- Every response is checked against the tenant and audience requested (the fake token's signature segment encodes
  both); mismatches are reported as errors.

## Caveats

- CPU per request is in-process CPU only. It includes the fake token endpoint's work on misses (token creation, JSON).
  With the default certificate credential, MSAL also signs one client assertion per token request; on Windows the
  private-key operation may run in another process and is then not counted, while still limiting miss throughput. Both
  are identical across modes; use `--credential Secret` to isolate cache costs. At 1 caller, CPU per request is dominated
  by idle thread-pool spinning and is not meaningful.
- Results are from single runs; repeat runs to judge variance before drawing fine-grained conclusions.
- Absolute numbers depend on the machine; compare modes and caller levels within one run.
