# Executed evidence and remaining gates

## Recorded run

This is a **partially validated client prototype**, not a production or
service-interop completion claim. The successful local run used version
`4.61.0-keysigning.3ca24aaf.6`, with evidence under
`artifacts\keysigning\4.61.0-keysigning.3ca24aaf.6`.
Base: `0c7f4d5f9bd70a9ac2fee4847ce9e05543c3de8f`.
The API correction started at the unchanged reviewed prototype head
`8f8c0126293adee1ee011db183ad361719f5efb4`; it did not restart from the baseline.
Date: 2026-12-03. Windows build 26300, x64 host; SDK 10.0.404; .NET 10.0.15.
The net472 executable ran on installed .NET Framework 4.8.10008, **not an
independently installed pristine 4.7.2 runtime**.

| Evidence level | Actual result |
|---|---|
| Core pack | All five existing non-mobile TFMs packed |
| Corrected integration suite | 52 passed, zero failed/skipped on each of net472 and net10.0 |
| Legacy selected regressions | 393 passed, zero failed, one existing non-Windows-only test skipped on each of net48, net8.0 and net10.0 |
| Compiler/source compatibility | 23 existing call forms and five method groups compile against uniquely versioned baseline and corrected packages on both consumer targets; six provider call forms and two provider method groups compile against corrected packages |
| Existing default-literal ambiguity | `WithCertificate(certificate, default)` produces CS0121 against both baseline and corrected packages, with per-target diagnostic logs |
| Binary compatibility | Unchanged baseline-compiled consumer runs against the exact frozen corrected core on each target, preserving five method-group targets and six legacy private-key validation outcomes |
| Individual outcome gate | Eight synthetic cases passed; a skipped individual outcome with aggregate notExecuted=0 is rejected and retains its name/reason |
| Real RSA | 2,048/3,072/4,096-bit cases, PS256 and RS256; separate public-only certificate; non-exportable CNG custody case |
| Real ECDSA | ES256, ES384 and ES512 with fixed-width JOSE signatures |
| Real ML-DSA | 44/65/87, with and without leaf x5c, on both executed targets |
| Independent ML-DSA verification | Complete captured JWS input verified by existing Git OpenSSL 3.5.9, separately from .NET/CNG |
| Controlled HTTP | MSAL builds actual assertions and request bodies; token responses are synthetic |
| Packed legacy consumer | Core-only application executed on both targets, with no optional KeySigning or BCL crypto assembly |
| Packed new consumers | RSA, ML-DSA-65 and independent ES256 modes executed on both targets |
| Cross-family binary proof | Independent ES256 provider compiled against packed core only; five hashes unchanged; copied consumer core DLLs matched |
| Linux | Not run: no Linux execution environment available |
| Real Entra | Not run: no approved service configuration supplied |
| NuGet advisory audit | Not run: advisory endpoint unavailable; explicit command-line `-OfflineValidation`, no repository policy changes |
| Formatting | New source checked with the repository formatter; existing-file diagnostics reproduced on the clean baseline and left unchanged |

The skipped existing regression is
`NonWindows_WindowsPersistentCertificateCache_IsNoOp`, whose non-Windows
condition does not apply on this Windows host. It is not a crypto test skip.
The new suite covers rotation under concurrency, service callback retry, bearer
cache bypass, cancellation/release, mutation and invalid signatures, invalid
profiles/binding, reserved/duplicate claims, bounds, unsupported options and
last-setter behavior. Existing certificate/assertion/client-credential/JWT/mTLS
regressions were selected rather than rerunning the whole repository matrix.
The new static registration succeeds with a public-only RSA certificate and
matching external signer. Different-key and same-key/different-leaf mismatches
produce no assertion signing or token HTTP and release their leases. A later
changed leaf also fails under static registration; dynamic rotation retains
matching certificate/signature pairs and exactly-once release on retry and
concurrent attempts. Invalid options/arguments leave an existing credential intact.

After the full run, the two static/dynamic replacement cases were strengthened
to inspect the actual persisted AccessToken entry for a stale `cert_sn` cache
partition and require a second acquisition to hit the bearer cache. Those
targeted cases passed again on each target (two passed, zero failed/skipped);
evidence is under `artifacts\keysigning-api-cache-state-final`. All five frozen product
hashes were rechecked unchanged. Legacy TRX files are under
`artifacts\keysigning-api-legacy`; their individual skipped outcomes were inspected.

Earlier failed development runs are not acceptance evidence. The final run's
`test-results\`, `test-summary.json`, `overload-compatibility.json` and `report.json`
identify the successful results. The externally reported Linux result of 39
passes and one Windows-only skip belongs to the old prototype, not this correction,
and is not reused here.
Validation packages were built from the correction worktree before its commit:
their repository metadata identifies starting head `8f8c0126`, not the later
correction commit. Checking out the .NET 10 baseline alone does not reproduce
them. Packages and raw run artifacts remain local.

## Frozen-core evidence

| Asset | SHA-256 before and after independent provider/consumer builds |
|---|---|
| net472 | `C2CF0E1A156620D4F2515E4F0CBD86160B77D6BA5F23F0A54148835B89653B9C` |
| net10.0 | `7CC65EE443976847A23DD1BCADA79910C688EEBC23D08B5587F085287D3EA481` |

The other three hashes are recorded in `report.json` and both freeze manifests.
Packed net472 consumers selected core `lib\net472`, companion
`lib\netstandard2.0`, and backend `lib\net472`; net10 consumers selected the
corresponding `lib\net10.0` assemblies. Additional win-x86 restore graph entries
are asset-selection metadata, not evidence of executing an x86 test matrix.
Framework/host runtime distinctions must not be inferred from TFM names.

## Package and deployment sizes

All sizes below are bytes. Package sizes include multiple target assets and
metadata, not a single application's deployment.

| Core managed DLL | Baseline | Prototype | Increase |
|---|---:|---:|---:|
| net462 | 1,329,664 | 1,336,832 | 7,168 |
| net472 | 1,330,688 | 1,338,368 | 7,680 |
| netstandard2.0 | 1,283,584 | 1,290,752 | 7,168 |
| net8.0 | 1,291,264 | 1,298,432 | 7,168 |
| net10.0 | 1,321,472 | 1,328,640 | 7,168 |

The uniquely versioned baseline core nupkg is 2,893,983 bytes; the corrected
prototype is 2,914,905 bytes (+20,922). Core necessarily grows by the generic abstraction and protocol path,
but its framework asset set and every dependency group/version are unchanged.
No companion, BCL crypto, PQC implementation or optional native asset is added
to default core dependencies.

The companion nupkg is 22,617 bytes and the platform-backend nupkg 13,998 bytes.
Their selected managed DLL sizes are:

| Consumer | KeySigning DLL | DotNet backend DLL | Additional BCL crypto DLL |
|---|---:|---:|---:|
| net472 | 11,776 | 10,240 | 314,152 |
| net10.0 | 11,264 | 9,728 | None; runtime API |

These are component sizes, not a claim that the net472 opt-in graph grows by
only those DLLs. `Microsoft.Bcl.Cryptography` 10.0.10 also changes selected
transitive support-package versions, including ASN.1/memory support. Companion
netstandard2.0 uses the existing `System.Formats.Asn1` 8.0.1 dependency; core's
own minimum dependency graph remains unchanged. NuGet consumer graphs and copied
assemblies were inspected. Both new packages contain managed lib assets and no
bundled `runtimes\` crypto DLLs.

The core-only packed sample's outputs exclude both KeySigning assemblies and
`Microsoft.Bcl.Cryptography.dll`. It remains independent of the new backend.
There is no Bouncy Castle reference or bundled OpenSSL production dependency.

## Encoded request sizes

The following are observed net10.0 focused-test values, not fixed protocol
constants or service-accepted maxima. `HTTP form` is the complete UTF-8 encoded
form body, including assertion type, client ID, grant and scope fields. Values
vary with certificate encoding, JSON escaping, serial numbers and claims.

| Profile | Leaf x5c | Binary signature | Assertion | HTTP form |
|---|---|---:|---:|---:|
| PS256, RSA-2048 | No | 256 | 812 | 1,055 |
| RS256, RSA-2048 | No | 256 | 812 | 1,055 |
| PS256, RSA-3072 | Yes | 384 | 2,897 | 3,140 |
| RS256, RSA-4096 | Yes | 512 | 3,520 | 3,763 |
| ML-DSA-44 | No | 2,420 | 3,703 | 3,946 |
| ML-DSA-44 | Yes | 2,420 | 11,161 | 11,404 |
| ML-DSA-65 | No | 3,309 | 4,888 | 5,131 |
| ML-DSA-65 | Yes | 3,309 | 15,374 | 15,617 |
| ML-DSA-87 | No | 4,627 | 6,646 | 6,889 |
| ML-DSA-87 | Yes | 4,627 | 20,815 | 21,058 |

Full certificate chains are not implemented or measured. No claim is made about
gateway, proxy or identity-provider request limits. The suite also rejects
oversized assembled assertions after including the encoded signature.

## Remaining release and interoperability gates

Linux .NET 10 runtime/key-loading/signing and independent verification need a
real execution environment. Test the lowest claimed Windows/Framework versions,
ARM64, and any claimed x86 deployment explicitly. AOT, trimming, single-file,
self-contained publication and mobile packaging are not validated by these
framework-dependent console runs. The new public API baselines include mobile
targets, but mobile workloads were not built.

The persisted named-CNG API compiles but has not been exercised with a real
persisted/non-exportable ML-DSA key. No HSM, remote signer or real remote
authorization workflow was executed. The non-exportable custody test uses RSA.
ML-DSA private PFX export occurs only in ephemeral test provisioning, never in
the signing adapters; the acceptance script deletes its three private fixtures.

Actual Entra testing still needs an approved tenant/cloud and token endpoint,
an application registration/public-key or certificate provisioning route that
accepts the exact ML-DSA profile, private-key access, and confirmation of accepted
JOSE identifiers, thumbprint/x5c rules and payload limits. Only then can actual
service errors, correlation IDs and successful acquisition be recorded.
Standards registration and local verification do not establish that contract.

Certificate cache association, full chains, mTLS and assertion FMI are explicit
new-path limitations, not completed features. Public API/security review,
maintainer approval, servicing ownership, package/versioning policy and advisory
auditing remain release gates. No production-readiness claim is made.
