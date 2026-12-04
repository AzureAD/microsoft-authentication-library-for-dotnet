# Provider-author guide

## Register and resolve atomically

Register a
`Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>>` through
the provider-aware `WithCertificate` extensions. For a fixed public credential:

```csharp
builder.WithCertificate(certificate, signingProvider: provider,
    certificateOptions: new CertificateOptions { SendX5C = true });
```

Do not first call legacy `WithCertificate(certificate)`, which intentionally
preserves its attached-private-key validation. Registration validates all
arguments/options before changing builder configuration; the last credential
setter wins. SendX5C is supported, while mTLS and certificate-associated caching
remain explicit errors. No new full-chain or FMI support is implied.

The supplied certificate is authoritative. MSAL captures its public DER and
rejects a resolved lease with a different leaf before invoking the assertion
signer or sending token HTTP, disposing that lease. Equality means identical
leaf DER, not just the same public key, and is not proof of private-key ownership.
Do not change a pinned provider's leaf to implement rotation.

For dynamic rotation, register the complete credential resolver without a
separately supplied certificate:

```csharp
builder.WithCertificate(certificateOptions: null, signingProvider: rotatingProvider);
```

Both arguments are required, and options precede the provider. This avoids
overloading existing callback-first certificate lambdas/method groups. The
methods live in `CertificateSigningExtensions`, leaving directly qualified
existing helper calls unchanged. A rotating provider should atomically read one
current bound-provider reference and invoke it, not look up a certificate and
key independently. The lower-level lease contract remains public for separately
compiled providers; applications need not construct assertions or leases.

Use request options only as context for authorized credential selection. MSAL
owns the final audience and claims; changing a callback's request-options object
does not rewrite that protocol context. Never treat a caller-controlled audience,
tenant or key hint as authorization to access arbitrary key containers.

Resolve a complete immutable version, not independent "current certificate" and
"current key" values. Rotate by atomically selecting another bound provider/key
object. Keep each chosen object valid until its attempt releases it. Return a
fresh lease for every call, including retries. Do not return or dispose a lease
that another request is using.

```csharp
return new ClientAssertionSigningCredential(
    exactAlgorithm,
    validatedPublicCertificateDer,
    nonSensitiveVersion,
    (input, token) => SignExactJoseInputAsync(boundKey, input, token),
    releaseOwnedAttemptResources);
```

The constructor copies DER and binds the delegate/version. Certificate parsing,
policy and actual public/private-key binding are the provider's responsibility,
not operations performed by this constructor.

## Exact cryptographic profiles

| Adapter profile | Primitive and output |
|---|---|
| PS256 | RSA, SHA-256, PSS according to JOSE; at least 2,048 bits |
| RS256 | Explicit RSA PKCS#1 v1.5 with SHA-256; no automatic downgrade |
| ES256 | Named P-256, SHA-256, 64-byte P1363 `R||S` |
| ES384 | Named P-384, SHA-384, 96-byte P1363 `R||S` |
| ES512 | Named P-521, SHA-512, 132-byte P1363 `R||S` |
| ML-DSA-44 | Pure ML-DSA-44, complete JWS input, empty context; 2,420-byte signature |
| ML-DSA-65 | Pure ML-DSA-65, complete JWS input, empty context; 3,309-byte signature |
| ML-DSA-87 | Pure ML-DSA-87, complete JWS input, empty context; 4,627-byte signature |

The ML-DSA profiles follow [RFC 9964](https://www.rfc-editor.org/rfc/rfc9964.html)
and FIPS 204. Do not substitute HashML-DSA, prehash the JWS input, invent a JOSE
identifier, use a nonempty ML-DSA context or relabel another parameter set.
Certificate issuer-signature algorithms are independent of the subject signing
key. Neither implies anything about separate transport or PoP/binding keys.

Sign the exact supplied bytes. Do not decode/rebuild the JWT, change bytes,
retain mutable input, return base64/DER-wrapped signature text or return a
complete assertion. If a hardware or remote API requires prehashed input,
implement exactly the approved algorithm's hashing semantics in that adapter.
In particular, this does not authorize prehash substitution for pure ML-DSA.
For ECDSA, convert a DER signature to fixed-width unsigned `R||S` inside the
adapter if that backend needs it.

The supplied adapters prove binding through real challenge signing, not just
algorithm labels or equal key sizes. A different backend must do the equivalent
or use an equally strong provider-backed binding guarantee.

## Ownership, concurrency and cancellation

Application-owned providers, RSA/ECDSA objects and certificates remain owned by
the application. Dispose them only after all acquisitions finish. Do not mutate
a key in place while it is registered. Reuse a single serialized bound provider
per shared key, or coordinate concurrency across provider instances yourself:
the companion semaphore is per bound provider, not a global key registry.

An adapter may open an integration-owned key handle during resolution and pass
its disposer as the release callback. MSAL disposes the lease after signing,
including on fault and cancellation. The callback must release exactly its own
resources, must not dispose application keys, and must not throw. If construction
fails after acquiring a handle/lock but before returning a lease, the provider
must release it itself.

Check cancellation during resolution, before signing, and after native signing
returns. Pass the request token through asynchronous authorization/key-service
calls. Local native operations may be uninterruptible: do not fake cancellation
by returning early and freeing a handle still in use. MSAL awaits the operation
before releasing the lease. A stalled provider can stall acquisition; bounded
remote timeouts remain an adapter responsibility.

Provider authorization errors are terminal for that acquisition and must not
silently select a fallback key. Do not include key names, handles, key material,
tokens or service payloads in exceptions. Generic faults are sanitized by MSAL;
provider-supplied `MsalClientException` diagnostics are trusted and preserved.

## Platform backend and servicing

`DotNetMlDsaSigningProviders.ForCertificate` opens a platform private-key handle
from an application certificate. This path was executed on both Windows targets.
`ForCngKey` accepts a public certificate plus an explicitly configured persisted
Windows CNG key name and storage provider. That path compiles but has not been
executed against a persisted key or an HSM.

The .NET 10 backend uses runtime crypto APIs. The net472 backend adds the
maintained `Microsoft.Bcl.Cryptography` 10.0.10 package; it does not install
.NET 10. The BCL package and its transitive packages must be updated/redeployed
by the application; installing a Framework servicing update does not replace
those NuGet assemblies. The underlying OS crypto implementation is OS serviced.
Check `MLDsa.IsSupported` and key/provider access explicitly. There is no bundled
native crypto binary, automatic crypto download or alternate native loader.

Linux .NET 10 is a design target conditional on supported runtime crypto and
certificate/private-key loading; it is not an executed support claim in this
prototype. Add platform execution, independent verification and negative backend
tests before advertising it.

## Provider conformance checklist

Start with `SigningProviderTests`, the controlled HTTP transport, and the
independently compiled packed ES256 example. Exercise full JWS verification,
wrong key/profile, non-exportable key custody, concurrent rotation, service retry,
cache-hit bypass, cancellation, authorization failure and resource release.
Return null/empty/oversized signatures and inconsistent snapshots in negative
tests. A positive same-provider sign/verify result is not sufficient: include an
independent verifier or authoritative vectors. No provider should report a pass
when its required backend or verifier is unavailable.
