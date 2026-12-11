# Cache-item performance validation

## BenchmarkDotNet cases

`AccessTokenCacheItemBenchmarks` measures construction/key generation, JSON serialization, JSON deserialization, and snapshot cloning. The matrix covers one/eight scopes, absent/present additional key components, and legacy/case-sensitive comparison policy. Setup verifies that JSON and snapshot round trips preserve cache identity. `MemoryDiagnoser` records allocations.

After dependencies have been restored through an approved source:

```powershell
dotnet run --project tests/Microsoft.Identity.Test.Performance/Microsoft.Identity.Test.Performance.csproj --no-restore -c Release -f net10.0 -- --filter "*AccessTokenCacheItemBenchmarks*" --exporters json
```

For a baseline comparison, apply only the benchmark/runner changes to the chosen baseline and set `-p:IdJagScopePolicyEnabled=false`. This compiles the same ordinary-token benchmark bodies against the old constructor and excludes feature-only cases. Compare identical cases, target runtime, configuration, architecture, and machine. Do not compare unlike rows or treat serialized size as allocated memory.

## Preliminary local evidence, 2026-12-11

The normal BenchmarkDotNet gate could not run: packages/restored assets were absent locally, the GitHub benchmark workflow was manually disabled, and the Azure Pipelines definition lookup returned 401. No package restore, alternative feed, workflow enablement, or CI policy change was performed.

A dependency-free profiling driver compiled the same benchmark bodies against separate Release source builds. This is preliminary evidence, **not a BenchmarkDotNet pass or a no-regression guarantee**.

- Ordinary-token baseline: `c3fd03f44905abd869cc221909cee480ccfbfe61`.
- Refactor: `0846a65d2e6704766cef1c74ae2617de036263c0`, followed by the measured ordinary-scope helper fast-path correction in this change.
- Windows ARM64; installed SDK 11.0.100; execution runtime .NET 10.0.16.
- Two-second warm-up per case, nine measurement samples, calibrated iteration counts, isolated processes, and per-thread allocated-byte measurements. A reverse-order run with tiering disabled was also inspected.
- The first comparison exposed a repeatable 32-byte allocation increase in ordinary construction/deserialization/cloning. Separating the legacy constant-comparer helper from the case-sensitive helper removed it.

### Ordinary-token results after the correction

| Measure | Observed result |
| --- | --- |
| Allocated bytes per operation | Unchanged in all 16 matched cases, apart from measurement rounding |
| Serialized bytes | Unchanged in all matched cases |
| Median time | Approximately -9% to +12% versus the warmed baseline; too noisy to establish a formal latency pass |

### ID-JAG serialized-size comparison

Compared with pre-refactor PR commit `a429e931f13d7a5d76b116dacf3f3329dd1e014a`, using a 1,000-character synthetic token and identical identifiers:

| Scopes | Resource present | Before bytes | After bytes | Saved bytes |
| --- | --- | --- | --- | --- |
| 1 | No | 1564 | 1490 | 74 |
| 1 | Yes | 1592 | 1551 | 41 |
| 8 | No | 1648 | 1574 | 74 |
| 8 | Yes | 1676 | 1635 | 41 |

These are serialized cache-item bytes, not retained heap size. The generic case-sensitivity flag preserves matching semantics without storing an ID-JAG token-type URN in each item. Approved BenchmarkDotNet execution remains required before declaring the performance gate complete.