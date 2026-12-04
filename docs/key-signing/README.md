# KeySigning: client prototype

This prototype lets MSAL construct a client assertion while an optional provider
signs the exact JWS input. It implements real RSA, ECDSA and ML-DSA signing.
It is **not a production release or proof that Entra accepts these algorithms**.
Windows consumers are demonstrated; Linux execution and service acceptance remain
unverified.

The branch is `gladjohn/net10-key-signing-prototype`, based on
`0c7f4d5f9bd70a9ac2fee4847ce9e05543c3de8f`, the updated .NET 10 branch.
It combines the .NET 10 work and this KeySigning prototype. Publishing the branch
does not create or update a PR, merge code, or publish the locally built packages.
There is no Bouncy Castle dependency.

## Read

- [Design and compatibility decisions](design.md)
- [Provider-author guide](provider-guide.md)
- [Executed evidence, sizes and remaining gates](validation-report.md)
- [Design threat model](threat-model.md)

## Reproduce the Windows demonstration

Use PowerShell 7, this checkout's .NET 10 SDK, installed .NET Framework 4.8,
and an ML-DSA-capable Windows crypto backend. The configured OpenSSL 3.5+ executable
is used only for independent verification, never for production signing.
Dependencies must already be restored or accessible through the existing feeds.

From the repository root:

```powershell
.\build\test-key-signing.ps1 `
    -OpenSsl 'C:\Program Files\Git\usr\bin\openssl.exe'
```

Only when the NuGet advisory endpoint is unavailable, the explicit
`-OfflineValidation` switch disables advisory auditing for this command's restore
and build operations. It does not change repository security configuration.
Such a run is not an advisory-audit pass.

The script uses a new prerelease version and ignored
`artifacts\keysigning\<version>` directory for every run. It preserves an isolated
baseline worktree there, builds local packages, runs both test targets, and builds
consumers against packages rather than product project references. It compiles
the independent ES256 provider only after freezing the core hashes, checks copied
consumer core binaries, and verifies that all five original core hashes remain
unchanged. It does not install crypto tools or publish packages.

`report.json`, `frozen-core-before.json`, `frozen-core-after.json`,
`test-results\`, `baseline-packages\` and `packages\` contain the evidence.
Ephemeral private PFX fixtures are deleted at exit. Public fixtures are retained.
Required tests that fail or cannot execute stop the demonstration; an unavailable
backend is not counted as success.

The sample projects are intentionally excluded from the normal solution because
they require those freshly packed prerelease packages. Product projects and the
focused tests are included in `LibsAndSamples.sdk.slnf`.

## Application usage

Reference `Microsoft.Identity.Client.KeySigning` for RSA/ECDSA, or add
`Microsoft.Identity.Client.KeySigning.DotNet` for platform ML-DSA. These packages
are opt-in; a core-only application has neither dependency.

With an application-owned public certificate and matching private RSA key:

```csharp
var provider = KeySigningProviders.ForRsa(publicCertificate, rsaKey, "PS256", "key-version-1");
var app = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithAuthority(authority)
    .WithClientAssertionSigningProvider(provider)
    .Build();
```

Import `Microsoft.Identity.Client`, `Microsoft.Identity.Client.Extensibility`
and `Microsoft.Identity.Client.KeySigning`. Keep the key and certificate alive
until all acquisitions finish. Do not call legacy `WithCertificate` first:
registration is atomic and works without an attached private key.

For ML-DSA, `DotNetMlDsaSigningProviders.ForCertificate(certificate, "ML-DSA-65",
"key-version-1")` returns the same provider shape. This requires an accessible
platform private key and runtime/OS support. No automatic RSA fallback occurs.
The packed sample's `rsa`, `mldsa` and `ecdsa` modes all use controlled local HTTP,
not Entra. See the provider guide before implementing another backend.
