# Manual cache benchmarks

This temporary benchmark branch is independent of the ID-JAG feature PR. It does not modify or enable the existing performance workflow.

## Manual workflow

`.github/workflows/id-jag-cache-benchmarks-manual.yml` has only a `workflow_dispatch` trigger. It has no push, pull-request, or scheduled trigger. The comparison job runs only when both the initiating and rerunning GitHub account are `hossnrabbit`.

- Repository permissions are `contents: read`; checkout does not persist credentials.
- No lab secrets, Azure credentials, repository writes, PR comments, shared cache updates, or `gh-pages` publishing are used.
- The job checks out the harness plus two full SDK commit SHAs from `AzureAD/microsoft-authentication-library-for-dotnet` on the same runner, using the same benchmark bodies and pinned SDK version. It can run from a separate fork without copying SDK branches there.
- `benchmark_suite` selects either the item microbenchmarks or the real cache lookup/storage benchmarks: five warmup iterations, ten measured iterations, and one launch per case.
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

Populations are `(accounts, tokens per account per kind)` = `(1, 10)`, `(1, 1000)`, and `(1000, 10)`. Baseline has ordinary tokens only. The feature adds ordinary requests in a mixed ordinary/ID-JAG cache and ID-JAG requests in that same cache layout. Mixed populations contain twice as many access-token entries; only ordinary-only rows are like-for-like baseline comparisons. Tokens have synthetic approximately 1 KB payloads and an expiry comfortably beyond the cache refresh buffer.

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

This is 24 baseline and 72 feature cases. Setup verifies hits/misses, scope-case behavior, exact entry counts, replacement isolation between token kinds, successful new insertion/removal, and full-cache serialization round trips. It emits serialized cache footprints in the job log. Cache population is fixed during measurement, so insertions cannot silently turn into replacements or grow the cache indefinitely.

The offline smoke entry point compiles the same operation bodies without BenchmarkDotNet and validates every population/scenario using existing SDK binaries. It provides correctness checks, not performance results. The earlier completed run below covers only cache-item operations; it does not contain these new lookup/storage measurements.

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