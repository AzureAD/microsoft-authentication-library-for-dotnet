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

## Composite credentials

Composite client assertions have a separate, experimental built-in API:

```csharp
#pragma warning disable SYSLIB5006 // Experimental BCL post-quantum APIs.
using CompositeMLDsa key =
    CompositeMLDsa.ImportEncryptedPkcs8PrivateKey(password, encryptedPkcs8);
using X509Certificate2 certificate =
    X509CertificateLoader.LoadCertificateFromFile(certificatePath);

var app = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithAuthority(authority)
    .WithExperimentalFeatures()
    .WithCertificate(certificate, key, sendX5C: false)
    .Build();

var result = await app.AcquireTokenForClient(scopes).ExecuteAsync();
#pragma warning restore SYSLIB5006
```

`password` and `encryptedPkcs8` must come from the application's approved
credential storage; the certificate must have been issued for that same key.
MSAL constructs the JWT, chooses its algorithm, includes its SHA-256 certificate
thumbprint (and optionally `x5c`), and calls BCL `CompositeMLDsa.SignData` with
an empty context. No signed-JWT callback is needed. The third argument is
required so existing `WithCertificate(certificate, null)` calls remain
unambiguous.

The supported parameter sets are:

| BCL parameter set | Assertion algorithm |
| --- | --- |
| `CompositeMLDsaAlgorithm.MLDsa44WithECDsaP256` | `ML-DSA-44-ES256` |
| `CompositeMLDsaAlgorithm.MLDsa65WithECDsaP256` | `ML-DSA-65-ES256` |
| `CompositeMLDsaAlgorithm.MLDsa65WithECDsaP384` | `ML-DSA-65-ES384` |
| `CompositeMLDsaAlgorithm.MLDsa87WithECDsaP384` | `ML-DSA-87-ES384` |

For a new credential, obtain the key using
`CompositeMLDsa.GenerateKey(parameterSet)`. Use its
`ExportSubjectPublicKeyInfo()` public encoding in the certificate provisioning
process and retain the private key; do not generate another key when loading
the issued certificate. The executable
[`CompositeValidation.cs`](../tests/devapps/MlDsaValidation/CompositeValidation.cs)
demonstrates key generation, PKCS#8 import, creation of a matching short-lived
certificate, and token acquisition through the built-in API. Its issuer is a
local RSA test issuer, not evidence of composite CA/OneCert issuance support.
The import demonstration clears its temporary plaintext private encoding and
never writes it to disk.

MSAL verifies the algorithm and **both public-key components** at configuration
and signing time. It does not export the private key, clone the caller's key, or
dispose either caller-owned object. Keep both objects alive for the application's
signing lifetime. MSAL serializes signing when multiple applications share the
same key object; the caller must coordinate any external use/disposal.
Public-only keys fail signing before the token POST. There is no downgrade or
fallback when the native operation fails.

Network acquisitions retain the signing certificate in completion and service
failure callbacks, and expose its SHA-256 thumbprint through
`AuthenticationResult.CertificateThumbprint256`. That result property uses
uppercase hexadecimal, unlike the assertion's base64url `x5t#S256` header.
Cache hits return no certificate thumbprint and do not invoke the network
completion callback. This diagnostic metadata does not enable mTLS.

### Why the key is supplied separately

In [.NET 10.0.16's X509Certificate2 implementation](https://github.com/dotnet/runtime/blob/v10.0.16/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/X509Certificate2.cs),
`GetCompositeMLDsaPrivateKey()` returns null for non-composite certificates but
unconditionally throws `PlatformNotSupportedException` for a composite
certificate. `CopyWithPrivateKey(CompositeMLDsa)` checks the public key and then
also throws. The BCL backport does not supply that missing association.
Consequently, the existing certificate-only overload cannot retrieve a composite
private key. The new overload accepts the separate key instead of bypassing
the runtime with private-key export or native interop.

[Wilson PR #3596](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/pull/3596)
similarly signs using a supplied/imported `CompositeMLDsa` object. Its composite
signing support does not establish PFX/store private-key access through an
`X509Certificate2`. This MSAL implementation does not add a Wilson dependency.

This API supports **client assertions only**, not composite mTLS, PFX/store key
association, automatic certificate issuance, or service acceptance. Explicit
mTLS requests are rejected before network access. Existing RSA, ECDSA and pure
ML-DSA certificate overloads remain unchanged.

### Composite verification contract

The signature profile follows
[JOSE composite draft -07 section 4](https://datatracker.ietf.org/doc/html/draft-ietf-jose-pq-composite-sigs-07#section-4):
the LAMPS composite construction with an empty application context, the
algorithm-specific label and prehash, and ML-DSA followed by DER-encoded ECDSA.
Older JOSE draft -01 used a different intermediate encoding; it is not the
target profile. These APIs/specifications remain experimental.

The installed-package tests independently rebuild the composite message
representative and verify **both** signature components with OpenSSL, including
negative tests corrupting each component. They exercise generation/import,
thumbprint/`x5c`, retry/cache behavior, Framework/net8/net10 consumers, the forced
netstandard asset, and published/single-file consumers. Unit tests additionally
reject substitution of either public-key component and exercise a signing key
whose private-export methods throw.

On the Windows host described above, the expanded signing regression matrix
passed 354 cases on net48 and 348 each on net8.0/net10.0, including the
15-case composite suite with certificate result/callback propagation and all
four ECDSA composite combinations. The final package matrix passed all 52
cases, including netstandard and published-consumer coverage and independent
verification of ML-DSA-65-ES384, without skips.
These package runs used the local dependency cache with NuGet audit disabled,
as described for the cleanup runs.

Cryptographic interoperability is not live identity-service interoperability.
No live composite token acquisition, composite certificate-chain validation,
or OneCert issuance is claimed. Linux and Windows Server results are still
required before declaring the entire release validated.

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
