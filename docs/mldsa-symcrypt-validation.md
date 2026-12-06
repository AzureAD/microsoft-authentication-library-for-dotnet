# ML-DSA native-first signing and SymCrypt validation

`WithCertificate(X509Certificate2)` selects ML-DSA-44/65/87 from the certificate's
subject public-key OID, independently of its issuer algorithm. It first uses the
certificate-associated native key. Only `NotSupportedException` or
`NTE_NOT_SUPPORTED` permits internal SymCrypt fallback, and only if that same key
can be exported under its existing policy. There is no RSA/ECDSA downgrade,
replacement signer, customer-managed DLL loading, or runtime asset download.

This remains **draft, nonshipping validation**. Native-only work overlaps
[#6317](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/pull/6317);
reconcile that change before merging #6322. A focused fallback delta can follow
when the native change is merged.

## Three test layers

| Layer | Test ownership | Execution and contract |
| --- | --- | --- |
| Functional/unit | `ClientAssertionMlDsaTests`, excluding `MlDsaProvider`, plus existing crypto-agility/RSA/ECDSA tests | Ordinary PR unit jobs; deterministic policy/error tests do not require ML-DSA support. |
| Provider/package/hosting integration | `MlDsaProvider` unit cases and `MlDsaPackageTests` (`MlDsaIntegration`) | Named **ML-DSA Integration** stage; strict provider runner and 62 individually discoverable package/deployment/hosting cases, published as TRX. Required cases cannot skip. |
| Real E2E | `MlDsaEndToEndTests` (`MlDsaE2E`) | Separate **ML-DSA E2E** stage; four target cases using an authorized real credential, actual token exchange, and subsequent cache hit. Enabled runs fail missing configuration or service rejection. |

The one small `tests/devapps/MlDsaValidation` consumer explicitly references only
the built MSAL package. MSTest owns case enumeration and assertions. Fresh child
processes/AppDomains isolate native loading, including private-bin, shadow-copy,
equivalent absolute paths, outside-bin rejection, missing/corrupt/wrong-architecture
assets, and preserved loader errors. Project-reference tests alone cannot verify
package dependency delivery or Framework hosting.

Modern .NET uses the host's documented `NATIVE_DLL_SEARCH_DIRECTORIES`, including
single-file extraction, before the unpacked application layout. Loads remain
absolute-path loads: a bare-name runtime load could fall through to ambient
Unix library search paths. Framework private-bin handling remains separate.
Folder and single-file consumer tests publish real net8/net10 applications,
assert the loaded asset location and independently verify the resulting signature.

The product adapter only binds signing operations. Verification uses BCL/OpenSSL
in package tests; the independent SymCrypt verifier for native live assertions
is confined to the test consumer and keeps assertion input in memory. The minimal
internal diagnostic observer remains fault-isolated and contains no key material.

The injected rejection regression performs a real SymCrypt signature and independent
verification before a simulated HTTP 401. Expected evidence is verified fallback
**PASS**, ESTS **FAIL**, cache **NOT RUN**, and natural fallback **NOT RUN**. It is
not a live token-acquisition success or evidence of naturally occurring fallback.
Live reports likewise record verified automatic fallback before the token response.

## Local prerequisites and commands

Use x64 Windows with a provider that can load the ML-DSA certificate and obtain its
key, .NET 10 SDK, .NET 8 runtime, and .NET Framework 4.8.1. OpenSSL must support
all three ML-DSA variants. Setup helpers acquire hash-pinned official SymCrypt
v103.13.0 assets and a portable OpenSSL when needed; they do not install providers.

```powershell
./build/get-symcrypt-validation-assets.ps1
dotnet restore src/client/Microsoft.Identity.Client/Microsoft.Identity.Client.csproj
dotnet restore tests/Microsoft.Identity.Test.Unit/Microsoft.Identity.Test.Unit.csproj
dotnet restore tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.netcore.csproj
$openssl = ./build/get-mldsa-validation-openssl.ps1 -OutputDirectory artifacts/mldsa-tools
./build/test-mldsa.ps1 -TargetFramework net48,net8.0,net10.0 -OpenSsl $openssl
./build/test-mldsa-package.ps1 -OutputDirectory artifacts/mldsa-package-local -OpenSsl $openssl
```

Use a fresh output directory. `prepare-mldsa-package.ps1` is the shared pack
implementation; `prepare-mldsa-consumer.ps1` checks the artifact and restored-package
hashes and builds all four targets in a clean cache. Local and CI callers use the
same `test-mldsa-integration.ps1` MSTest runner.

`PackageVersion` must have the `mldsa-validation` prerelease label when validation
assets are included. Tests attempt stable and misleading overrides through actual
`dotnet pack`, inspect the validation nupkg, and verify ordinary packages omit the
assets. These packages must not be published to a shipping feed.

## CI and E2E configuration

Normal PR/main YAML includes `template-mldsa-stages.yaml` through the shared
all-tests template. `RunMlDsaIntegration=true` enables the secret-free stage on
the capable existing Server 2025 agent; fork PRs do not run on that self-hosted
agent. The manual pipeline is only another entry point to the same templates.
The PR definition 905 has integration enabled. Definition 922 retains its existing
disabled queue state; its ML-DSA variables are configured without re-enabling CI.
TRX publication fails on missing results or failed cases; JSON/platform/package
hashes are attachments, not substitutes for test results. Generated test PFX files
are deleted and are never published.

`RunMlDsaE2E=false` keeps the external gate explicitly disabled while service-side
acceptance and matching registered credentials are unavailable. E2E is never enabled
for a PR run. For an authorized non-PR run, provision a credential through an approved
trusted-agent process and configure `MldsaE2EAuthority`, `MldsaE2EClientId`,
`MldsaE2EScope`, `MldsaE2EAlgorithm`, `MldsaE2ESendX5C`, and either
`MldsaE2EPfxPath` with secret `MldsaE2EPfxPassword`, or `MldsaE2EThumbprint`
in the LocalMachine store. No existing secure-file authorization is expanded by
this change. Enabling the stage without these prerequisites fails setup.

For a local E2E run, provide the consumer's safe JSON configuration path in
`MSAL_MLDSA_LIVE_CONFIG`, its algorithm in `MSAL_MLDSA_E2E_ALGORITHM`, and the
password only in the configuration's named process environment variable. Invoke
`test-mldsa-integration.ps1 -Layer E2E` with the same package artifact and a fresh
output directory. Never commit PFX files, passwords, assertions, tokens, or raw
service responses.

## Support boundaries and evidence

| Environment | Recorded result; not a shipping-support claim |
| --- | --- |
| Server 2025, Framework 4.8.1, .NET 8/10 | Native and explicit SymCrypt package signing and Framework hosting succeeded. |
| Server 2022, Framework 4.8, .NET 8/10 | PFX loading failed with `NTE_BAD_ALGID` before key access/MSAL signing. SymCrypt cannot repair this earlier failure. |
| Supplied live credential | Correct native signature; ESTS returned HTTP 401 / `AADSTS5002738` (unsupported JWT algorithm). Matching app registration and an accepting authorized slice remain prerequisites. |
| Natural automatic fallback | Not demonstrated. Explicit SymCrypt and injected capability failures are distinct evidence. |
| Shipping fallback packaging | Blocked on approved official package integration. Pinned validation assets are not a shipping dependency. |

Framework targets `net462` and `net472` execute on the installed Framework; they
are not evidence of execution on Framework 4.6.2 or 4.7.2. macOS is outside this
validation matrix.

Historical server evidence is retained in
[build 1735714](https://identitydivision.visualstudio.com/IDDP/_build/results?buildId=1735714)
and the
[pre-review evidence record](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/a7156197e7cf9428c9f26231941fdf1302959d67/docs/mldsa-symcrypt-validation.md).
Use each current PR run's named stages, TRX and attachments for current-commit
results; historical successes do not validate later changes.
