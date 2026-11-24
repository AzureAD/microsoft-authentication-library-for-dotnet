# Confidential-client ID-JAG grant extension

## Status and scope

Local experimental implementation of feature [3782588](https://dev.azure.com/IdentityDivision/Engineering/_workitems/edit/3782588).
The public API remains subject to review. This is the extension of existing user grants,
not an implementation of RFC 8693 token exchange. Live authorization-code, refresh-token and
OBO ID-JAG issuance passed on 2026-11-23 using the original lab's FirstSlice route after
correcting the request format. External RAS redemption and live grant cache hits remain unverified.

Supported entry points:

- `AcquireTokenByAuthorizationCode(...).WithIdJag(audience, resource)`
- `AcquireTokenOnBehalfOf(...).WithIdJag(audience, resource)`
- Confidential-client `AcquireTokenSilent(...).WithIdJag(audience, resource)` using the isolated grant cache or SDK-held refresh token.

Enable the API with `WithExperimentalFeatures()` on the application builder. A nonempty
audience is required; resource is optional but must be nonempty when supplied. Audience is
the external authorization server; resource is the external API. Scopes are the external
permissions supplied to the acquisition method. They are not inferred from audience or resource.
The SDK sends those permissions as `idjag_scope`, the optional resource as `idjag_resource`,
and the audience plus `/.default` as the resource-qualified OAuth `scope`.

Public clients, brokers, PoP token options, long-running OBO, and app-only acquisition are
not supported by this API. Existing client authentication, PKCE, correlation, claims handling,
and normal service-error processing are reused. Only the three builders above expose the option.

## Usage

Configure the existing confidential client with a certificate, authority, redirect URI,
and `WithExperimentalFeatures()`. The examples assume that client is named `app`.

```csharp
string[] externalScopes = { "agent.read", "agent.write" };
string audience = "https://authorization-server.example/";
string resource = "https://api.example/";

AuthenticationResult grant = await app
    .AcquireTokenByAuthorizationCode(externalScopes, authorizationCode)
    .WithPkceCodeVerifier(pkceVerifier)
    .WithIdJag(audience, resource)
    .ExecuteAsync(cancellationToken);
```

For OBO, the hosting API must have already validated the incoming access token:

```csharp
AuthenticationResult grant = await app
    .AcquireTokenOnBehalfOf(externalScopes, new UserAssertion(validatedIncomingAccessToken))
    .WithIdJag(audience, resource)
    .ExecuteAsync(cancellationToken);
```

For silent acquisition, select the account for the current authenticated session, not an
arbitrary account from the cache. Refresh tokens remain inside MSAL:

```csharp
AuthenticationResult grant = await app
    .AcquireTokenSilent(externalScopes, account)
    .WithIdJag(audience, resource)
    .ExecuteAsync(cancellationToken);
```

`grant.AccessToken` contains the ID-JAG; `grant.ExpiresOn` reflects the server lifetime.
Redeem the grant at the external authorization server. Do not send it to an API as a bearer
access token or use `CreateAuthorizationHeader()` for that purpose. SaaS redemption is not implemented here.

## Protocol and cache decisions

The existing grant type, input credential and client authentication are retained. The token
request uses two distinct scope layers:

```text
requested_token_type=urn:ietf:params:oauth:token-type:id-jag
scope=<external authorization server>/.default offline_access openid profile
idjag_scope=<space-separated downstream permissions>
idjag_resource=<optional external API>
```

Do not send `audience` or `resource` form parameters for these existing-grant extensions:
ESTS explicitly rejects them. They belong to the separate RFC 8693 token-exchange request
shape. The RAS audience is resolved from the single resource-qualified `/.default` scope.
The audience string is preserved exactly when appending `/.default`, including a trailing
slash if one is part of the registered identifier.

Verified ESTS responses have the grant in `access_token` and `token_type=Bearer`.
There is no requirement for RFC-style `token_type=N_A` or `issued_token_type`; if supplied,
scalar extension metadata is retained through the existing result handling. The SDK treats the
grant as opaque and does not add JWT parsing or signature validation.

The OAuth request scope retains the normal reserved scopes (`openid`, `profile`,
`offline_access`) and existing offline-access filtering. The downstream request scopes are
sent separately, without adding OIDC scopes to `idjag_scope`.

ESTS returns OAuth acquisition scopes in `scope` and granted downstream permissions in
`idjag_scope`. For ID-JAG requests, the SDK uses the latter for `AuthenticationResult.Scopes`
and grant-cache matching. A missing `idjag_scope` falls back to the requested downstream
scopes; explicitly empty or narrowed granted scopes are not expanded to the requested set.

ID-JAGs are persisted in the MSAL cache and reused by silent and ordinary OBO acquisition.
Their access-token entries include reserved additional key components for the ID-JAG token kind,
exact audience, and optional resource. An omitted resource is distinct from a supplied resource.
Existing scopes, account, tenant, client, and OBO assertion matching still apply. Caller-supplied
additional cache keys are preserved; the `msal.id_jag.` key namespace is reserved and cannot be
supplied by callers, including ordinary token requests.

ID-JAG requests never return an ordinary cached access token, even with `WithForceRefresh(false)`.
Ordinary requests never return a cached ID-JAG. Writes and overlapping-scope eviction stay within
the matching key partition, and ID-JAGs are not exported to the legacy ADAL cache. The existing
cache serialization format preserves the grant-specific additional keys across application restarts.

Normal expiration, claims, and force-refresh rules apply to grants. Use `WithForceRefresh(true)`
on silent or OBO requests when a fresh grant is required. MSAL does not track redemption at the
external authorization server; replay/redemption requirements must be confirmed before release.

The ID-JAG-only components are not added to refresh-token keys. Existing caller-controlled RT
partitioning, account/ID-token processing, and RT rotation are retained. Silent acquisition retains
the old refresh token when no replacement is returned. Ordinary OBO retains its existing policy
of discarding refresh tokens returned by the service.

After an ID-JAG refresh, an ordinary-token refresh must select its ordinary resource through
resource-qualified scopes. A request containing only resourceless OIDC scopes can otherwise
inherit the refresh token's RAS context and fail because that audience cannot issue ordinary
access tokens. The live fixture uses `https://graph.microsoft.com/openid` for that control request.

Extra query parameters may not duplicate ID-JAG fields. Token-request callbacks cannot change
or remove either scope layer, the ID-JAG fields or the underlying grant type, and cannot add
the unsupported `audience`/`resource` fields. Extra-body APIs use their existing duplicate-key
rejection. Supply downstream scopes through the acquisition API and audience/resource through `WithIdJag`.

## Live ESTS test

An opt-in test is available in
[IdJagLiveTests.cs](../tests/Microsoft.Identity.Test.Integration.netcore/SeleniumTests/IdJagLiveTests.cs).
It uses the locally built SDK and real HTTPS requests, not HTTP mocks. Use the ESTS-provided
notebook for provisioning only; the test uses the grant-extension protocol described above,
not the notebook's RFC 8693 token-exchange examples.

### Endpoint and safety

The notebook uses the public-cloud Microsoft Entra hostname with explicit deployment routing:

```text
https://login.microsoftonline.com/<tenant-id>/oauth2/v2.0/token?dc=<approved-test-deployment>
```

This is not a local emulator or a separate staging hostname. The notebook describes `dc` as
FIRST/TEST slice routing; confirm the current deployment value with ESTS. The hostname alone
does not establish which deployment handled a request. Directory objects and authentication
requests are real: use an approved test tenant, not a production workload tenant.

The test requires an explicit tenant confirmation and a nonempty `dc` in the registry. It
does not silently fall back to normal routing. Routing is applied to browser authorization,
discovery and token HTTP requests. It is not added to the certificate assertion's audience.
The test never provisions or deletes applications, grants consent, or invokes a RAS endpoint.

To probe the engineer-provided TestSlice route, set `MSAL_IDJAG_SLICE=TestSlice` before
running a live scenario and unset it afterward. The browser authorization, discovery and
token requests then use `Slice=TestSlice` instead of `dc`; the two routing hints are never
sent together. The registry and its original deployment value are not changed. Unset the
variable to return to registry-based `dc` routing. Other nonempty values are rejected.
This routing hint does not grant tenant access or prove that the request reached TestSlice;
tenant eligibility and feature enablement must be confirmed from service evidence.

### Prerequisites

1. Run the provisioning notebook through Section 7 in the approved tenant. Preserve its registry
   and certificate, and do not run the cleanup section while testing. The consent grant belongs
   to a specific user; that same user must complete the test's browser sign-in.
2. Keep the notebook's confidential-client redirect registration `http://localhost/web`.
   The test uses that path with an available loopback port, PKCE, state validation, and
   `response_mode=form_post`. No Selenium driver or username/password automation is used.
3. Import the notebook's encrypted PFX, including its private key, into the current user's
   Personal certificate store (`CurrentUser/My`). Obtain the PFX passphrase locally from the
   notebook's OS credential vault; do not paste it, keys, or tokens into chat or source files.
   The certificate must match the key registered on the notebook client. Record its thumbprint.
4. Install a .NET 8 runtime and use a local browser on the same machine as the test runner.
   The test allows ten minutes for sign-in and token operations.

The registry is read-only input. Required properties are `tenant_id`, `client_app_id`,
`principal_id`, `audience`, `resource`, `ras_scope`, and `dc`. Tenant and application IDs are
not embedded in the test. An unprovisioned or mismatched registry fails before sign-in.

### Run

From the MSAL.NET repository root, set these nonsecret values in the current terminal:

```powershell
$env:MSAL_IDJAG_REGISTRY_PATH = '<absolute-path-to-notebook-registry>'
$env:MSAL_IDJAG_OBO_REGISTRY_PATH = '<absolute-path-to-obo-registry>'
$env:MSAL_IDJAG_EXPECTED_TENANT_ID = '<approved-test-tenant-guid>'
$env:MSAL_IDJAG_CERT_THUMBPRINT = '<imported-certificate-thumbprint>'
$env:MSAL_IDJAG_LIVE = '1'
try {
    dotnet test tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.netcore.csproj --filter TestCategory=IdJagLive --logger 'console;verbosity=detailed'
}
finally {
    Remove-Item Env:MSAL_IDJAG_LIVE -ErrorAction SilentlyContinue
}
```

All live scenarios skip unless `MSAL_IDJAG_LIVE=1`. Select `TestCategory=IdJagLive` to run
all three, or use one of the following categories with the same test command:

| Category | Scenario |
| --- | --- |
| `IdJagAuthorizationCode` | Fresh browser sign-in with PKCE; redeem the authorization code directly using `AcquireTokenByAuthorizationCode(...).WithIdJag(...)`; verify grant metadata and persistence. |
| `IdJagRefreshToken` | Normal authorization-code session bootstrap, then `AcquireTokenSilent(...).WithIdJag(...)`; verify persistence, restart, force-refresh and ordinary-token isolation. |
| `IdJagObo` | Upstream sign-in for a middle-tier access token; validate the token before calling `AcquireTokenOnBehalfOf(...).WithIdJag(...)`; verify grant persistence, restart and force-refresh. |

The authorization-code ID-JAG test uses normal OIDC sign-in scopes for `/authorize` and the
configured RAS scopes for the ID-JAG code-redemption request. The refresh-token and OBO paths
retain their original grant types; none of these tests switches to RFC 8693 token exchange.

Cache serialization stays in memory; no token cache file is written. Token contents are not
printed in test assertions. Issued ID-JAG claim inspection is diagnostic, not signature validation
or proof that a downstream RAS accepts the grant. In contrast, the incoming OBO access token is
cryptographically validated against the configured tenant's public signing keys before use.

For transport-level diagnostics, set `MSAL_IDJAG_HTTP_CAPTURE_DIR` to a private local directory
before running a live test, then unset it afterward. The test writes one JSON file per ID-JAG
token request or failed bootstrap token request, containing the endpoint, decoded form fields,
HTTP status, selected diagnostic response headers and parsed response body. Successful ordinary
bootstrap responses are not captured. Browser authorization errors are reported after callback
state validation, and their redacted error fields are also saved when capture is enabled.
Only allowlisted protocol fields are retained; credentials, tokens and unknown fields are
redacted. Non-JSON response bodies are omitted. Do not commit these diagnostic captures.

A cache-hit assertion runs only when the returned grant has more than six minutes remaining,
leaving room for MSAL's normal expiry buffer. With shorter grants, the test explicitly reports
that cache-hit coverage was not exercised; persistence, refresh and isolation checks still run.
Do not treat that run as proof of live cache-hit behavior. The offline tests cover cache hits
with controlled lifetimes.

### OBO provisioning

The base notebook client also acts as the middle-tier API. Its existing ID-JAG configuration,
certificate and RAS consent are retained. The local provisioning extension adds:

- An `api://<middle-tier-client-id>` identifier with delegated scope `access_as_user` and v2 access tokens.
- A distinct, single-tenant upstream client with the `http://localhost/web` web redirect.
- The notebook certificate on the upstream app, reused only for this test setup.
- A delegated permission request and consent for the selected test user, not tenant-wide consent.

The extension uses the notebook's Graph and registry helpers and keeps a separate
`.id-jag-obo-registry.json` beside the base registry. In that secondary registry,
`client_app_id` identifies the upstream app, `ras_app_id` identifies the middle-tier app,
`audience` is its `api://` URI, and `entra_permission` is `access_as_user`. Other required
fields are `tenant_id`, `principal_id`, `dc`, and the provisioned `grant_id`.
Set `MSAL_IDJAG_OBO_REGISTRY_PATH` to this secondary registry when selecting OBO or all flows.
The other two categories do not require it. The setup runner's `--obo` mode is restartable
and verifies the recorded app identities before changing them.

The OBO test obtains its incoming access token through the upstream app's ordinary
authorization-code flow for `api://<middle-tier-client-id>/access_as_user`. IdentityModel
validates its signature, issuer, audience and lifetime; the test additionally checks tenant,
user object ID, upstream client ID and delegated scope. A Graph access token or an ID token
cannot substitute for this assertion. No middle-tier web server needs to be deployed.

Full end-to-end RAS/API validation still requires a real RAS and resource server, which the
notebook does not supply. None of these live tests redeems an ID-JAG at an external RAS.

Offline checks for the live fixture do not need credentials or contact ESTS:

```powershell
dotnet test tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.netcore.csproj --filter TestCategory=IdJagLiveConfiguration
```

The current offline suite includes 27 cases, including exclusive TestSlice/DC routing and
browser authorization-error redaction. These passed using runtime roll-forward with the
.NET 11 SDK; this is not a native .NET 8 runtime verification.

### Corrected grant-extension result (2026-11-23)

All three live scenarios passed after correcting the request and response scope handling.
The existing tenant, client registrations, certificate and `dc=ESTS-PUB-WUS3-FD345-100`
route were retained, with the TestSlice override disabled. Successful responses reported
`2.1.25764.0 - WUS3 FirstSlice`, `token_type=Bearer`,
`issued_token_type=urn:ietf:params:oauth:token-type:id-jag`, and `idjag_scope=files.read`.

| Initial grant | Response time (UTC) | Request / trace ID | Correlation ID |
| --- | --- | --- | --- |
| Authorization code | 2026-11-23 22:43:23Z | `df3c4c8f-3094-40d5-b25a-eed4f5197000` | `6a8b9795-2109-4de1-8f96-9163914ccb5c` |
| Refresh token | 2026-11-23 22:46:39Z | `fb24b4ec-ef32-4942-a86f-21af14c98500` | `f6e7ea9b-e2f6-47af-acbc-6af7ef863d98` |
| OBO | 2026-11-23 22:47:01Z | `64f66d02-f97d-4849-9fb8-3c98538c8c00` | `bc5be1cc-c473-43a2-aa16-69953914027d` |

Persistence, session restoration, forced ID-JAG refresh, ordinary-token isolation and the
ordinary-token control refresh passed. Incoming OBO access-token validation also passed.
The grants had approximately 299 seconds remaining, inside the test's six-minute cache-hit
threshold, so live ID-JAG cache-hit assertions were explicitly not exercised. HTTP-only
tests cover grant cache hits with longer lifetimes and realistic `scope`/`idjag_scope` responses.
External RAS redemption was not tested.

### TestSlice probe (2026-11-23)

The existing personal-tenant lab was probed with `MSAL_IDJAG_SLICE=TestSlice`, removing
the previous `dc` hint from requests without changing tenant provisioning. A completed
browser-assisted retry returned `invalid_request` in the authorization callback:

```text
AADSTS500026: Request for this tenant is not allowed on this environment
```

The captured response timestamp was `2026-11-23 21:07:15Z`, with trace ID
`11604aa6-b512-4337-84be-9a8c3fa40000` and correlation ID
`09ab92b5-08db-41c0-8dd0-b2780d996b4f`.

This explicitly rejects the current lab tenant on the requested TestSlice environment,
superseding the earlier inconclusive attempts. The rejection occurred before authorization-code
redemption; no ID-JAG token request was sent. It does not establish an ID-JAG protocol defect
or support on an eligible tenant. An approved test tenant or service-owner confirmation
is required to use that TestSlice route; this does not block the original FirstSlice lab.

### Live result (2026-11-18)

Notebook provisioning completed, including the ID-JAG client, RAS audience and scope mapping,
service-principal client mapping, and current-user consent. The live SDK test successfully
completed normal authorization-code session bootstrap with certificate authentication.

The OBO upstream application, middle-tier scope and current-user consent were also provisioned
and verified. Its normal upstream token acquisition and incoming-token validation passed.

All three ID-JAG grant requests (authorization code, refresh token and OBO) failed with HTTP
400, `invalid_request`, and ESTS error `901002`. Fresh transport captures of all three
responses identify `audience` as the unsupported request parameter. The
earlier `resource` diagnosis was inferred from the numeric code, not the actual response text.
Each failed at initial ID-JAG issuance, before grant validation or live ID-JAG cache assertions.
The 2026-11-23 investigation confirmed that these requests incorrectly used token-exchange
parameter names for the existing-grant extension. These failures are historical evidence of
that format error, not proof that the feature was absent. The corrected live results above
supersede the earlier issuance-readiness conclusion.

The subsequent OBO transport-capture rerun completed interactive upstream sign-in and
incoming-token validation. Its actual ID-JAG request and error response were captured with
credentials redacted. The response timestamp was `2026-11-18 21:14:37Z`, with correlation ID
`90b3ec9c-647f-4ddb-a0cf-4827d396c84c`. The earlier browser-sign-in blocker no longer leaves
a gap in the captured diagnostics.

By default, the live fixture reports only the failing stage, HTTP status, OAuth error code,
numeric ESTS error codes and correlation ID. Opt-in transport capture preserves redacted
request/response pairs for ESTS investigation. Twenty-one offline configuration/diagnostic cases pass,
including negative OBO token-validation checks and checks that raw exception messages and
token-bearing response fields are excluded, plus HTTP capture redaction checks.
The tests targeted .NET 8 and used .NET 10 ARM64 runtime roll-forward.

## Mock-Test Plan

Reuse the existing HTTP-only mock harness in [IdJagTests.cs](../tests/Microsoft.Identity.Test.Unit/RequestsTests/IdJagTests.cs).
No new test framework, credentials, tenant configuration, or network calls are required.
The `IdJagFunctional` category exercises the public acquisition and cache APIs with only
HTTP mocked. It uses real MSAL cache serialization/deserialization and notifications, storing
the serialized bytes in memory through the public callbacks rather than substituting a cache
implementation or seeding internal entries. Fresh client instances model session restoration.

| Area | Implemented assertions |
| --- | --- |
| Authorization code | Existing code, redirect URI, PKCE and credentials; added ID-JAG fields; optional resource omitted; server lifetimes 300 and 900 seconds; correlation and result metadata. |
| Session bootstrap | Account, ID-token, isolated grant and RT entries created; refresh token usable by a subsequent forced silent ID-JAG refresh. |
| Silent refresh | Ordinary AT bypassed with force refresh both false and true; rotated RT used on the next request; absent replacement retains the RT; changed audience causes a new request. |
| OBO | Existing JWT-bearer grant, assertion and requested-token-use retained; ordinary AT bypassed; existing ordinary AT survives; ordinary OBO still discards RTs. |
| Reverse isolation | Ordinary silent and OBO calls return their ordinary AT, never a cached ID-JAG; forcing ordinary-token refresh does not evict the cached grant. |
| Validation | Invalid audience on all builders; whitespace resource; experimental opt-in; public client; long-running OBO; SHR PoP rejected in either builder call order. |
| Extensibility | Callback mutations of OAuth scope, downstream scope/resource, requested token type and grant type, plus insertion of unsupported audience/resource fields, are rejected before token HTTP or cache writes. |
| Granted scopes | Realistic two-scope responses drive cache/result scopes from `idjag_scope`; narrowed and empty granted scopes cannot satisfy broader requests. |
| Failure paths | Missing RT cannot fall back to ordinary AT; invalid-grant error and pre-cancelled request do not create token entries. |
| Serialized session | Auth-code ID-JAG persists alongside account/ID-token/RT state; fresh clients return the cached grant without HTTP or cache writes; forced refresh rotates the RT and replaces only the matching grant. Ordinary acquisition coexists with the serialized grant. |
| Repeated grants | Both silent and OBO paths survive cache round-trips; identical requests hit cache; changed audience, resource (including omission), or unrelated scopes reach HTTP. Ordinary AT entries remain intact and ordinary acquisitions still hit their cache. OBO still discards returned RTs. |
| Expiry and claims | Silent and OBO grant requests refresh entries inside the expiry buffer or bypass valid entries for a claims challenge. |
| Cache-key hooks | Unit tests preserve caller keys and both RT partitioning modes without adding ID-JAG dimensions to RTs; reserved keys reject ordinary and ID-JAG requests before HTTP/cache writes. |
| Account isolation | Two users' real auth-code sessions coexist in one serialized cache; ID-JAG uses and rotates only the selected account's RT. Removing that account removes its ordinary tokens and grants without borrowing the other user's RT or evicting their AT. |
| Failed refresh recovery | Silent invalid-grant propagates UI-required rather than returning an ordinary AT, leaves persisted bytes unchanged and emits no cache write, and a fresh client can retry successfully with the retained session. |

Run from the repository root with a .NET 8 runtime installed:

```powershell
dotnet test tests/Microsoft.Identity.Test.Unit/Microsoft.Identity.Test.Unit.csproj -f net8.0 --filter FullyQualifiedName~IdJagTests
dotnet test tests/Microsoft.Identity.Test.Unit/Microsoft.Identity.Test.Unit.csproj -f net8.0 --filter TestCategory=IdJagFunctional
dotnet test tests/Microsoft.Identity.Test.Unit/Microsoft.Identity.Test.Unit.csproj -f net8.0 --filter 'FullyQualifiedName~RequestsTests|FullyQualifiedName~TokenResponseTests'
```

Local evidence: all 36 ID-JAG cases pass with the isolated grant cache, including HTTP-only
functional checks and internal cache-key-hook tests. The broader request/response/cache selection
passed 414 cases with one skipped and no failures (415 total, including the ID-JAG cases).
Product builds passed for .NET Framework 4.6.2 and 4.7.2, .NET Standard 2.0, and .NET 8.
The current checks used the .NET 11 SDK and a temporary `DOTNET_ROLL_FORWARD=Major` process
setting for .NET 8 test targets. This is not a native .NET 8 runtime verification.
The environment setting was restored afterward. An existing analyzer-version
warning remains; no SDK, dependency, or build configuration was changed to suppress it.

### Follow-Up Coverage Before Release

1. Extend mocks for certificate/client-assertion credentials; claims and SPA-code combinations;
   mTLS PoP rejection; app-level and request-level extra-query conflicts; benign callbacks and
   extra-body duplicate rejection; wrong/missing response token type and malformed responses.
2. Extend account-isolation tests to cross-tenant and multiple-client RT fixtures, claims-challenge
   recovery, legacy ADAL serialization, and disabled-cache cases. Assert state after each call,
   and ensure ordinary requests cannot return persisted grants and no token values enter diagnostics.
3. Run native .NET 8 and supported .NET Framework tests and the normal release/CI gates. Mobile
   public-API baselines are updated for the existing builder types, but mobile builds were not run.
4. Confirm release-contract details with the service owner, including credential combinations,
   short grant lifetimes and claims challenges. Extend the successful auth-code/OBO/RT lab
   coverage to external RAS redemption and any remaining release scenarios separately.

Mocks prove the SDK behavior against these fixtures. They do not prove Entra issues a valid
ID-JAG, validates its audience/policies correctly, or that an external authorization server accepts it.