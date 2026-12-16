# Manual cache benchmarks

This temporary benchmark branch is independent of the ID-JAG feature PR. It does not modify or enable the existing performance workflow.

## Manual workflow

`.github/workflows/id-jag-cache-benchmarks-manual.yml` has only a `workflow_dispatch` trigger. It has no push, pull-request, or scheduled trigger. The comparison job runs only when both the initiating and rerunning GitHub account are `hossnrabbit`.

- Repository permissions are `contents: read`; checkout does not persist credentials.
- No lab secrets, Azure credentials, repository writes, PR comments, shared cache updates, or `gh-pages` publishing are used.
- The job checks out the harness plus two full SDK commit SHAs from `AzureAD/microsoft-authentication-library-for-dotnet` on the same runner, using the same benchmark bodies and pinned SDK version. It can run from a separate fork without copying SDK branches there.
- `benchmark_suite` selects item microbenchmarks, cache lookup/storage microbenchmarks, or per-request fixed-rate lookup tests. The two BenchmarkDotNet suites use five warmup iterations, ten measured iterations, and one launch per case.
- Results, allocation measurements, environment details, and commit identifiers are uploaded as artifacts retained for seven days.

GitHub requires a newly dispatched workflow to exist on the repository's default branch. Pushing this branch alone does not make this new workflow dispatchable. Use a separate reviewed workflow PR, or an explicitly approved fork with the workflow on its default branch. Do not enable the existing workflow to work around that requirement.

The isolated run uses the temporary public fork `hossnrabbit/msal-id-jag-benchmarks`, with the benchmark branch as its default branch. The existing upstream workflow stays disabled. Once the benchmark branch is pushed and this manual workflow alone is enabled in the fork:

```powershell
gh workflow run id-jag-cache-benchmarks-manual.yml --repo hossnrabbit/msal-id-jag-benchmarks --ref benchmarks/id-jag-cache-comparison -f baseline_commit=c3fd03f44905abd869cc221909cee480ccfbfe61 -f feature_commit=c5b054e637103e37b1ea212fe91b8d22a75af412 -f feature_scope_policy=true -f benchmark_suite=cache-items
```

Replace the example feature SHA to measure a later revision. Both revisions must use the same pinned SDK. `feature_scope_policy=true` requires the feature's `scopeCaseSensitive` cache-item constructor argument; use `false` for an ordinary baseline-versus-baseline control.

Normal dependency restore occurs on the authorized CI runner using the repository's configured sources. Local NuGet restrictions remain in force: use existing assets with `--no-restore`, or an approved package source. No package feeds or audit settings are overridden.

The first CI attempt was blocked by NU1903 for `Microsoft.Bcl.Cryptography` 10.0.2 (GHSA-jhxf-6qff-p2jg). Both disposable SDK checkouts now receive the same security versions from upstream commit `342faf4e80c4651cda50f1f7986befbdb576388a`: `Microsoft.Bcl.Cryptography` 10.0.16, `System.Formats.Asn1` 10.0.16, and `System.ValueTuple` 4.6.2. The adjusted central package manifests are included in the artifacts. Results therefore compare the selected source revisions with these identical security updates, not their original dependency graphs. NuGet auditing and warnings-as-errors remain enabled; source branches are not modified.

## Cache-item cases

The four operations are construction/key generation, JSON serialization, JSON deserialization, and snapshot cloning. Parameters cover one/eight scopes and absent/present additional cache-key components. The baseline has 16 cases. A feature with case-sensitive scope support has 32 cases, including both ordinary and case-sensitive policies.

`MemoryDiagnoser` records allocations. Setup verifies that JSON and snapshot round trips preserve cache identity. Compare like-for-like ordinary-token rows across the two reports. Feature-only rows have no pre-feature equivalent. Do not treat serialized byte size as allocated or retained heap size.

The standalone harness defaults to ordinary-token cases so it builds against an SDK without ID-JAG. After restoring dependencies through an approved source:

```powershell
dotnet run --project tests/Microsoft.Identity.Test.Performance/Microsoft.Identity.Test.Performance.csproj --no-restore -c Release -f net10.0 -- --filter "*AccessTokenCacheItemBenchmarks*" --exporters json
```

## Cache lookup and storage cases

Select `benchmark_suite=cache-lookup-storage` to run `TokenCacheLookupStorageBenchmarks` instead of the item suite. It calls the real `ITokenCacheInternal.FindAccessTokenAsync` and `SaveTokenResponseAsync` implementations, including scope/component/tenant filtering, cache indexing, the save semaphore, and overlapping-token replacement. Requests and token responses are prepared outside the timed operations. There are no serialization callbacks or external cache providers; any attempted HTTP request throws.

Current populations are one account with 10, 100, 1,000, or 10,000 tokens per kind. The historical December 11 lookup/storage run below used `(1, 10)`, `(1, 1000)`, and `(1000, 10)` instead. Baseline has ordinary tokens only. The feature adds ordinary requests in a mixed ordinary/ID-JAG cache and ID-JAG requests in that same cache layout. Mixed populations contain twice as many access-token entries; only ordinary-only rows are like-for-like baseline comparisons. Tokens have synthetic approximately 1 KB payloads and an expiry comfortably beyond the cache refresh buffer.

| Operation | Measured behavior |
| --- | --- |
| LookupHitAsync | Find a matching token in a populated account partition |
| LookupScopeMissAsync | Scan a populated partition with no matching scope |
| LookupPartitionMissAsync | Look up an account partition that is absent |
| LookupComponentMissAsync | Reject a matching scope with unmatched cache-key components or ID-JAG resource |
| LookupCaseVariantAsync | Ordinary scope casing hits; ID-JAG scope casing misses |
| ReplaceAsync | Save a response and replace the overlapping access-token entry |
| InsertAndRemoveAsync | Save a new scope, then remove that entry; the reported cost intentionally includes both operations |
| SerializeCache | Serialize the entire populated MSAL V3 cache |

The current microbenchmark matrix is 32 baseline and 96 feature cases; the historical run below had 24 and 72. Setup verifies hits/misses, scope-case behavior, exact entry counts, replacement isolation between token kinds, successful new insertion/removal, and full-cache serialization round trips. It emits serialized cache footprints in the job log. Cache population is fixed during measurement, so insertions cannot silently turn into replacements or grow the cache indefinitely.

## Fixed-Rate Request Percentiles

Select `benchmark_suite=cache-request-rate` for the requested p50/p90/p99 comparison. This mode is a small .NET timer/channel harness, not a BenchmarkDotNet iteration-percentile report. It reuses the correctness-checked cache setup and performs successful in-memory access-token lookups, without network acquisition or external persistence.

| Dimension | Values |
| --- | --- |
| Cache size N | 10, 100, 1,000, 10,000 ordinary tokens in one account |
| Mixed cache | N ordinary tokens plus N ID-JAG grants |
| Requested rate | 100 or 1,000 requests/sec |
| Baseline | Pre-ID-JAG SDK, ordinary tokens only |
| Feature scenario 1 | Ordinary requests, no ID-JAG tokens |
| Feature scenario 2 | Ordinary requests, mixed ordinary/ID-JAG cache |
| Feature scenario 3 | ID-JAG requests, mixed ordinary/ID-JAG cache |
| Warmup / measurement | 5 seconds / 30 seconds per configuration |
| Percentiles | Nearest-rank p50/p90/p99 over individual request samples |

There are eight baseline windows and 24 feature windows. At 100 requests/sec each measured window schedules 3,000 requests; at 1,000 requests/sec it schedules 30,000. Warmup samples are excluded. The primary table reports cache-execution latency in microseconds, excluding generator scheduling and worker-queue delays, which are recorded separately.

The producer uses elapsed time to enqueue independently scheduled arrivals on 5 ms pacing ticks. Late ticks catch up rather than silently omit planned requests; injection may therefore occur in small batches rather than at perfectly uniform sub-millisecond intervals. Each worker has its own prepared request context. Raw samples retain execution, scheduling, queue, and scheduled-to-completion times. Reports include actual completion throughput, errors, and the number completed within the requested window. `TargetMet` requires zero errors and at least 98% of scheduled requests completed within that window; it is a rate-attainment check, not a latency acceptance threshold.

The .NET harness uses only existing dependencies. NBomber was considered but not added because its current license requires an organizational license. The short `--smoke` mode checks mechanics at size 10 and 100 requests/sec; it is not the final performance matrix.

The partitioned SDK revision for this comparison is `fddc0225dfe189e89dfa369534ea454c7d7c3564`. It keeps ordinary and ID-JAG access tokens in separate internal maps under the existing account/OBO keys. Full enumeration combines both; refresh-token and external cache keys are unchanged. The ordinary-only baseline remains `c3fd03f44905abd869cc221909cee480ccfbfe61`.

```powershell
gh workflow run id-jag-cache-benchmarks-manual.yml --repo hossnrabbit/msal-id-jag-benchmarks --ref benchmarks/id-jag-cache-comparison -f baseline_commit=c3fd03f44905abd869cc221909cee480ccfbfe61 -f feature_commit=fddc0225dfe189e89dfa369534ea454c7d7c3564 -f feature_scope_policy=true -f benchmark_suite=cache-request-rate
```

The offline smoke entry point compiles the same operation bodies without BenchmarkDotNet and validates every population/scenario using existing SDK binaries. It provides correctness checks, not performance results. The cache-item run and the lookup/storage run are reported separately below.

## Generic-Bucket Rate Verification, 2026-12-16

This compares the previous ID-JAG implementation (`c77ffa93596631b3e8648f788e12ea91cc8195b2`) with generic cache buckets plus the component-ordering fix (`f0220fc511e8e0493c15c4f77920cc15159bf3e8`). It is not a comparison with the pre-ID-JAG SDK.

### Ordinary-Only Baseline Run

[Run 49886052884](https://github.com/hossnrabbit/msal-id-jag-benchmarks/actions/runs/49886052884) used harness `b5cb5b072b86fa9e2be7493f25f3737d167e05d6`, .NET 10.0.16 on Ubuntu 26.04.1 x64, four workers, and the same dependency normalization as earlier runs. The existing harness enabled only ordinary-token scenarios for the baseline, so the two mixed feature columns do not have like-for-like baseline rows in this run.

Each cell is **p50 / p90 / p99 cache-execution latency in microseconds**. N is the ordinary-token count in one account; mixed caches add N grants, for 2N entries. Scheduling, queue, network, public-builder, and external-cache-provider costs are excluded from these execution percentiles.

| N | Requests/sec | Previous: ordinary only | New: ordinary only | New: ordinary in mixed | New: ID-JAG in mixed |
| --- | --- | --- | --- | --- | --- |
| 10 | 100 | 12.68 / 30.96 / 54.55 | 11.95 / 27.96 / 49.79 | 11.02 / 14.68 / 21.16 | 12.78 / 17.22 / 27.49 |
| 10 | 1000 | 4.20 / 9.51 / 13.37 | 4.23 / 9.24 / 12.76 | 4.20 / 9.38 / 13.24 | 4.60 / 11.03 / 15.47 |
| 100 | 100 | 27.87 / 32.06 / 44.64 | 29.84 / 43.09 / 59.21 | 27.85 / 33.60 / 51.46 | 31.63 / 39.75 / 64.06 |
| 100 | 1000 | 18.01 / 25.19 / 34.06 | 17.91 / 25.06 / 35.13 | 17.92 / 25.67 / 36.22 | 17.42 / 26.55 / 36.52 |
| 1000 | 100 | 152.57 / 178.48 / 255.06 | 156.09 / 183.38 / 334.80 | 152.41 / 179.35 / 253.24 | 159.74 / 199.92 / 301.32 |
| 1000 | 1000 | 164.27 / 187.42 / 499.25 | 160.40 / 181.80 / 508.03 | 161.03 / 181.90 / 518.17 | 148.72 / 171.34 / 460.19 |
| 10000 | 100 | 1348.84 / 1555.95 / 1858.69 | 1369.13 / 1742.92 / 2226.74 | 1326.23 / 1571.68 / 1913.59 | 1183.06 / 1397.30 / 1730.88 |
| 10000 | 1000 | 1699.05 / 2043.22 / 2356.99 | 1798.61 / 2199.45 / 2596.43 | 1736.11 / 2128.87 / 2444.76 | 1573.59 / 1937.97 / 2185.93 |

All 32 windows completed their full scheduled counts: **528,000 requests, zero errors**, with every rate check met. Each window used five seconds of rate-matched warmup and 30 seconds of measurement with 5 ms pacing. Raw samples, nearest-rank percentiles, timing decomposition, source revisions, and dependency manifests were independently checked. The largest scheduling-delay p99 was 6,084.046 us; the largest queue-delay p99 was 2,283.454 us.

Some new ordinary-token percentiles are higher than the previous revision, including larger p99 values at several sizes. This observation is not dismissed as noise and is not a no-regression acceptance result. The matched-scenario comparison is reported separately so all three workloads can be compared on both revisions.

Artifact `id-jag-cache-comparison-49886052884` (ID `17041889767`) contains summaries, raw timing arrays, source/harness identities, environment details, and adjusted dependency manifests.

### Matched-Scenario Comparison

[Run 49892740016](https://github.com/hossnrabbit/msal-id-jag-benchmarks/actions/runs/49892740016) completed in 29 minutes 44 seconds using harness `f656fecaf03cca98f9f9f2d54a56c8ca67825b36`. The new optional `baseline_scope_policy` input was enabled, so both revisions ran all three scenarios. Source revisions are the same as the preceding run. Both sides used .NET 10.0.16 on the same Ubuntu 26.04.1 x64 runner with four workers, five-second warmup, 30-second measurement, 5 ms pacing, and matched security dependency versions.

Each latency cell is **p50 / p90 / p99 in microseconds**. `Ordinary` has N ordinary tokens; `OrdinaryMixed` and `IdJagMixed` each have N ordinary tokens plus N grants. Positive p99 changes mean slower. Percent changes use unrounded samples, so they may differ slightly from calculations on the displayed values.

| Scenario | N | Requests/sec | Previous p50 / p90 / p99 | Generic buckets p50 / p90 / p99 | p99 change |
| --- | --- | --- | --- | --- | --- |
| Ordinary | 10 | 100 | 16.84 / 42.68 / 66.55 | 15.81 / 36.10 / 64.70 | -2.79% |
| Ordinary | 10 | 1000 | 5.81 / 15.73 / 27.50 | 5.68 / 14.72 / 26.03 | -5.36% |
| Ordinary | 100 | 100 | 34.56 / 40.50 / 56.63 | 42.76 / 74.02 / 89.48 | +58.02% |
| Ordinary | 100 | 1000 | 22.63 / 32.11 / 45.51 | 22.91 / 33.93 / 55.24 | +21.39% |
| Ordinary | 1000 | 100 | 215.43 / 280.66 / 391.44 | 236.39 / 379.71 / 524.95 | +34.11% |
| Ordinary | 1000 | 1000 | 203.93 / 231.28 / 647.32 | 203.87 / 229.31 / 633.85 | -2.08% |
| Ordinary | 10000 | 100 | 2541.86 / 3254.61 / 3850.37 | 1752.33 / 2140.40 / 2547.12 | -33.85% |
| Ordinary | 10000 | 1000 | 2334.15 / 2822.22 / 3404.82 | 2229.88 / 2661.57 / 2995.03 | -12.04% |
| OrdinaryMixed | 10 | 100 | 14.57 / 21.31 / 34.76 | 13.71 / 19.51 / 31.86 | -8.36% |
| OrdinaryMixed | 10 | 1000 | 5.59 / 14.97 / 30.77 | 5.60 / 14.40 / 24.21 | -21.29% |
| OrdinaryMixed | 100 | 100 | 34.16 / 41.78 / 59.85 | 51.83 / 75.19 / 94.12 | +57.27% |
| OrdinaryMixed | 100 | 1000 | 22.68 / 32.55 / 45.72 | 22.71 / 33.34 / 50.72 | +10.93% |
| OrdinaryMixed | 1000 | 100 | 204.73 / 260.88 / 385.19 | 201.08 / 275.10 / 468.74 | +21.69% |
| OrdinaryMixed | 1000 | 1000 | 202.32 / 235.06 / 633.56 | 202.67 / 228.06 / 593.33 | -6.35% |
| OrdinaryMixed | 10000 | 100 | 1743.25 / 2276.58 / 2964.56 | 1645.84 / 1784.07 / 2056.02 | -30.65% |
| OrdinaryMixed | 10000 | 1000 | 2173.98 / 2631.81 / 3009.99 | 2204.14 / 2610.66 / 2837.57 | -5.73% |
| IdJagMixed | 10 | 100 | 16.83 / 26.34 / 50.32 | 19.71 / 42.71 / 53.87 | +7.06% |
| IdJagMixed | 10 | 1000 | 5.56 / 13.67 / 18.68 | 5.90 / 17.53 / 29.79 | +59.46% |
| IdJagMixed | 100 | 100 | 38.30 / 45.11 / 57.50 | 69.01 / 94.61 / 112.27 | +95.27% |
| IdJagMixed | 100 | 1000 | 21.53 / 32.96 / 45.42 | 21.90 / 36.72 / 59.90 | +31.88% |
| IdJagMixed | 1000 | 100 | 204.25 / 292.54 / 410.82 | 194.12 / 219.19 / 289.89 | -29.44% |
| IdJagMixed | 1000 | 1000 | 201.46 / 246.84 / 622.06 | 188.93 / 216.50 / 593.24 | -4.63% |
| IdJagMixed | 10000 | 100 | 1606.07 / 2036.48 / 2610.07 | 1439.83 / 1573.35 / 1885.49 | -27.76% |
| IdJagMixed | 10000 | 1000 | 1955.01 / 2365.50 / 2608.29 | 1886.15 / 2283.74 / 2428.20 | -6.90% |

All 48 windows completed their full scheduled counts: 396,000 requests per revision, **792,000 total, zero errors**, and all rate checks met. Completion throughput was 100 requests/sec for the 100-request windows and 999.851 to 1,000 requests/sec for the 1,000-request windows. Every raw sample count, nearest-rank p50/p90/p99, timing decomposition, source/harness revision, and dependency manifest was independently validated. The largest scheduling-delay p99 was 6,071.162 us; the largest queue-delay p99 was 2,925.805 us. These delays are not included in the execution percentiles above.

The comparison is mixed, not a no-regression result. The largest observed p99 increase is ID-JAG at N=100/100 requests/sec (57.50 to 112.27 us, +95.27%); ordinary-only at the same size/rate increases from 56.63 to 89.48 us (+58.02%). Larger-cache p99 values are generally lower. Both this run and the preceding run show increases in some configurations, so those observations are retained rather than dismissed as noise. Sequential windows on one hosted runner do not establish causality or a universal performance guarantee; profiling or repeated/interleaved measurements are needed before performance acceptance.

Artifact `id-jag-cache-comparison-49892740016` (ID `17044737874`) contains all summaries and raw execution, scheduling, queue, and scheduled-to-completion samples, plus source/harness identities, environments, and dependency manifests. This artifact-backed verification establishes successful workload execution and measured latency, not live-service interoperability or external-cache-provider performance.

## Partitioned-Cache Rate Results, 2026-12-15

[Run 49609352094](https://github.com/hossnrabbit/msal-id-jag-benchmarks/actions/runs/49609352094) completed in 19 minutes 59 seconds using harness `f94d355f9fa4ca26da6511eb734ab8a769846ea7`. Baseline source was `c3fd03f44905abd869cc221909cee480ccfbfe61`; the partitioned SDK was `fddc0225dfe189e89dfa369534ea454c7d7c3564`. Both ran on the same Ubuntu 26.04.1 x64 runner, .NET 10.0.16, SDK 10.0.405, Release configuration, with four workers and the identical security dependency updates documented above.

Each cell is **p50 / p90 / p99 cache-execution latency in microseconds**. N is the number of ordinary tokens in one account. Mixed scenarios add N ID-JAG grants, for 2N entries overall; the new internal split selects only the requested token kind's N-entry partition.

| Cache size N | Requests/sec | Baseline: ordinary only | 1. No ID-JAG tokens | 2. Ordinary lookup, mixed cache | 3. ID-JAG lookup, mixed cache |
| --- | --- | --- | --- | --- | --- |
| 10 | 100 | 12.26 / 26.28 / 46.17 | 11.65 / 24.03 / 46.72 | 11.33 / 25.28 / 47.25 | 12.98 / 25.04 / 46.71 |
| 10 | 1000 | 3.74 / 14.12 / 28.62 | 2.62 / 12.57 / 24.91 | 2.34 / 11.40 / 15.28 | 2.42 / 13.21 / 17.02 |
| 100 | 100 | 25.73 / 30.52 / 47.38 | 25.19 / 29.49 / 46.84 | 25.73 / 30.78 / 47.80 | 27.09 / 32.67 / 49.42 |
| 100 | 1000 | 13.17 / 26.37 / 36.92 | 13.10 / 26.51 / 34.41 | 12.99 / 26.50 / 35.05 | 11.76 / 28.47 / 39.42 |
| 1000 | 100 | 127.29 / 149.00 / 172.30 | 139.32 / 162.55 / 185.60 | 138.39 / 164.23 / 200.99 | 129.59 / 159.00 / 196.22 |
| 1000 | 1000 | 155.66 / 191.06 / 215.64 | 163.30 / 205.50 / 241.05 | 161.88 / 201.60 / 237.39 | 147.32 / 193.58 / 227.36 |
| 10000 | 100 | 1340.09 / 1380.80 / 1646.38 | 1388.47 / 1531.07 / 1711.66 | 1381.25 / 1522.07 / 1774.79 | 1211.42 / 1259.47 / 1498.26 |
| 10000 | 1000 | 1928.90 / 2069.63 / 2460.68 | 1857.13 / 1977.98 / 2433.49 | 1960.97 / 2091.57 / 2493.00 | 1748.58 / 1861.69 / 2288.74 |

All 32 windows completed their full scheduled counts: 132,000 baseline and 396,000 feature requests, **528,000 total, zero errors**. All met the configured rate check. Achieved completion throughput was 100 requests/sec for the 100-request windows and approximately 999.997 to 1,000 requests/sec for the 1,000-request windows.

### Timing Boundaries and Validity

- These are individual-request nearest-rank percentiles, not percentiles of iteration means. Every percentile was independently recomputed from the raw samples.
- The table measures the cache operation from worker start to completion. It excludes scheduling and queue delays, which are retained separately in the artifacts. It does not measure HTTP, public builder overhead, or distributed cache-provider I/O.
- The 5 ms pacer can batch arrivals. Across all windows, the largest scheduling-delay p99 was 6,062.055 us and the largest queue-delay p99 was 2,257.139 us. Those generator/queue costs must not be presented as SDK lookup latency; scheduled-to-completion distributions are also available.
- Windows ran sequentially, with five seconds of rate-matched warmup and 30 seconds of measurement each. This is one hosted-runner observation, not a statistical guarantee across machines or an acceptance threshold.
- The mixed-cache scenarios no longer require copying ordinary and ID-JAG candidates together. However, the data does not show universally lower latency: some feature percentiles remain above baseline. Further investigation is needed before claiming no regression.
- Do not compare these request-rate percentiles directly with the earlier BenchmarkDotNet means or call their differences a controlled before/after partition-speedup experiment; the harness and sampling method differ.

Artifact `id-jag-cache-comparison-49609352094` (ID `16915620435`) contains per-window summaries and raw execution, scheduling, queue, and scheduled-to-completion samples, plus exact source revisions, runtime information, and dependency manifests.

## Lookup/storage BenchmarkDotNet result, 2026-12-11

[Run 48905533758](https://github.com/hossnrabbit/msal-id-jag-benchmarks/actions/runs/48905533758) completed all **24 baseline and 72 feature cases** in 25 minutes 34 seconds, including the setup correctness checks. Harness revision: `5fbee0bf4571843fe29140534cf5f5f1b2818ef7`. Baseline/feature source revisions and matched security updates are the same as the item run. Both sides used one Ubuntu 26.04.1 x64 runner with AMD EPYC 7763, .NET 10.0.16, SDK 10.0.405, Release configuration, and BenchmarkDotNet 0.13.12. This is a different machine from the earlier item run; do not compare absolute timings across those runs.

Artifact `id-jag-cache-comparison-48905533758` (ID `16587605651`) contains the full reports, environments, source identifiers, and adjusted dependency manifests. Positive timing changes below mean slower. Each range covers three matching ordinary-only populations:

| Operation | Mean time change | Reported allocated-byte change per operation |
| --- | --- | --- |
| LookupHitAsync | -2.37% to +4.48% | +8 B in all three cases |
| LookupScopeMissAsync | -2.93% to +5.65% | -56 B to +8 B |
| LookupPartitionMissAsync | -2.45% to +12.47% | 0 B in all three cases |
| LookupComponentMissAsync | -2.41% to +5.10% | +8 B in all three cases |
| LookupCaseVariantAsync | -0.10% to +2.65% | -56 B to +8 B |
| ReplaceAsync | -1.96% to +1.07% | 0 B in all three cases |
| InsertAndRemoveAsync | -0.41% to +3.33% | 0 B in all three cases |
| SerializeCache | -0.55% to +0.77% | 0 B to +412 B |

This broader suite exposes differences that the item-only tests did not: cache hits and component misses consistently report 8 additional allocated bytes per operation. The largest relative timing increase is an absent-partition lookup with one account and ten tokens: 176.23 ns to 198.21 ns (+12.47%, about 22 ns). With 1,000 tokens in one partition, ordinary cache hits increase from 119.376 us to 124.728 us (+4.48%) and component misses from 121.005 us to 127.177 us (+5.10%). These cases have non-overlapping reported confidence intervals. The source of these differences has not been established by profiling; successful benchmark execution is not a no-regression acceptance result.

Feature-only mixed-cache measurements use the same token population for ordinary and ID-JAG requests. Times below are means in microseconds, except the final column in milliseconds. These rows have no pre-feature equivalent:

| Request kind | Accounts / tokens per kind per account | Cache hit (us) | Replacement (us) | Insert + remove (us) | Full serialization (ms) |
| --- | --- | --- | --- | --- | --- |
| Ordinary | 1 / 10 | 3.022 | 3.018 | 3.124 | 0.053 |
| ID-JAG | 1 / 10 | 2.470 | 5.183 | 5.082 | 0.054 |
| Ordinary | 1 / 1000 | 239.147 | 171.680 | 175.368 | 11.070 |
| ID-JAG | 1 / 1000 | 185.403 | 191.551 | 174.968 | 11.036 |
| Ordinary | 1000 / 10 | 13.697 | 13.912 | 13.962 | 152.949 |
| ID-JAG | 1000 / 10 | 13.111 | 16.070 | 15.701 | 173.928 |

The setup log records full-cache serialized sizes. Ordinary-only sizes are identical for baseline and feature. Mixed caches contain twice the entries and per-grant audience/resource metadata; the extra size is not a like-for-like ordinary-token regression. The one-byte difference between the mixed scenarios comes from which synthetic token is replaced during setup.

| Accounts / tokens per kind per account | Ordinary-only bytes | Mixed, ordinary request bytes | Mixed, ID-JAG request bytes |
| --- | --- | --- | --- |
| 1 / 10 | 14,689 | 31,049 | 31,050 |
| 1 / 1000 | 1,454,869 | 3,096,539 | 3,096,540 |
| 1000 / 10 | 14,546,899 | 30,963,599 | 30,963,600 |

These are account-partitioned in-memory access-token cache measurements. They do not measure public request-builder overhead, refresh-token lookup, OBO-specific partitioning, network acquisition, external cache-provider latency, or live authentication. Insertion timing includes its explicit removal cleanup; it is not a standalone insertion latency. Further investigation is needed before claiming unchanged lookup performance.

## Cache-item BenchmarkDotNet result, 2026-12-11

[Run 48882897061](https://github.com/hossnrabbit/msal-id-jag-benchmarks/actions/runs/48882897061) completed successfully in 9 minutes 41 seconds. All 16 baseline cases and 32 feature cases have measured statistics and allocation data.

- Harness: `bd6393e64b7748199a86586cc23458a419e080ee`.
- Baseline SDK source: `c3fd03f44905abd869cc221909cee480ccfbfe61`.
- Feature SDK source: `c5b054e637103e37b1ea212fe91b8d22a75af412`.
- Same Ubuntu 26.04.1 x64 runner, Intel Xeon Platinum 8573C, .NET 10.0.16, SDK 10.0.405 selected by the repository's existing SDK policy, Release configuration, and BenchmarkDotNet 0.13.12.
- Both source revisions use the identical security dependency updates documented above. This is not a measurement of their original vulnerable dependency graphs.
- Artifact: `id-jag-cache-comparison-48882897061` (ID `16573401740`), containing full JSON/CSV/HTML/Markdown reports, environment details, exact commit identifiers, and adjusted dependency manifests.

For the 16 matching ordinary-token cases, positive time deltas mean slower:

| Operation | Mean time change across four cases | Allocated-byte change per operation |
| --- | --- | --- |
| Construct | -1.56% to +0.68% | 0 B in every case |
| Deserialize | -1.33% to +2.34% | 0 B in every case |
| Serialize | -1.20% to +1.37% | 0 B in every case |
| SnapshotClone | -0.40% to +2.47% | 0 B in every case |

The three rows whose reported feature confidence interval is wholly above the baseline interval are deserialization with eight scopes and no additional components (+2.34%), and snapshot cloning with eight scopes without/with components (+1.32%/+2.47%). These are observed increases, not dismissed as measurement noise. This single-run microbenchmark establishes completed measurement and unchanged allocations, not a universal zero-latency-regression guarantee or a pre-agreed acceptance threshold. The 16 feature-only case-sensitive rows have no pre-feature equivalent.

The upstream workflow remains disabled and PR #6313 was not changed by this execution. The initial run `48882158562` failed during NuGet audit before benchmarking; it is not included in these results.

## Earlier preliminary evidence

Earlier dependency-free profiling used the same benchmark bodies, Release SDK assemblies, Windows ARM64, and .NET 10.0.16. It found an ordinary-token allocation regression that was corrected in the product branch. Final allocations and serialized sizes were unchanged in the 16 matched ordinary cases; median timings varied approximately -9% to +12%, too noisy for a formal latency pass.

For a synthetic 1,000-character ID-JAG, the cache refactor reduced serialized item size by 74 bytes without a resource and 41 bytes with a resource, for both one and eight scopes. These preliminary measurements are not a completed BenchmarkDotNet or live-authentication verification gate.