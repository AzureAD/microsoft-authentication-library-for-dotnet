# Design and compatibility decisions

## Baseline and scope

The selected baseline is `0c7f4d5f9bd70a9ac2fee4847ce9e05543c3de8f`,
the owner's newer .NET 10 branch. It supersedes the older proposed
`91c300bcaaaf4dd1fb40abb41640c56de4b63999` source snapshot. It already contains the
main-branch merge and public API baseline reconciliation. The original branch
is not changed by this combined feature branch.

An application-supplied complete JWT would already fit `WithClientAssertion`,
but would put protocol construction outside MSAL. That is not this design.
The provider-aware `WithCertificate` extensions register the signing credential
directly: they do not call the legacy RSA/attached-private-key overload first.

## Dependency direction

```text
application -> MSAL core
application -> optional KeySigning -> MSAL core
application -> optional KeySigning.DotNet -> KeySigning -> MSAL core
application -> independently authored provider -> MSAL core
```

Core never references the companions. The new core surface consists of one
sealed attempt lease, `ClientAssertionSigningCredential`, and
the two `WithCertificate` methods in `CertificateSigningExtensions`. It uses existing request/options types,
strings, byte arrays, delegates and cancellation. No experimental crypto type,
PQC OID, private-key operation, platform loader or family-specific signing switch
is added to the core contract.

The core's generic rejection of `none`, symmetric `HS` profiles and malformed
algorithm identifiers is safety gating, not a signing registry. The provider
selects an exact approved profile; core does not negotiate algorithms.

## Responsibility and attempt lifetime

MSAL owns header/payload serialization, `aud`, `iss`, `sub`, `nbf`, `exp`, `jti`,
UTF-8/base64url encoding, form construction and token acquisition. Providers
receive the exact ASCII bytes of
`base64url(protected header) + "." + base64url(payload)` and return only binary
JOSE signature bytes.

Resolution returns one immutable lease binding algorithm, defensive certificate
DER copy, non-sensitive version, signing operation and release callback. MSAL
awaits signing and disposes that lease before HTTP. A service-failure callback
retry resolves a fresh lease. An internal transport retry can reuse the already
constructed immutable assertion: no key operation remains in flight.

The provider validates the public/private binding and owns authorization, key
selection, primitive semantics and backend compatibility. RSA/ECDSA factories
perform real challenge signing and verification, then serialize use of their
bound key. The ML-DSA adapter opens an owned handle per attempt and checks the
binding before constructing a lease. Neither implementation exports private keys.

There is no assertion cache. Ordinary bearer-token cache hits do not resolve a
signer; rotating a key/version does not invalidate a still-valid bearer token.
Version is not a cache partition or a substitute for certificate association.

## Compatibility choices

The application-facing signatures, in `Microsoft.Identity.Client.Extensibility`,
are extensions, not new instance overloads:

```csharp
public static ConfidentialClientApplicationBuilder WithCertificate(
    this ConfidentialClientApplicationBuilder builder,
    X509Certificate2 certificate,
    Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> signingProvider,
    CertificateOptions certificateOptions = null);

public static ConfidentialClientApplicationBuilder WithCertificate(
    this ConfidentialClientApplicationBuilder builder,
    CertificateOptions certificateOptions,
    Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> signingProvider);
```

The static form pins a defensive copy of the supplied leaf DER. Every resolved
lease must contain exactly that certificate, even if a different leaf has the
same key. Mismatch releases the lease without assertion signing or token HTTP.
The provider still establishes actual private-key ownership. The dynamic,
options-first form pins no certificate and resolves the complete bound snapshot
once per attempt. It retains atomic rotation under retry and concurrency.

An instance reference-type second parameter would make existing
`WithCertificate(certificate, null)` ambiguous. Extensions preserve instance
priority. A callback-first provider extension would compete with existing
certificate lambdas returning null/default or throwing; required options-first
arguments avoid that competition. A separate static class also leaves explicitly
qualified calls and method groups on
`ConfidentialClientApplicationBuilderExtensions.WithCertificate` unchanged.
The packed compiler probe checks existing calls, named/typed defaults and five
method groups against both baseline and corrected binaries. An untyped second
`default` is already CS0121 on the baseline, not a new regression.

The earlier `WithClientAssertionSigningProvider` appeared only in the prototype
commit `8f8c0126293adee1ee011db183ad361719f5efb4` and all nine API entries were
unshipped. No published-consumer evidence was identified; the demonstrated
packages were local. It is replaced, without a redundant public alias.
`WithClientAssertion` remains a separate unchanged feature.

| Area | Behavior |
|---|---|
| Existing `WithCertificate` | Attached-private-key requirement, RSA behavior and legacy header serialization unchanged |
| Existing `WithClientAssertion` | Unchanged; last credential setter still wins |
| New atomic registration | Accepts public-only DER with a separate private-key provider; clears earlier certificate association/options |
| New thumbprint | `x5t#S256` over leaf DER, independent of signing family |
| New `SendX5C` | Standard one-element base64-DER array, not the legacy scalar string |
| New full-chain publication | Not implemented |
| New certificate-associated cache | Rejected explicitly, not approximated by thumbprint/version |
| New mTLS credential use | Rejected; a signing credential cannot provide a TLS private-key handle |
| New assertion FMI path | Rejected explicitly |
| Provider plus app-token provider | Rejected at build time |
| Failure/downgrade | No alternate key, algorithm, legacy signer or native fallback |
| Mobile | No optional backend assets added; API text baselines updated, mobile workload build not executed here |

This deliberately restricted profile is not feature parity with all existing
certificate modes. Association, chains, mTLS and FMI need separate designs before
being claimed as supported on this new path.

## Resource and diagnostics contract

Leaf DER and signatures are each limited to 65,536 bytes; algorithm identifiers
to 128 printable ASCII characters; opaque versions to 1,024 characters. Extra
claims input, pre-signature input and the complete assembled assertion have a
262,144-character ceiling. The final limit includes the encoded signature.
Duplicate extra claims and attempts to replace the six protocol-owned claims
fail locally.

The new path generally converts provider faults into a generic
`MsalClientException` without an inner provider exception, preventing accidental
key-handle diagnostics and service-failure retry. Cancellation remains cancellation.
An explicitly provider-thrown `MsalClientException` is preserved, so provider
authors must sanitize it themselves. Release callbacks must not throw.
These limits and error rules do not assert service-side payload or algorithm
acceptance.

## Extension proof

`tests\devapps\KeySigning.ExternalEcdsaProvider` references only the packed core.
It independently implements ES256 with real key binding and a fixed-width JOSE
signature. The acceptance script freezes the final core assemblies, builds this
provider and the packed consumers, checks the exact core DLL selected by both
consumers, then verifies all five frozen hashes. This proves another compatible
family can use this contract without a core rebuild. It does not prove that
arbitrary future protocols needing different headers or key identifiers fit it.
