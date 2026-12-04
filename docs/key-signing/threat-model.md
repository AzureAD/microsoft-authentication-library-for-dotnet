# Design threat model

This is a design analysis and test-boundary description, not a completed
independent security review or a certification of absence of vulnerabilities.

## Assets and trust boundaries

Protect private-key custody, authorized credential selection, integrity of
assertion bytes and algorithm identity, token cache semantics, resource lifetime
and diagnostic confidentiality. The application and its installed signing
provider are trusted code in MSAL's process. MSAL cannot make a malicious provider
safe; the provider deliberately has the ability to sign authentication material.

Untrusted identity-service responses remain inside the existing HTTP/protocol
pipeline. Remote key services, CNG/HSM authorization and key-name configuration
are additional provider-specific boundaries. Public certificate material is not
a private key, but it can disclose identifying metadata and should not be logged
indiscriminately.

## Threats and controls

| Threat | Prototype control and residual obligation |
|---|---|
| Downgrade or algorithm confusion | Exact asymmetric profiles in adapters; no automatic fallback; generic core rejects none/HS identifiers. Custom providers must enforce an allowlist and matching primitive semantics. |
| Certificate/key/version mix during rotation | Defensive DER copy and one bound attempt lease; actual challenge verification in supplied adapters. Application must select a whole immutable version atomically and not mutate shared keys. |
| Conflicting registration and provider certificates | Static WithCertificate pins the supplied leaf DER; a different leaf releases its lease before assertion signing/token HTTP. Same-key/different-leaf is also rejected. Dynamic registration instead resolves a whole bound pair, never separate current certificate/key values. DER equality does not prove private-key ownership. |
| Signing different bytes | MSAL owns serialization and passes exact JWS input; input mutation rejected; binary signature copied. Trusted provider must not retain buffers or sign reconstructed content. |
| Lost key custody | Product adapters never export private keys; separate public-only RSA key and non-exportable CNG case exercised. Persisted ML-DSA/HSM custody is not yet demonstrated. |
| Retry after denied authorization | Provider faults are client errors, not identity-service failure retries; no alternate-key fallback. Remote adapter retry/timeout behavior remains its responsibility. |
| Use-after-dispose or resource leak | Lease held through awaited signing and released once on exit; owned-handle construction failures dispose locally. Application must not dispose shared objects in flight; release callbacks must not throw. |
| Unbounded work or request growth | Certificate, identifier, version, signature and assertion limits; final bound includes signature. Provider hangs, expensive primitives and remote service timeouts require provider-level controls. |
| Cache identity confusion | Ordinary bearer cache is unchanged; provider version is not a cache key. New-path certificate association is explicitly rejected instead of approximated. |
| Signing/TLS-key confusion | Signing-only credentials reject mTLS. No claim that an assertion key can act as a transport or PoP key. |
| Diagnostic disclosure | Generic provider exceptions lose provider details and inner exceptions. Trusted provider-thrown MSAL exceptions and application logging must be sanitized separately. |
| Backend substitution/dependency risk | No automatic crypto download/native search path; optional platform backend only; no Bouncy Castle. Explicit backend-package updates and runtime/OS servicing are still required. |

## Test evidence and open decisions

The focused suite exercises real signature verification, independent OpenSSL
ML-DSA verification, wrong-key/profile cases, concurrency/rotation, retry/cache
boundaries, cancellation and signature/input faults. The packed independent
ES256 provider demonstrates extensibility, not remote-service authorization
security. All HTTP token responses in these tests are synthetic.

Before release, review the public lease/delegate contract, callback diagnostics,
per-provider timeouts and concurrency policy, acceptable certificate validation,
profile/size limits, and required cache-association or certificate-chain support.
Add deployment- and platform-specific execution and a real Entra acceptance
contract. Refer to the validation report for exactly what was and was not run.
