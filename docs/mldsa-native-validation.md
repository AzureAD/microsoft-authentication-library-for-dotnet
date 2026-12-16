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

## ECDSA and composite client assertions

ECDSA certificates select `ES256` (P-256), `ES384` (P-384), `ES512` (P-521),
or `ES256K` (secp256k1) through the existing `WithCertificate(certificate)`
API. The named curve is checked by OID; a 256-bit key alone does not identify
P-256 or secp256k1. Each requires support from the native provider.

Composite client assertions use the same `WithCertificate(certificate)` API.
The certificate must have its private key associated by the platform certificate
provider (for example, when loading a PFX):

```csharp
using Microsoft.Identity.Client;
// The application retains ownership of the certificate.
var app = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithAuthority(authority)
    .WithCertificate(certificate)
    .Build();
```

| Subject key | JWT `alg` | BCL `CompositeMLDsaAlgorithm` |
| --- | --- | --- |
| ML-DSA-44 + ECDSA P-256 | `ML-DSA-44-ES256` | `MLDsa44WithECDsaP256` |
| ML-DSA-65 + ECDSA P-256 | `ML-DSA-65-ES256` | `MLDsa65WithECDsaP256` |
| ML-DSA-65 + ECDSA P-384 | `ML-DSA-65-ES384` | `MLDsa65WithECDsaP384` |
| ML-DSA-87 + ECDSA P-384 | `ML-DSA-87-ES384` | `MLDsa87WithECDsaP384` |

.NET 10's composite private-key certificate accessor is not implemented.
On Windows, MSAL instead signs through the certificate's associated CNG handle,
supporting ephemeral PFX handles and persisted provider keys without exporting
private material. This requires a composite-capable Windows CNG provider.
Other platforms require a working runtime certificate accessor; .NET 10 currently
reports platform-not-supported there. MSAL does not provide a software fallback.

MSAL checks the subject algorithm, absent AlgorithmIdentifier parameters, and
assertion-signing key usage. It signs the complete JWS input with an empty context
and verifies the signature against both certificate public-key components before
sending it. The native provider implements the combiner. No separate key,
algorithm-selection API, or MSAL experimental feature switch is required.

When KeyUsage is present, DigitalSignature or NonRepudiation is required.
Permitted CA/CRL bits may accompany those usages but cannot replace them;
encryption/agreement usages remain rejected, matching pure ML-DSA.

The .NET `CompositeMLDsa` API still carries diagnostic `SYSLIB5006`, and the
[JOSE composite algorithm specification](https://datatracker.ietf.org/doc/html/draft-ietf-jose-pq-composite-sigs-07)
is an Internet-Draft. Consumers that directly use the BCL type must account for
that upstream diagnostic. The implementation supports these four draft JOSE
identifiers; it does not claim that the wire format is a finalized JOSE RFC.
ML-DSA-87 + P-521 remains unsupported for client assertions: native cryptographic
support and an X.509 OID alone do not define its JWT `alg` value. That combination
is absent from the referenced JOSE draft and requires an agreed protocol identifier
before it can be enabled; it is not mapped to `ML-DSA-87-ES384`.
See the [.NET certificate accessor](https://github.com/dotnet/runtime/blob/v10.0.16/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/X509Certificate2.cs#L1121-L1137)
for the private-key association restriction.

Keep the certificate alive until all requests using the application have finished.
The existing dynamic certificate callback can return a replacement certificate
with its own private key without reconfiguring the application. This support is
for JWT assertions; it does not establish composite TLS client-authentication support.

The focused unit suite includes real BCL composite signatures verified using a
separately imported public key and mocked token HTTP responses. Its composite
signing tests run when `test-mldsa.ps1` can create an ephemeral composite CNG key.
Windows providers reporting an unsupported algorithm produce a warning instead;
other probe failures fail the lane. A run without composite CNG is not evidence
of native composite signing. Portable profile, key-usage and public-only rejection
tests run on both Windows and Linux.

The suite probes secp256k1 key generation separately. If the provider reports
the curve is unsupported, only `RequiresSecp256k1` tests are excluded. NIST
curves and portable ES256K profile and no-fallback checks remain mandatory.
The historical package and live results below predate these additions and do
not establish composite package or token-service acceptance.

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
