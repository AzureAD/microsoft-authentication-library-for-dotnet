# ECDSA client assertion validation

## Tests and local commands

Run commands from the repository root with its pinned SDK.

- Unit coverage: [ClientAssertionCryptoAgilityTests.cs](../tests/Microsoft.Identity.Test.Unit/PublicApiTests/ClientAssertionCryptoAgilityTests.cs)
  and [ClientCredentialWithCertTest.Ecdsa.cs](../tests/Microsoft.Identity.Test.Unit/PublicApiTests/ClientCredentialWithCertTest.Ecdsa.cs),
  alongside the existing certificate, extensibility, cryptography and PoP suites.
- Live coverage: `ClientCredentialsTests.WithEcdsaCertificate_TestAsync` in
  [ClientCredentialsTests.NetFwk.cs](../tests/Microsoft.Identity.Test.Integration.netcore/HeadlessTests/ClientCredentialsTests.NetFwk.cs),
  shared by the .NET 10 and .NET Framework integration projects.

Focused unit runs (.NET Framework requires Windows):

```powershell
$filter = 'FullyQualifiedName~ClientAssertionCryptoAgilityTests|FullyQualifiedName~ConfidentialClientWithCertTests|FullyQualifiedName~CryptographyTests|FullyQualifiedName~ConfidentialClientApplicationExtensibilityTests|FullyQualifiedName~PoPTests'
dotnet test tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -c Release -f net8.0 --filter $filter
dotnet test tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -c Release -f net10.0 --filter $filter
dotnet test tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -c Release -f net48 --filter $filter -- RunConfiguration.DisableAppDomain=true
```

## Live ES256 configuration

Register a P-256 public certificate on a dedicated public-cloud application
and supply the matching private key in a password-protected PFX:

| Environment variable | Value |
|---|---|
| `MSAL_ECDSA_E2E_CLIENT_ID` | Application's client ID |
| `MSAL_ECDSA_E2E_TENANT_ID` | Application's tenant ID |
| `MSAL_ECDSA_E2E_CERTIFICATE_PATH` | Path to the PFX containing the matching P-256 private key |
| `MSAL_ECDSA_E2E_CERTIFICATE_PASSWORD` | PFX password, supplied through protected configuration |

```powershell
$filter = 'FullyQualifiedName=Microsoft.Identity.Test.Integration.HeadlessTests.ClientCredentialsTests.WithEcdsaCertificate_TestAsync'
dotnet test tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.NetCore.csproj -c Release -f net10.0 --filter $filter
dotnet test tests\Microsoft.Identity.Test.Integration.netfx\Microsoft.Identity.Test.Integration.NetFx.csproj -c Release -f net48 --filter $filter -- RunConfiguration.DisableAppDomain=true
```

The test uses `.WithCertificate(certificate)` and
`https://vault.azure.net/.default`. It verifies ES256, `x5t#S256`, no `x5c`,
and a valid 64-byte signature before the real token request. The first result
must come from the identity provider; the second must reuse the cached token
without another token request.

With all four variables absent, the test reports inconclusive before network
access. Partial configuration, an incorrect curve or authentication failure
fails the test. Use protected CI settings; do not commit credentials or replace
shared `LabAuth`, `CERTIFICATE_LOCATION` or `CERTIFICATE_PASSWORD` provisioning.

The live test uses a registered P-256 certificate. SNI, other-curve live
authentication and ECC TLS were not exercised by that test.

## Azure DevOps CI

The [PR pipeline](../build/pipeline-pullrequest.yaml) includes
[template-build-and-run-all-tests.yaml](../build/template-build-and-run-all-tests.yaml),
which selects the complete Windows unit-test assemblies for .NET Framework,
.NET 8 and .NET 10. The shared
[test route](../build/template-run-all-tests.yaml) includes
[template-run-unit-tests.yaml](../build/template-run-unit-tests.yaml).
These Windows routes run full suites, not the focused local filter above.

[template-build-and-prep-automation.yaml](../build/template-build-and-prep-automation.yaml)
and [template-restore-build-libsandsamples.yaml](../build/template-restore-build-libsandsamples.yaml)
enable mobile compilation.
[template-build-net8-mobile.yaml](../build/template-build-net8-mobile.yaml)
and [build-net8-mobile.ps1](../build/build-net8-mobile.ps1) build and package
the retained .NET 8 Android/iOS assets. These steps compile/package mobile
assets rather than execute device-runtime tests.

[template-test-on-linux.yaml](../build/template-test-on-linux.yaml) retains
the expanded .NET 8 and .NET 10 assertion, certificate, cryptography and PoP
filters alongside managed-identity RSA tests.

## Recorded results

Snapshot checked on 2026-12-04 for commit `6050a57a755daf65ee729cdb464f633e39e7a702`
(`6050a57a7` below). Local runs used the worktree subsequently committed at
that revision. CI links report job status for that revision; individual
credential-dependent ES256 test execution in CI was not inspected.

| Revision | Run | OS / runtime | Result |
|---|---|---|---|
| `6050a57a7` | Local focused units | Windows 10.0.26300 / .NET 8.0.34 | 258 passed |
| `6050a57a7` | Local focused units | Windows 10.0.26300 / .NET 10.0.15 | 258 passed |
| `6050a57a7` | Local focused units | Windows 10.0.26300 / .NET Framework 4.8 | 264 passed |
| `6050a57a7` | Local live ES256 E2E | Windows / .NET 10 and Framework 4.8 | 1 passed per target |
| `6050a57a7` | Local unconfigured E2E | Windows / .NET 10 and Framework 4.8 | 1 inconclusive per target |
| `6050a57a7` | ADO full unit suites | Windows 2022 / Framework, .NET 8, .NET 10 | Successful checks: [Framework](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145317422791), [.NET 8](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145316403454), [.NET 10](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145316650091) |
| `6050a57a7` | ADO integration jobs | Windows 2022 / Framework and .NET 10 | Successful checks: [Framework](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145315417237), [.NET 10](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145320954671) |
| `6050a57a7` | ADO Linux integration job | Ubuntu 22.04 / .NET 10 integration; .NET 8 and .NET 10 unit selections | [Successful check](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145312781346) |
| `6050a57a7` | Overall ADO PR pipeline | Windows and Linux test jobs; mobile build steps | [Successful check](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/runs/145320967857) |

The 258/264 totals are focused local results, not full ADO suite totals.

Maintainer attribution: based on Bogdan's ECC-only implementation in
[PR #6317](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/pull/6317)
at `a5ad27343eef7cd2238a3d2627dbb244b94c7c6f`.
