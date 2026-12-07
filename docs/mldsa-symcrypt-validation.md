# ML-DSA certificate signing: acceptance guide

Use the existing certificate API for ML-DSA-44, -65 or -87. MSAL selects the
algorithm from the certificate, tries its native key first, and never downgrades
to RSA/ECDSA. The native implementation is on `main`; this change adds fallback.
**SymCrypt assets here are nonshipping validation assets, not an available
shipping-package dependency.** Do not publish the validation packages.

## A. Native signing

These are verified environments, not a promise of general platform support:

| Host and provider | Runtime / MSAL asset | Acceptance boundary |
| --- | --- | --- |
| Windows 11 x64 (build 26300) and Server 2025 x64, Microsoft Software Key Storage Provider with ML-DSA support | .NET 8/10; net462/net472 consumers on installed Framework 4.8.1 | Certificate loading and native signing for all three variants. This does not establish support on Framework 4.6.2/4.7.2 runtimes. |
| Same Windows host/provider | Explicitly selected netstandard2.0 asset on .NET 8/10 | Native signing, including a CNG key whose export policy is `None`. |
| Debian 13 x64, OpenSSL 3.5.10 | .NET 10, including the explicitly selected netstandard2.0 asset | Certificate loading and native signing for all three variants. |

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
.\build\get-symcrypt-validation-assets.ps1
$openssl = .\build\get-mldsa-validation-openssl.ps1 -OutputDirectory artifacts\mldsa-tools
.\build\test-mldsa.ps1 -TargetFramework net48,net8.0,net10.0 -OpenSsl $openssl
.\build\test-mldsa-package.ps1 -OutputDirectory artifacts\mldsa-package-local -OpenSsl $openssl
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

## D. Provision, replace and verify a credential

Use the existing fixture generator on an ML-DSA-capable OpenSSL host. It generates
all three variants, encrypted PFX files and public certificates; each self-signed
certificate is valid for **two days**. These are disposable acceptance credentials,
not a production certificate lifecycle. Supply `MSAL_MLDSA_TEST_PASSWORD` from an
approved secret store in the process environment, never a command-line literal.

```powershell
$fixtures = Join-Path $env:TEMP ("msal-mldsa-" + [guid]::NewGuid().ToString('N'))
.\build\new-mldsa-validation-fixtures.ps1 -OutputDirectory $fixtures -OpenSsl $openssl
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
| `RunMlDsaIntegration=true` | Existing capable `MISEManagedIdentity` / `ManagedIdentityVM` agent; fork PRs excluded. Generates disposable local fixtures, publishes strict TRX and deletes PFX files. |
| `RunMlDsaE2E=true` | Authorized **non-PR** run only; keep false until accepting service and credentials exist. Missing prerequisites fail enabled runs. |
| Endpoint | `MldsaE2EAuthority`, `MldsaE2EClientId`, `MldsaE2EScope` |
| Certificate selection | `MldsaE2EAlgorithm`, `MldsaE2ESendX5C`, plus either `MldsaE2EPfxPath` and secret `MldsaE2EPfxPassword`, or `MldsaE2EThumbprint` in `LocalMachine\My` |

During rotation update the existing approved PFX path/password or thumbprint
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
.\build\test-mldsa-integration.ps1 -Layer E2E `
  -ArtifactDirectory artifacts\mldsa-package-local\artifact `
  -OutputDirectory artifacts\mldsa-live-replacement
```

Use the current commit's TRX and safe attachments for acceptance. A disabled E2E
stage, successful local signatures or earlier-head CI is not live-service proof.
