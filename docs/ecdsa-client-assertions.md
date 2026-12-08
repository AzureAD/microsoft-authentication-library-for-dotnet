# ECDSA client assertions

Certificate credentials in MSAL.NET support ES256 (P-256), ES384 (P-384) and
ES512 (P-521) client assertions. MSAL selects the algorithm automatically
from the certificate's subject key. The same `WithCertificate` call continues
to support RSA:

```csharp
var app = ConfidentialClientApplicationBuilder
    .Create(clientId)
    .WithCertificate(certificate)
    .Build();
```

## Supported algorithms

| Named curve | Client-assertion algorithm |
|---|---|
| P-256 | ES256 |
| P-384 | ES384 |
| P-521 | ES512 |

Selection uses the subject public-key algorithm and named-curve identifier,
not the certificate issuer's signing algorithm. Algorithm acceptance is
determined by the security token service; choose a curve it accepts for
application authentication.

Existing certificate overloads, including `bool sendX5C`, `CertificateOptions`,
certificate-provider callbacks and certificate-backed client-claims overloads,
use the same automatic selection. Applications do not need an algorithm
argument or a new signing-provider API. Certificate-based client credentials,
OBO application authentication, authorization-code redemption and confidential
refresh-token redemption use this signing path.

## Certificate and key requirements

Supply a certificate with one of the supported named curves and its matching
private key accessible through the platform's certificate APIs. The certificate
must be usable for signing; an ECDH-only key-agreement certificate cannot sign
client assertions. Explicit or implicit EC parameters and other curves,
including secp256k1, are not supported.

Load the certificate and private key together, for example from a
password-protected PFX or the platform certificate store. Ensure the application
process can access the private key for signing. A public-only certificate is
insufficient. Register the public certificate or configure the credential's
trust as required by the token service. Keep private keys and passwords out
of source control and logs.

Credential provisioning supplies the EC certificate; upgrading MSAL does not
replace an application's key. Existing RSA authority policy, thumbprints,
provider recovery and padding fallback are retained. If certificate-loading
code assumes RSA, update that loader to accept the provisioned EC certificate
while retaining the existing MSAL certificate API call.

EC assertions use SHA-256 certificate thumbprints (`x5t#S256`) and fixed-width
JOSE signatures. Keep callback-provided certificates alive while requests
using them are in progress.

## Entra ID integration coverage

The repository includes an ES256 integration test against Microsoft Entra ID
using a registered P-256 certificate. It verifies the outgoing assertion,
acquires a real token and checks the subsequent cache hit. See the
[validation instructions](ecdsa-client-assertions-validation.md) for test
locations, configuration and commands.

For bearer-over-mTLS, the server must also accept the TLS client certificate.
