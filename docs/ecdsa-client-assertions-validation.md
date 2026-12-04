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

Maintainer attribution: based on Bogdan's ECC-only implementation in
[PR #6317](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/pull/6317)
at `a5ad27343eef7cd2238a3d2627dbb244b94c7c6f`.
