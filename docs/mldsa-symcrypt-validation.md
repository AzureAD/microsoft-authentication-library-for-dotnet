# ML-DSA signing with the Wilson SymCrypt package

MSAL retains native-first certificate signing and delegates explicit SymCrypt
operations to `Microsoft.IdentityModel.SymCrypt`. The dependency chain is:

```text
Microsoft.Identity.Client
  -> Microsoft.IdentityModel.SymCrypt
    -> Microsoft.Native.Cryptography.SymCrypt.SymCrypt
```

The upstream work is [Wilson PR #3703](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/pull/3703).
It uses the published native preview
`103.13.1-git4862cabd.166581233`. A published native preview is not a published
Wilson package or approval to release MSAL with this dependency.

## Ownership and behavior

MSAL tries the actual certificate's .NET/OS/provider key first, on every operation.
`MLDsa.IsSupported` alone cannot establish that a particular provider key can
sign. Fallback remains limited to `NotSupportedException` (including
`PlatformNotSupportedException`) or `CryptographicException` with HRESULT
`0x80090029` (`NTE_NOT_SUPPORTED`). Permission, keyset, cancellation, disposal,
and certificate-acquisition failures must not trigger fallback.

MSAL owns certificate/key lifetime, provider export policy, expanded-private-key
export, pinning and zeroization, certificate/public-key matching, JWT construction,
logging, and error mapping. Before requesting private bytes it imports the public
key through Wilson, so missing native assets fail without private export.
The original provider performs private export exactly once; MSAL clears the
temporary buffer even when export or import fails. It never forces exportability,
reconstructs protected keys, or substitutes another credential.

Wilson's `SymCryptSigningKey` owns native loading, platform/RID and ABI checks,
native key handles, import/export, signing, verification, and handle disposal.
MSAL imports the expanded private key with `ImportPrivateKey`, compares
`ExportPublicKey()` against the certificate, then calls `SignData`.
Wilson does not choose between platform signing and SymCrypt.

MSAL's token/cache/HTTP behavior, RSA/ECDSA paths, KeyAttestation, and existing
`WindowsNativeLibrary` are unchanged. No public MSAL API is added.
The net462 and mobile targets do not reference Wilson or enable this fallback.

| Failure | Preserved MSAL error code |
| --- | --- |
| Platform | `mldsa_symcrypt_platform` |
| Architecture | `mldsa_symcrypt_architecture` |
| AssetMissing | `mldsa_symcrypt_asset_missing` |
| NativeLoad | `mldsa_symcrypt_native_load` |
| Abi | `mldsa_symcrypt_abi` |
| Provider export | `mldsa_symcrypt_export` |
| KeyImport / PublicKeyExport / certificate mismatch | `mldsa_symcrypt_key_import` |
| Signing | `mldsa_symcrypt_signing` |

Original native and fallback causes remain available. Diagnostic messages use
stage codes and numeric errors, not private keys, assertions, or provider text.

## Dependency and release gates

`IdentityModelSymCryptVersion` is intentionally unset until a real Wilson version
can be selected. Default restore/build is therefore blocked in this draft; do not
silently replace the missing version with an invented production release.

Local packages whose version contains `-symcrypt-validation.` require
`SymCryptNonShippingValidation=true`. With that opt-in, MSAL packing requires an
explicit `*-mldsa-validation.*` package version, including `--no-build` packing.
Validation packages must never be published.

MSAL and Wilson's managed packages must not embed SymCrypt binaries. Native assets
flow through the ordinary NuGet dependency, without custom copy targets. A
consumer can exclude that path using:

```xml
<PackageReference Include="Microsoft.Identity.Client"
                  Version="SELECTED_MSAL_VERSION" ExcludeAssets="native" />
```

RSA/ECDSA and platform-supported ML-DSA remain usable without those binaries.
An eligible fallback then fails cleanly before private export or an additional
token POST. Exclusion is per dependency path: another direct/transitive reference
can bring native assets back. Use fresh output directories when checking exclusion
and re-enablement; stale output files are not removed by changing NuGet metadata.

## Local validation

Use an actual locally packed Wilson nupkg built from the upstream change, not a
project reference. The examples below use caller-selected paths and version
variables. Run from the repository root with .NET 8 and 10 SDK/runtime support;
Windows Framework execution uses the installed Framework runtime.

```powershell
$wilsonPackage = 'PATH_TO_LOCAL_WILSON_NUPKG'
$wilsonVersion = 'VERSION_FROM_THAT_NUPKG'
$source = 'https://api.nuget.org/v3/index.json'
$artifact = Join-Path $PWD 'artifacts\wilson-package'
$consumer = Join-Path $PWD 'artifacts\wilson-consumer'

.\build\mldsa\prepare-managed-validation-package.ps1 `
    -WilsonPackage $wilsonPackage -Version '99.0.0-mldsa-validation.local1' `
    -OutputDirectory $artifact -DependencySource $source

dotnet restore tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj `
    --configfile "$artifact\NuGet.Config" `
    "-p:IdentityModelSymCryptVersion=$wilsonVersion" `
    -p:SymCryptNonShippingValidation=true -p:INCLUDE_MOBILE_AND_LEGACY_TFM=

.\build\mldsa\test-mldsa.ps1 -WilsonVersion $wilsonVersion `
    -TargetFramework net48,net8.0,net10.0 -OpenSsl 'PATH_TO_MLDSA_CAPABLE_OPENSSL'

dotnet restore tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.NetCore.csproj `
    --configfile "$artifact\NuGet.Config" `
    "-p:IdentityModelSymCryptVersion=$wilsonVersion" `
    -p:SymCryptNonShippingValidation=true -p:INCLUDE_MOBILE_AND_LEGACY_TFM=

.\build\mldsa\test-mldsa-integration.ps1 -ArtifactDirectory $artifact `
    -OutputDirectory $consumer -DependencySource $source `
    -OpenSsl 'PATH_TO_MLDSA_CAPABLE_OPENSSL'
```

The package scripts require fresh directories, record package hashes, and restore
the consumer into a fresh cache. Unit validation requires native prerequisites,
rejects skipped cases, and independently verifies six fallback signatures through
OpenSSL. The Framework test host disables AppDomain isolation; its test project
uses NuGet runtime asset selection rather than manual native-file copying.

The retained integration matrix requires 66 Windows or 21 Linux cases. It covers
installed public token APIs with captured HTTP, same-key injected fallback,
native exclusion/re-enablement on the MSAL reference, negative deployment,
native laziness, package ownership, and nonshipping gates. Windows additionally
covers Framework hosting. Private-key failure injection exists only in the
consumer test harness, never in the product.

Integration fixtures are generated for the test and cleaned up. Live E2E is a
separate, explicitly configured layer; passing local integration is not evidence
of live token-service acceptance. Do not retain PFX files, passwords, private
keys, assertions, or tokens in reports or build artifacts.

## Qualification boundaries

Report evidence against the exact MSAL/Wilson package hashes and native version.
Results from the earlier `MLDsa`-accepting Wilson API or archive-injected native
assets do not qualify the current `SymCryptSigningKey` dependency chain.

Before removing draft/release gates, select the actually published Wilson
version and validate clean intended-feed restores, package auditing and signing,
native exclusion, and supported deployment targets. Local Windows execution is
not Windows Server 2022/2025 qualification. Portable Linux execution does not
qualify every distribution, ARM64, NativeAOT, or single-file deployment. No local
development-signed Wilson package establishes production signing readiness.
