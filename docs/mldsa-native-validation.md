# Native ML-DSA certificate signing

MSAL supports certificate-based ML-DSA-44, ML-DSA-65, and ML-DSA-87 client
assertions through the platform's .NET cryptography provider. The certificate
must expose an associated ML-DSA private key, and the runtime and provider must
support signing with it. MSAL does not export the key, provide a software
signing fallback, or downgrade to RSA/ECDSA. Unsupported access or signing
fails the assertion and prevents the token request.

The signing algorithm is selected from the subject public-key algorithm and
parameters. The certificate issuer's signature algorithm does not select the
client-assertion algorithm. Existing RSA, ECDSA, thumbprint, `x5c`, and assertion
serialization behavior remains separate.

```csharp
using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
    pfxPath, passwordFromSecretStore, X509KeyStorageFlags.EphemeralKeySet);

var app = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithAuthority(authority)
    .WithCertificate(certificate)
    .Build();

var result = await app.AcquireTokenForClient(scopes).ExecuteAsync();
```

Keep the certificate alive while the application can use it. For callback
credentials, the certificate returned for a request must remain alive through
signing. A native signing log event indicates only the signing outcome; token
service acceptance is a separate result.

## Validation

The scripts below require an installed native provider with ML-DSA support.
`test-mldsa.ps1` runs focused unit tests and treats unavailable ML-DSA support
as a failure. The package tests build a nonshipping package, exercise the
consumer on the selected target frameworks, and independently verify emitted
signatures with OpenSSL.

```powershell
dotnet restore tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj -p:INCLUDE_MOBILE_AND_LEGACY_TFM=
dotnet restore tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.NetCore.csproj -p:INCLUDE_MOBILE_AND_LEGACY_TFM=
.\build\mldsa\test-mldsa.ps1 -TargetFramework net8.0,net10.0
.\build\mldsa\test-mldsa-package.ps1 -OutputDirectory artifacts\mldsa-package-local
```

`test-mldsa-package.ps1` invokes the installed-package consumer and its
independent signature checks; it also checks package and publish outputs for
MSAL-owned native crypto assets. The Windows provider lane additionally tests
the legacy Framework targets. Linux validation runs on a provider image that
has ML-DSA enabled. Do not treat an unexecuted operating-system/runtime lane as
passing.

The package suite also checks RSA/PS256 and ECDSA/ES256 signatures, a synthetic
503-to-success STS retry followed by a cache hit, and publication beneath a
directory whose name contains `symcrypt`. The absence check rejects matching
assets inside the published output, not names in its parent directories.

### Local validation of the cleanup

On Windows 11 x64 build 26300, SDK 10.0.405 and runtime 10.0.16, the focused
native provider suite passed 339 cases targeting net48 and 333 cases each
targeting net8.0 and net10.0, without skips. All 36 package cases passed,
including installed-package consumer builds and execution for net462, net472,
net8.0 and net10.0. Framework target execution uses the installed Framework
runtime; it does not establish support on the original 4.6.2/4.7.2 runtimes.

The package consumer restored into a fresh cache using the local NuGet package
cache as its dependency source because NuGet.org TLS access failed. NuGet audit
was disabled for these local runs; vulnerability auditing was not validated.
Linux, Windows Server and authorized live ESTS lanes were not executed.

### Supplied-credential live validation

The live category accepts a configuration object or an array of credentials,
and requires every configured credential on net10.0, net8.0, net462 and net472.
It checks the certificate-associated private key, outgoing assertion signature
and algorithm, successful token response, result certificate SHA-256 thumbprint,
and a subsequent cache hit. ES384 and ML-DSA-87 live rows are explicitly
disabled with an explicit MSTest skip reason pending service acceptance and reliable
test-slice routing. P-256 live rows and all native signing regression tests
remain enabled. The runner requires every enabled case to pass, permits only
the exact configured disabled rows, and rejects an entirely disabled suite.
Disabled cases are not reported as live successes or replaced by mocks.

The existing Key Vault installation template now accepts additional leaf
credentials. The native E2E stage uses the existing `AuthSdkResourceManager`
connection and `msidlabs` vault, installs into `LocalMachine\My` using
`Import-PfxCertificate`, and reads certificates by exact thumbprint.
The same installer supports `CurrentUser\My` for local execution. Temporary
PFX files are restricted to the installing identity and removed after import.
ML-DSA credentials are stored as PFX secrets, not Key Vault managed certificates.
No private material is included in test reports.

On December 11, 2026 (UTC), all three supplied credentials were downloaded
from that vault and installed locally on Windows 11 build 26300. Native-only
package `99.0.0-native-live.1` was exercised against the authorized ESTS tenant
using `WithCertificate(certificate)` and the Key Vault `.default` scope.

| Supplied certificate | Assertion | Four-runtime live result |
| --- | --- | --- |
| ECDSA P-256 | ES256 | 4/4 token acquisitions, HTTP 200, certificate metadata and cache checks passed |
| ECDSA P-384 | ES384 | 4/4 requests rejected by ESTS with HTTP 401 / AADSTS5002738 |
| ML-DSA-87 | ML-DSA-87 | 4/4 requests rejected by ESTS with HTTP 401 / AADSTS5002738 |

All twelve cases loaded their private keys and verified native assertion
signatures before sending real token requests. The rejection means the
service does not accept the assertion algorithm; its response listed
`RS256, HS256, ES256`. No downgrade or alternative signing API was used.
The local runtimes were .NET 10.0.16, .NET 8.0.34 and the installed .NET
Framework runtime for the net462/net472 consumers. The package regression
suite passed 36/36 cases; the focused native suite passed 339/333/333 cases
on net48/net8.0/net10.0, including mixed issuer/subject algorithm coverage.

These are local results, not Windows Server CI results. The existing E2E job
targets the Server 2022 `MSIV2` agent in `MSALMSIV2` and Server 2025
`ManagedIdentityVM` in `MISEManagedIdentity`, validating their OS builds.
At investigation time, the Server 2022 agent was offline. Service-side
acceptance of ES384 and ML-DSA-87 and execution of both Server lanes remain
release validation blockers.

A subsequent retry supplied the requested `dc` routing query parameter on
every token POST. All eight ES384/ML-DSA-87 cases still failed; response headers
showed differing regions and builds. The newer WUS3 response advertised
ML-DSA-87 but not ES384, so ML-DSA acceptance on the exact requested instance
was not established. A routed P-256 control passed token and cache checks.
The explicit live-test disabling above was applied after these investigations.
The subsequent enabled-suite run passed all four P-256 cases and reported
exactly eight explicitly disabled rows; no disabled credential sent a token
request. These skips do not establish ES384 or ML-DSA-87 service acceptance.

## Disposable test credentials

`new-mldsa-validation-fixtures.ps1` can generate encrypted PFX fixtures using
an ML-DSA-capable OpenSSL installation. Supply
`MSAL_MLDSA_TEST_PASSWORD` through an approved secret store, not as a command
line argument. These short-lived fixtures are for local acceptance tests only;
never publish their private keys or use them as production credentials.

Live token-endpoint validation is opt-in and requires an authorized application,
registered public certificate, accepting authority, and matching private
credential. It performs a fresh request, verifies the outgoing assertion before
forwarding it, and does not report a live success unless the token endpoint
returns a token. No application registration or external credential provisioning
is performed by these scripts.
