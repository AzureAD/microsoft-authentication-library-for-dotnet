# ECDSA client assertion validation

Original implementation base: `79e877d8d9aba77a89ef88507c457b2ba5beb43f`.
Rebased onto `d24101fd1` (PR #6319), which adds .NET 10 while retaining .NET 8.
Consolidated design: Bogdan's ECC-only revision
`a5ad27343eef7cd2238a3d2627dbb244b94c7c6f`. ML-DSA and later dependencies
are excluded; no package references or versions changed.
This is a local validation record, not a declaration of ESTS rollout readiness.
Live P-256 / ES256 client-assertion authentication has passed with a registered
public certificate in one public-cloud tenant on Windows .NET 8, .NET 10 and
.NET Framework 4.8. This does not establish SNI, other-curve, other-cloud or
ECC TLS interoperability.

## Executed builds and tests

Initial validation before the .NET 10 rebase:
Windows `10.0.26300`; SDK `8.0.428`; .NET runtime `8.0.34`.
The installed Framework reports version `4.8.10008`, release key `534296`.

| Asset / consumer | Result |
|---|---|
| Core net462, net472, netstandard2.0, net8.0 Release build | Passed; 0 warnings, 0 errors |
| Combined net8.0 unit tests, .NET 8 / Windows | 258 passed, 0 failed, 0 skipped |
| Combined net472 core through net48 unit tests / Windows | 264 passed, 0 failed, 0 skipped |
| net462 core in isolated net48 test output, assertion/extensibility/cryptography suites | 167 passed, 0 failed, 0 skipped |
| net462 substitution with the broader PoP suite included | 261 passed, 3 failed; transport expectations compiled for net472 do not apply to net462 |
| net8.0 consumer compiled against main, unchanged binary with updated net8.0 core | 4 RSA baseline requests; 16 updated RSA/EC requests passed |
| net8.0 consumer compiled against main's netstandard2.0 core, unchanged binary with updated netstandard2.0 core | 4 RSA baseline requests; 16 updated RSA/EC requests passed |
| Android build under the pinned .NET 8 SDK | Blocked: `NETSDK1147`, Android workload missing for this SDK |
| iOS / macOS | Not built or executed locally |
| Linux / OpenSSL, clean local .NET 8 container | 257 passed, 0 failed, 1 skipped (Windows-only CNG test) |
| Registered P-256 / ES256 certificate, live ESTS / Windows .NET 8 | Passed; identity-provider token followed by a cache hit |

The two consumers each exercise the unchanged default, bool, options and
dynamic-callback certificate APIs. Updated runs use RSA, P-256, P-384 and
P-521; signatures are independently verified and HTTP is mocked. Each
consumer binary's hash stayed unchanged across its same-asset DLL replacement.
This is representative binary compatibility evidence, not an exhaustive
downstream application audit.

The net462 result is **not execution on a .NET Framework 4.6.2 installation**.
It proves that the net462 asset compiles against that API surface and executes
on the installed newer Framework. Older Windows and Framework installations
remain untested.

The broad net462 substitution run exposed three existing native-mTLS transport
expectation mismatches, not assertion-signing failures: the two dSTS rows of
`MtlsPop_WithUnsupportedNonTenantedAuthorityAsyncForDsts_ThrowsException` and
the B2C row of `MtlsPop_NonAadAuthorityAsync`. The unchanged
`build/platform_and_feature_flags.props` enables `SUPPORTS_MTLS` for net472
but not net462; `SimpleHttpClientFactory` consequently throws
`NotSupportedException` before the expected transport/service error.
The broad run is retained as a failed result, not reported as green.
The separate 167-test assertion-focused run excludes the PoP suite and passes.

Local Framework test discovery initially failed loading `System.Memory` in
the test adapter. `RunConfiguration.DisableAppDomain=true` allowed the suites
to execute without repository dependency changes. A pre-existing transitive
`System.Formats.Asn1` / netcoreapp3.1 warning appears while building the Desktop
test dependency; the four core assets build warning-free.

### Portable fixture deployment follow-up

The ECC fixture and the existing certificate suites selected by Linux CI now
use portable `DeploymentItem` paths. Five declarations in four test files
were corrected; production signing and transport behavior were not changed.
After cleaning and rebuilding the Windows test outputs, the combined suites
passed again: 258 tests on .NET 8 and 264 on Framework, with no failures or skips.

A fresh local Linux SDK container, excluding all host `bin`, `obj` and
`TestResults` directories, passed 257 tests with no failures and one expected
Windows-only CNG skip. It used SDK 8.0.427 and runtime 8.0.33. No tests were
removed from the combined filter. The separately reported proxy-dependent
transport failures were not reproduced in this container; the fixture fix
does not claim to resolve those transport differences.

The container could not reach the NuGet v3 service index. Restore instead used
the existing local package cache as an offline feed, with NuGet audit disabled
for that invocation only. No repository dependency or feed configuration changed.

### .NET 10 rebase follow-up

After rebasing onto PR #6319, validation used SDK `10.0.404` and .NET runtime
`10.0.15` on the same Windows host. The retained .NET 8 runtime is `8.0.34`.

| Rebased asset / test | Result |
|---|---|
| Combined assertion / certificate / cryptography / PoP unit suites, net8.0 | 258 passed, 0 failed, 0 skipped |
| Same unit suites, net10.0 | 258 passed, 0 failed, 0 skipped |
| Same unit suites, net48 consuming net472 | 264 passed, 0 failed, 0 skipped |
| Repository live P-256 E2E, net10.0 | 1 passed; identity-provider token followed by a cache hit |
| Repository live P-256 E2E, net48 | 1 passed; identity-provider token followed by a cache hit |
| New E2E without provisioning, net10.0 and net48 | 1 inconclusive per target; no live request |

The shared E2E source is included by the existing integration projects:
main now targets .NET 10, and the linked Framework project targets net48.
No duplicate .NET 10 test or integration-project retargeting is needed.
Modern certificate loading uses `X509CertificateLoader`; the Framework path
retains its existing PFX constructor. Named-curve validation reads the
certificate parameters because legacy CNG exports can omit the curve OID.
The new test and both integration builds passed without warnings; the unit
build retains main's permitted legacy certificate/API obsolescence warnings.
The changed GitHub workflow passes actionlint 1.7.7 and the Linux pipeline YAML
parses successfully. Linux and mobile execution were not repeated after this
rebase.

## Curve x credential mode x runtime/OS matrix

**Tested** in the runtime columns below means real signing and mocked token
requests, not service authentication. Live evidence is listed separately in
the final column. **Consumer** means the smaller unchanged-binary consumer
coverage above, not the full unit suite.

| Curve | Credential mode | Windows net8.0 / net10.0 | Windows net472 and net462 on installed Framework | Windows netstandard2.0 on .NET 8 | Linux | Live ESTS / TLS |
|---|---|---|---|---|---|---|
| P-256 / ES256 | SendX5C false and true | Tested | Tested | Consumer | Tested | Registered certificate passed; SNI / TLS not run |
| P-384 / ES384 | SendX5C false and true | Tested | Tested | Consumer | Tested | Blocked |
| P-521 / ES512 | SendX5C false and true | Tested | Tested | Consumer | Tested | Blocked |
| P-256 / ES256 | Bearer-over-mTLS | Not run | Not run | Not run | Not run | Blocked |
| P-384 / ES384 | Bearer-over-mTLS | Assertion and selected certificate tested; mocked transport | Same | Not run | Mocked transport | Blocked |
| P-521 / ES512 | Bearer-over-mTLS | Not run | Not run | Not run | Not run | Blocked |

Mocked `SendX5C=false` testing alone is not proof of an uploaded-credential
registration; `SendX5C=true` testing is not proof that SNI policy accepted the
chain. The live P-256 result is limited to the tested registered-certificate
configuration. No broader cloud, ring, first/third-party application, ADFS or
other provider support is inferred.

| Behavior / key source | Executed coverage |
|---|---|
| Static overloads, options, dynamic callbacks, completion and caller ownership | All three curves; both SendX5C settings where applicable |
| PFX import and ordinary platform-generated keys | All three curves on Windows modern/legacy runs and Linux .NET 8 / OpenSSL |
| Non-exportable persisted Windows software CNG key | P-256; repeated signing succeeds and private export is rejected |
| Certificate store, other KSPs, HSM, KeyGuard/VBS | Not exercised; software CNG and OpenSSL are not evidence for these providers |
| Client credentials, OBO, authorization code, explicit and silent confidential refresh | P-256 mocked requests; incoming OBO assertion remains unchanged |
| Certificate-backed custom claims and request-level assertion claims | P-384; default claims and cryptographic verification retained |
| RSA-to-EC retry and certificate-associated token cache | RSA to P-384, with and without bearer-over-mTLS; callback counts and both cache entries verified |
| External `WithClientAssertion` JWT | Supplied P-521 assertion remains byte-for-byte unchanged |
| Subject key versus issuer signature | EC subject signed by RSA issuer; RSA subject signed by EC issuer; both authority thumbprint policies |
| Rejection and encoding | Actual secp256k1 key, implicit/explicit EC parameters, ECDH-only usage, missing private key, injected provider failures and wrong-size signatures |
| Leading-zero scalar preservation | Fixed public-only fixtures for all three curves, verified against their public keys |
| Signature verification | Real assertions and controlled fixtures verified in tests, including tampered-message negatives; no per-signature production re-verification |
| Raw JSON / size boundaries / RSA compatibility | Bogdan's ECC-only regression file retained unchanged; raw nested/duplicate claims, ASCII/UTF-8 size boundaries, RSA 1024/2048 and both RSA policies |
| RSA policy / fallback / shared helper | Existing certificate, extensibility, cryptography and PoP suites; RSA helper still rejects EC |

## Reproduction and CI

Run from the repository root:

```powershell
dotnet build src\client\Microsoft.Identity.Client\Microsoft.Identity.Client.csproj -c Release

$filter = 'FullyQualifiedName~ClientAssertionCryptoAgilityTests|FullyQualifiedName~ConfidentialClientWithCertTests|FullyQualifiedName~CryptographyTests|FullyQualifiedName~ConfidentialClientApplicationExtensibilityTests|FullyQualifiedName~PoPTests'
dotnet test tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -c Release -f net8.0 --filter $filter
dotnet test tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -c Release -f net10.0 --filter $filter
dotnet test tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -c Release -f net48 --filter $filter -- RunConfiguration.DisableAppDomain=true
```

Initial local restores used `-p:RestoreSources=https://www.nuget.org/api/v2/`.
The .NET 10 follow-up restored from the existing local package cache as an
offline feed, with NuGet audit disabled for that invocation. No repository
feed configuration was changed.

Unit regression tests are in the existing `Microsoft.Identity.Test.Unit` project and are
discovered by the existing Windows unit-test templates. The existing Linux
.NET 8 and .NET 10 unit-test steps include the combined suites. The ECC-only
all-target workflow from PR #6317 is included, with combined test filters and additional
test/fixture path triggers. It runs both .NET 8 and .NET 10 assertion tests,
builds desktop and .NET 10 Android targets on Windows, and builds .NET 10 iOS
on macOS with the same pinned Apple workload and Xcode selection as main.
Remote CI has not been triggered for this combined local implementation; Bogdan's earlier green run
is not evidence that these additional changes passed remote CI.
The non-exportable CNG case explicitly reports inconclusive off Windows;
that skip must not be counted as provider support.

### Live P-256 registered-certificate E2E

`ClientCredentialsTests.WithEcdsaCertificate_TestAsync` uses the unchanged
`.WithCertificate(certificate)` API against live ESTS. It checks ES256,
`x5t#S256`, the absence of `x5c`, and a cryptographically valid 64-byte JOSE
signature before sending the request. The first result must come from the
identity provider; a second call must return the same token from the cache
without another token request. No resource API is called.

Provision a dedicated public-cloud application with the P-256 public
certificate registered, then supply these environment variables securely:

| Variable | Value |
|---|---|
| `MSAL_ECDSA_E2E_CLIENT_ID` | Dedicated application's client ID |
| `MSAL_ECDSA_E2E_TENANT_ID` | Application's tenant ID |
| `MSAL_ECDSA_E2E_CERTIFICATE_PATH` | Path to a password-protected PFX containing the matching P-256 private key |
| `MSAL_ECDSA_E2E_CERTIFICATE_PASSWORD` | PFX password, supplied through protected configuration |

The scope is `https://vault.azure.net/.default`, matching the existing
certificate client-credentials test. Never commit the PFX or password.
These settings are separate from `LabAuth`, `CERTIFICATE_LOCATION` and
`CERTIFICATE_PASSWORD`; do not replace the shared RSA/bootstrap credential.

```powershell
$filter = 'FullyQualifiedName=Microsoft.Identity.Test.Integration.HeadlessTests.ClientCredentialsTests.WithEcdsaCertificate_TestAsync'
dotnet test tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.NetCore.csproj -c Release -f net10.0 --filter $filter
dotnet test tests\Microsoft.Identity.Test.Integration.netfx\Microsoft.Identity.Test.Integration.NetFx.csproj -c Release -f net48 --filter $filter -- RunConfiguration.DisableAppDomain=true
```

With all four variables absent, the test reports inconclusive before loading
credentials or contacting the network. Partial configuration, an incorrect
curve, and live authentication errors fail the test. CI execution requires
separate protected credential provisioning; this change does not install
trust roots, register applications, or grant permissions.

## External answers required before release

The team's statement that ESTS already supports ECC is the service premise.
It does not establish a profile-by-mode deployment matrix. None of the
following unresolved answers is a reason to block deterministic development;
they do block a complete release/E2E claim.

| Question | Owner role | Evidence / remaining answer |
|---|---|---|
| ES256, ES384, ES512 release subset? | ESTS crypto | ES256 passed for the tested app; no broader curve rollout claim |
| SNI, uploaded certificates, first/third-party apps? | ESTS application authentication | Registered P-256 credential passed; SNI and broader app coverage remain unverified |
| Clouds, authorities, endpoints, rings? | ESTS deployment owners | One public-cloud tenant's v2 token endpoint passed; no extrapolation to other deployments or ADFS |
| Exact thumbprint headers and x5c representation / chain? | ESTS protocol owners | SHA-256 x5t#S256 without x5c accepted for P-256; retained leaf-string x5c still needs live SNI evidence |
| EC certificate, curve, issuer chain, accessible key? | OneCert / PKI and test-app owner | Matching P-256 credential and public registration validated; SNI provisioning remains outstanding |
| Required PFX/store/KSP/OpenSSL/HSM sources? | PKI/provider owners and MSAL | Local PFX, software CNG and Linux OpenSSL evidence; required release sources unconfirmed |
| Bearer-over-mTLS in first release? | ESTS TLS and MSAL | Mocked assertion/certificate association only; independent TLS and assertion E2E needed |
| RSA-to-EC rollover resources? | Test-app / lab owner | Mocked callback/retry/cache rollover passes; service-enabled rollover resource needed |

**Compatibility conclusion:** this change automatically enables supported
ECDSA client assertions for certificates supplied through existing MSAL APIs.
Existing RSA credentials retain their current signing behavior. No application
source changes are required for the supported certificate path. Provisioning,
registration, private-key access, provider/service enablement and TLS support
remain separate deployment requirements.
