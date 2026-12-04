# ECDSA client assertions with existing certificate APIs

MSAL recognizes the application certificate's subject key automatically. No new
builder method, signing-provider argument, package or feature flag is required:

```csharp
var app = ConfidentialClientApplicationBuilder
    .Create(clientId)
    .WithCertificate(certificate)
    .Build();
```

The same source works with an RSA certificate or a supported ECDSA certificate
whose matching private key is accessible through the platform's existing
certificate mechanism. The existing `bool sendX5C`, `CertificateOptions`,
certificate-provider callbacks and certificate-backed client-claims overloads
use the same signing path.

An MSAL upgrade does **not** replace an RSA key with an EC key. Credential
provisioning, application registration and configuration must supply the EC
certificate. Certificate-loading code or a wrapper that assumes RSA still
needs adjustment. MSAL cannot discover arbitrary remote signing services from
a public-only certificate.

## Signing profiles

| Subject key | Assertion algorithm | Signature hash | JOSE signature bytes |
|---|---|---|---|
| RSA | Existing authority-dependent RS256 / PS256 | SHA-256 | Existing RSA behavior |
| Named NIST P-256 | ES256 | SHA-256 | 64 |
| Named NIST P-384 | ES384 | SHA-384 | 96 |
| Named NIST P-521 | ES512 | SHA-512 | 132 |

These are implemented JOSE mappings, **not an ESTS release-support matrix**.
Service confirmation of the enabled profiles and credential modes is required
before claiming deployment support. In particular, P-521 is not assumed to be
enabled merely because JOSE defines ES512.

Selection uses the subject public-key algorithm and named-curve OID, not key
size or the certificate issuer's signing algorithm. secp256k1, explicit EC
parameters, ECDH-only and other key types are not supported. A missing or
inaccessible EC key fails locally; MSAL does not retry it as RSA, choose a weaker
algorithm, generate a key or export private parameters.

The internal signing-profile design comes from ECC-only revision
`a5ad27343eef7cd2238a3d2627dbb244b94c7c6f` of PR #6317. Later ML-DSA and
dependency additions are outside this change.

ECDSA signatures use fixed-width R followed by S, including leading zeroes.
MSAL requests explicit P1363 where available and uses the compatible legacy
byte-array API on older targets. An inexpensive length check enforces the JOSE
width. Production does not re-verify every signature; cryptographic
verification belongs in the regression tests. The platform certificate
provider supplies the matching private key without MSAL exporting it.
Handles acquired for an assertion attempt are disposed; the application
retains certificate ownership. No EC handle cache is introduced.

RSA retains its authority-dependent algorithms, thumbprints, key-handle cache,
provider recovery and PSS-to-PKCS#1 fallback with the regenerated header.
Device/PKeyAuth still uses its existing RSA-only signing helper.

## Credential and transport modes

The common application-assertion path covers client credentials, OBO
application authentication, authorization-code redemption and confidential
refresh-token redemption. Incoming OBO assertions and externally supplied
`WithClientAssertion` JWTs are not rewritten.

EC assertions use SHA-256 `x5t#S256`, independently of the RSA compatibility
flag. The thumbprint identifies the certificate; the signature hash signs the
assertion. ES384/ES512 therefore still use SHA-256 certificate thumbprints.
RSA retains its existing authority-driven `x5t#S256` / `x5t` policy.
`SendX5C` currently preserves MSAL's existing single base64 leaf-certificate
string representation. A live P-256 registered-certificate request has
confirmed `x5t#S256` without `x5c`; **the ECC SNI header and chain contract
still needs a successful service request.** RSA wire behavior is unchanged.

Existing dynamic callbacks may return an EC certificate during application-
controlled rollover from RSA. Existing retry, completion and certificate-
associated token-cache semantics remain in effect. Follow the callback's
existing lifetime requirements; do not dispose a certificate while it is in use.

Bearer-over-mTLS needs both a body `client_assertion` and a TLS certificate.
ECC assertion support is not proof of ECC TLS acceptance. Explicit mTLS PoP
uses certificate-only material and does not gain a new assertion from this
change. Managed identity key generation, CSR/attestation, default SHR/PoP
keys, device protocols and post-quantum algorithms are outside this change.

## Validation and release prerequisites

See [the validation matrix](ecdsa-client-assertions-validation.md) for exact
local results and remaining blockers. Unit tests use real cryptographic
signatures but mocked HTTP; they do not prove ESTS authentication or TLS.

Service owners must confirm enabled curves, SNI versus uploaded-certificate
modes, first/third-party applications, clouds, authority types, endpoints,
rings and exact headers. Credential owners must provide a configured EC test
application, matching accessible key and rollover resources.

PFX, store, CNG/KSP, OpenSSL and OS-integrated HSM credentials depend on the
actual runtime/provider. .NET Standard is an API contract, not an operating
system or crypto provider. Non-exportable software CNG coverage is not HSM,
KeyGuard or VBS-attestation evidence.

This is an additive capability for previously unsupported EC inputs.
Existing supported RSA inputs retain their signing behavior; compatibility is
supported by regression evidence, not a blanket "nothing breaks" guarantee.
Registration, service enablement, loading, key access and TLS remain deployment
prerequisites, distinct from an MSAL public-API breaking change.
