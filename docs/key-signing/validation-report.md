# Executed evidence and remaining gates

## Recorded run

This is a **partially validated client prototype**, not a production or
service-interop completion claim. The successful local run used version
`4.61.0-keysigning.3ca24aaf.5`, with evidence under
`artifacts\keysigning\4.61.0-keysigning.3ca24aaf.5`.
Base: `0c7f4d5f9bd70a9ac2fee4847ce9e05543c3de8f`.
Date: 2026-12-03. Windows build 26300, x64 host; SDK 10.0.404; .NET 10.0.15.
The net472 executable ran on installed .NET Framework 4.8.10008, **not an
independently installed pristine 4.7.2 runtime**.

| Evidence level | Actual result |
|---|---|
| Core pack | All five existing non-mobile TFMs packed |
| New integration suite | 40 passed, zero failed/skipped on each of net472 and net10.0 |
| Legacy selected regressions | 393 passed, zero failed, one existing non-Windows-only test skipped on each of net48, net8.0 and net10.0 |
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

Earlier failed development runs are not acceptance evidence. The final run's
`test-results\` and `report.json` identify the successful results.
The recorded validation ran before the prototype source was committed: its local
package repository metadata identifies the baseline commit, not the subsequent
prototype commit. This branch contains the prototype sources; checking out the
baseline alone does not reproduce them. Packages and raw run artifacts remain local.

## Frozen-core evidence

| Asset | SHA-256 before and after independent provider/consumer builds |
|---|---|
| net472 | `CEF4FD44BC20B37E55D1D69836C00D1CDBBC542A6569778ECC8AB0F44105B44B` |
| net10.0 | `642D9ABC611147BC87EB51E3E7164EADE63081D6F19058BAF490ACBD1C8E9551` |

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
| net462 | 1,329,664 | 1,336,320 | 6,656 |
| net472 | 1,330,688 | 1,337,344 | 6,656 |
| netstandard2.0 | 1,283,584 | 1,290,240 | 6,656 |
| net8.0 | 1,291,264 | 1,297,920 | 6,656 |
| net10.0 | 1,321,472 | 1,328,128 | 6,656 |

The baseline core nupkg is 2,893,672 bytes; the prototype is 2,912,565 bytes
(+18,893). Core necessarily grows by the generic abstraction and protocol path,
but its framework asset set and every dependency group/version are unchanged.
No companion, BCL crypto, PQC implementation or optional native asset is added
to default core dependencies.

The companion nupkg is 22,660 bytes and the platform-backend nupkg 13,991 bytes.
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
| PS256, RSA-3072 | Yes | 384 | 2,790 | 3,033 |
| RS256, RSA-4096 | Yes | 512 | 3,547 | 3,790 |
| ML-DSA-44 | No | 2,420 | 3,703 | 3,946 |
| ML-DSA-44 | Yes | 2,420 | 11,215 | 11,458 |
| ML-DSA-65 | No | 3,309 | 4,888 | 5,131 |
| ML-DSA-65 | Yes | 3,309 | 15,368 | 15,611 |
| ML-DSA-87 | No | 4,627 | 6,646 | 6,889 |
| ML-DSA-87 | Yes | 4,627 | 20,822 | 21,065 |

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
