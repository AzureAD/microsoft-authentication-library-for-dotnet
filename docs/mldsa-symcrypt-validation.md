# ML-DSA certificate signing: acceptance guide

Use the existing certificate API for ML-DSA-44, -65 or -87. MSAL selects the
algorithm from the certificate, tries its native key first, and never downgrades
to RSA/ECDSA. The native implementation is on `main`; this change adds fallback.
**SymCrypt assets here are nonshipping validation assets, not an available
shipping-package dependency.** Do not publish the validation packages.

## Assertion ownership and decision lifetime

Design recorded before the ownership refactor:

- `JsonWebToken` creates the claims payload once. The application-owned platform
  `CommonCryptographyManager` resolves immutable signing metadata, builds the
  matching header and complete JWS input, signs, and owns the RSA compatibility
  retry. Metadata contains no manager, delegate, virtual signing or retry policy.
- PS256 retries RS256 only for the existing `CryptographicException` contract.
  The retry rebuilds `alg` and the thumbprint header but reuses the exact payload.
  Device authentication retains its independent explicit RSA/RS256 operation.
  The existing RSA provider cache is unchanged.
- The manager owns an ML-DSA signer. Each operation reacquires and disposes the
  certificate-associated key; the application retains ownership of its certificate.
  Static and callback credentials converge after request-specific resolution,
  including service retries and the existing mTLS preflight reuse.
- Only an eligible exception from actual native `SignData` permits same-key
  SymCrypt signing of unchanged bytes. Loading/access, permission, malformed-key,
  disposal and cancellation failures are not capability probes. Export policy
  remains provider-owned. SymCrypt owns loading, import validation and cleanup,
  never JWT policy.
- **Backend-decision caching is intentionally not enabled for the currently
  supported bindings.** The portable `MLDsa` surface exposes an algorithm, not a
  stable provider/binding generation. CNG exposes a provider and key name, but
  those identify a mutable named key, not a capability generation. A certificate
  reference or thumbprint does not detect reset/reimport or provider replacement.
  Ephemeral/OpenSSL keys and netstandard cannot supply a portable stable identity.
  Treating a capability exception as a permanent OS limitation is not justified.
  No speculative cache or test-only identity is promoted into product policy.
- Thus every signing operation remains native-first, including after successful
  fallback, policy changes, ESTS failures and concurrent requests. There is no
  retained key, exception, JWT, cache entry, global lock or publication race.
  Concurrent operations may repeat native probes. A future cache requires an
  independently validated binding/capability generation and explicit invalidation;
  warm direct-adapter timings are only an upper-bound opportunity, not evidence
  that a safe cache was implemented.
- Native-module initialization is separate: the existing process-wide `Lazy`
  retains initialization failures. Fix deployment and restart after a load/ABI
  failure; retrying a request does not retry failed native initialization.

The internal cryptography interface remains the platform/test boundary for
hashing, PKCE, certificate assertions and device RSA. Algorithm-specific assertion
dispatch is not an interface API. No public API/configuration changes are needed.

## A. Native signing

These are verified environments, not a promise of general platform support:

| Host and provider | Runtime / MSAL asset | Acceptance boundary |
| --- | --- | --- |
| Windows 11 x64 (build 26300) and Server 2025 x64, Microsoft Software Key Storage Provider with ML-DSA support | .NET 8/10; net462/net472 consumers on installed Framework 4.8.1 | Certificate loading and native signing for all three variants. This does not establish support on Framework 4.6.2/4.7.2 runtimes. |
| Same Windows host/provider | Explicitly selected netstandard2.0 asset on .NET 8/10 | Native signing, including a CNG key whose export policy is `None`. |
| Debian 13 x64, OpenSSL 3.5.7 (ownership-refactor run; earlier run used 3.5.10) | .NET 10, including the explicitly selected netstandard2.0 asset | Certificate loading and native signing for all three variants. |

Install the required runtime/provider before loading the credential. For local
validation use the .NET 10 SDK, .NET 8 runtime, and an ML-DSA-capable OpenSSL.
The existing setup scripts obtain pinned tools/assets; they do not install a
certificate provider. A usable private key and an accepting, authorized token
endpoint are separate prerequisites.

```csharp
using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
    pfxPath, passwordFromSecretStore, X509KeyStorageFlags.EphemeralKeySet);
var app = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithAuthority(authority)
    .WithCertificate(certificate)
    .WithLogging((level, message, pii) =>
    {
        if (!pii && message.Contains("ML-DSA signing backend="))
            Console.WriteLine(message);
    }, LogLevel.Info, enablePiiLogging: false)
    .Build();
var result = await app.AcquireTokenForClient(scopes).ExecuteAsync();
```

The informational event `backend=Native; outcome=success` identifies native
signing, not token-service acceptance. A cached token does not sign again.
`WithCertificate(callback, CertificateOptions)` uses the certificate returned
for that request; keep the certificate alive while the application uses it.

Run the existing required tests from the repository root, using fresh output
directories and already-restored dependencies:

```powershell
.\build\mldsa\get-symcrypt-validation-assets.ps1
$openssl = .\build\mldsa\get-mldsa-validation-openssl.ps1 -OutputDirectory artifacts\mldsa-tools
.\build\mldsa\test-mldsa.ps1 -TargetFramework net48,net8.0,net10.0 -OpenSsl $openssl
.\build\mldsa\test-mldsa-package.ps1 -OutputDirectory artifacts\mldsa-package-local -OpenSsl $openssl
```

Package cases invoke the existing `tests\devapps\MlDsaValidation` consumer and
verify native and fallback signatures with OpenSSL. Fresh-process cases check
that assembly/application construction, certificate configuration, RSA, ECDSA
and successful native ML-DSA signing do not load SymCrypt.

## B. Automatic SymCrypt fallback

Fallback is eligible **only** when signing with an already accessible native key
throws `NotSupportedException` (including `PlatformNotSupportedException`) or
`CryptographicException` with `NTE_NOT_SUPPORTED` (`0x80090029`). Permission errors,
other provider errors and token-service rejection do not trigger it.

The same certificate-associated key must already permit private-key export.
MSAL calls the owning provider, never changes export policy, and verifies the
imported SymCrypt key against the certificate. It signs the complete JWS input
with pure ML-DSA and empty context. There is no application fallback switch.

Look for `backend=SymCrypt; outcome=success` and `nativeHResult` in the same MSAL
log event. The existing live runner verifies the assertion with the native public
key before sending it; `verifiedFallback=PASS` is separate from `liveEsts=PASS`.
Fallback failures preserve both causes in an `AggregateException`; safe reports
bound traversal to five entries and include stage codes/HRESULTs/Win32 codes,
not provider messages, keys, assertions or tokens.

The normal non-PII signing outcome event also includes an allowlisted `fallback`
stage, `fallbackHResult`, `nativeCode` and `win32` numeric fields. This is product
logging, not just the validation application's JSON report. Both signing causes
remain available even when a formatter follows only `InnerException`.

The package regressions explicitly **inject** a native capability failure to
exercise automatic fallback, verify the signature, check the exact packaged
module path and prove initialization reuse. Explicit adapter invocations are
also labeled separately. Neither proves naturally occurring fallback; that has
not been demonstrated. Signing failure prevents the token POST.

The netstandard2.0 reference surface lacks `MLDsaCng`, so its optional CNG-policy
precheck is excluded. Its export call still goes through the owning provider;
denied export remains a failure. Consumer tests force the installed netstandard
assembly and assert its target-framework attribute and package hash.

## C. Unsupported boundaries

| Situation | Expected result |
| --- | --- |
| Certificate/PFX loading or private-key access fails before signing | Fallback cannot repair it. Server 2022 and the tested Debian image on .NET 8 failed here; no signing support is claimed for those combinations. |
| MSAL net462 asset | SymCrypt fallback throws `NotSupportedException` before native loading or private-key export. Native ML-DSA, RSA and ECDSA remain available where the runtime/provider supports them. |
| Export denied or unsupported | Failure, even if native signing reported an eligible capability failure. |
| Missing asset, failed load, incompatible exports/ABI, failed import/sign | Distinct `mldsa_symcrypt_*` error codes; no algorithm downgrade. |
| macOS, Windows ARM, other Linux distributions | Not established by executed tests. Packaged ARM64 assets do not establish support. |
| Shipping package | Official fallback packaging/approval remains outstanding; pinned validation binaries do not establish shipping availability. |
| Current live-service evidence | Native signature verified, but ESTS rejected the supplied credential with HTTP 401 / `AADSTS5002738`. An accepting authorized slice and matching registration remain external prerequisites. |

Supported validation fallback assets are exercised on Windows x64 and the
specified glibc Linux x64 host. net472 Framework hosting and modern folder /
single-file publishing use trusted absolute paths. SymCrypt loads lazily only at
fallback, never merely because a certificate is configured.

### Package ownership and deployment footprint

`build/mldsa/symcrypt-validation.targets` is MSAL-owned, opt-in, nonshipping
validation packing. `Microsoft.Identity.Client.SymCrypt.Validation.targets`
supplies the validation package's Framework copy shim. Neither file is supplied
by an approved SymCrypt NuGet dependency. The inspected official
`microsoft/SymCrypt` v103.13.0 release supplies native archives and notices;
public NuGet search found only the unverified third-party `SymCryptNative`
103.4.2, not a verified replacement for this ABI. No substitution was made.

Before removing these validation targets, the package owner must supply the
approved artifact and verify dependency graph, RID layout, ABI/exports, Framework
copying, restore/publish behavior and servicing. Lazy *loading* does not remove a
transitive package's download, deployment, license or servicing footprint for
Azure SDK consumers. Ordinary MSAL packages still exclude these validation assets.

## D. Provision, replace and verify a credential

Use the existing fixture generator on an ML-DSA-capable OpenSSL host. It generates
all three variants, encrypted PFX files and public certificates; each self-signed
certificate is valid for **two days**. These are disposable acceptance credentials,
not a production certificate lifecycle. Supply `MSAL_MLDSA_TEST_PASSWORD` from an
approved secret store in the process environment, never a command-line literal.

```powershell
$fixtures = Join-Path $env:TEMP ("msal-mldsa-" + [guid]::NewGuid().ToString('N'))
.\build\mldsa\new-mldsa-validation-fixtures.ps1 -OutputDirectory $fixtures -OpenSsl $openssl
& $openssl x509 -in "$fixtures\ML-DSA-44.cert.pem" -noout -dates -fingerprint -sha256
& $openssl x509 -in "$fixtures\ML-DSA-44.cert.pem" -outform DER -out "$fixtures\ML-DSA-44.cer"
```

For -65/-87 substitute the corresponding filename. The generator deletes its
intermediate encrypted private-key file and refuses to overwrite an existing
fixture. An expired certificate requires a fresh directory, new generation and
registration of the new public certificate; changing a local filename is not
rotation.

1. An authorized operator must register the replacement **public** `.cer` with
   the intended application's certificate credentials in a test environment that
   explicitly accepts that ML-DSA variant. Confirm the application ID, authority,
   thumbprint and validity. If the registration/service rejects ML-DSA, stop;
   generating a certificate does not supply that missing prerequisite.
2. Deliver its matching encrypted PFX and password through the existing approved
   trusted-agent secret process, or install the credential in `LocalMachine\My`
   with the required key access. Do not grant export permission just to make a
   denied fallback pass. Never upload the private credential as a test artifact.
3. Configure the existing runner below and perform a fresh token request (not
   merely a cached-token check). Require successful assertion verification,
   `liveEsts=PASS`, then `cache=PASS`. Only after replacement succeeds should the
   authorized operator retire the old public credential/private-key access.

No app-registration changes or external provisioning are performed by these
scripts. For CI, the existing templates use:

| Setting | Required configuration |
| --- | --- |
| `RunMlDsaIntegration=true` | Existing capable Windows agent plus required Debian 13 container job; fork PRs excluded. Generates disposable fixtures, publishes strict TRX and deletes PFX files. Windows executes 59 package cases; Linux executes 19 applicable package cases and the real provider suite, including explicit netstandard single-file consumption. |
| `RunMlDsaE2E=true` | Authorized **non-PR** run only; keep false until accepting service and credentials exist. Missing prerequisites fail enabled runs. |
| Endpoint | `MldsaE2EAuthority`, `MldsaE2EClientId`, `MldsaE2EScope` |
| Certificate selection | Choose the compile-time `mldsaE2ECredentialSource` parameter: `secureFile` for the existing authorized `MldsaE2ESecureFile` plus secret `MldsaE2EPfxPassword`, or the default `store` for `MldsaE2EThumbprint` in `LocalMachine\My`. All pipeline entry points forward this parameter. Keep `MldsaE2EAlgorithm` and `MldsaE2ESendX5C` as existing variables. `DownloadSecureFile@1` supplies its returned path; no leftover VM PFX is assumed. A runtime variable cannot control template inclusion. |
| Designated backend | Set `MldsaE2EExpectedBackend=SymCrypt` for natural-fallback acceptance. Native success fails that case. net462 is not selected for this explicitly unsupported fallback scenario; all three remaining targets are required. No injected provider is used in E2E. |

During rotation update the existing approved secure file/password or thumbprint
together, preserving the public-registration match. Do not expand secure-file
authorization or enable a disabled pipeline queue. Rerun the same E2E cases on
the replacement before its two-day expiry.

For local authorized E2E, use `LiveValidation.Configuration` in the existing
consumer: set `Algorithm`, `Authority`, `ClientId`, `Scopes`, `SendX5C`, and either
`PfxPath` plus `PasswordEnvironmentVariable`, or `Thumbprint`/`StoreLocation`.
Point `MSAL_MLDSA_LIVE_CONFIG` to that local JSON and set
`MSAL_MLDSA_E2E_ALGORITHM`. Supply the password only in the named environment
variable, then run:

```powershell
.\build\mldsa\test-mldsa-integration.ps1 -Layer E2E `
  -ArtifactDirectory artifacts\mldsa-package-local\artifact `
  -OutputDirectory artifacts\mldsa-live-replacement
```

Use the current commit's TRX and safe attachments for acceptance. A disabled E2E
stage, successful local signatures or earlier-head CI is not live-service proof.

## E. Local signing measurements

The ownership-refactor candidate was measured on Windows 11 x64 build
26300.9911, with ML-DSA-44, ten warmup calls and 500 measured calls per mode on
the **same manager**. These are local signing latency/allocation measurements,
not token-network latency or a statistically controlled performance guarantee.

| Runtime | Native success (ms / bytes per sign) | Injected capability failure + SymCrypt | Direct adapter, not a cache |
| --- | --- | --- | --- |
| .NET 10 | 4.714 / 26,376 | 5.755 / 35,560 | 5.900 / 33,049 |
| .NET 8 | 3.788 / 28,224 | 4.613 / 37,592 | 4.938 / 35,024 |

No latency benefit from bypassing the probe was demonstrated in this run.
Other hosts/runs can show a benefit; binding safety, not a universal performance
claim, is the reason for the conservative cache disposition.
The direct-adapter comparison allocated about 2.5 KB less per call, but does
not implement or justify a safe backend cache. All 510 injected calls per
manager still attempted native signing. Concurrent calls and a second manager
likewise did not reuse a backend preference.

Fresh-process installed-package probes measured first adapter initialization
plus reflection/signing at 14.32 ms / 21,536 bytes on .NET 10, 16.20 ms /
21,712 bytes on .NET 8, and 50.61 ms on the net472 consumer running installed
Framework 4.8.1 (allocation not measured there). No HTTP was included.
Warm cached-SymCrypt measurements are **not applicable**: backend-decision
caching was intentionally rejected for the currently unidentifiable bindings.
The separate native-module initialization is reused.
