# Confidential-client ID-JAG grant extension

## Status and scope

Local experimental implementation of feature [3782588](https://dev.azure.com/IdentityDivision/Engineering/_workitems/edit/3782588).
The public API remains subject to review. This is the extension of existing user grants,
not an implementation of RFC 8693 token exchange. Automated integration tests cover
authorization-code, refresh-token and OBO ID-JAG issuance in ID4SLAB1.
External RAS redemption and live grant cache hits remain outside that coverage.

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

## Automated ID4SLAB1 integration tests

The `IdJagAutomated` category in
[IdJagLiveTests.cs](../tests/Microsoft.Identity.Test.Integration.netcore/SeleniumTests/IdJagLiveTests.cs)
contains automated authorization-code, refresh-token and OBO scenarios for tenant
`10c419d4-4a50-45b2-aa4e-919fb84df24f` (ID4SLAB1) and the dedicated client application
`74d23e75-cd50-48d0-8da8-5cc19ed5bb89`. These non-secret lab settings are checked into the
fixture; the resolved lab user must belong to ID4SLAB1. Automated OBO reuses the existing `AppS2S` upstream client
`54a2d933-8bf8-483b-a8f8-0a31924f3c1f`, with its existing `http://localhost` Web redirect.
The dedicated client's authorization-code and refresh-token scenarios continue to use
`http://localhost/web`. The scenarios verify grant issuance, persistence, force-refresh and
ordinary-token isolation. Sign-in uses the repository's
`SeleniumExtensions.CreateDefaultWebDriver` and `PerformLogin` helpers with the existing
form-post listener, PKCE verifier and state validation. No person enters a password during
the scenario, and no username/password is embedded in the fixture.

Authorization-code and refresh-token sign-in use `Prompt.Consent` for the dedicated client
in both the authorization URL and Selenium helper. The helper completes the selected lab
user's basic sign-in consent automatically; CI does not wait for a human or require admin
consent. This behavior is restricted to that client. The shared OBO upstream retains
`Prompt.SelectAccount` and its pre-provisioned grant. Automated callback waits are limited
to one minute after browser automation.

### Protected lab prerequisites

1. Use a runner with the standard lab-access certificate `LabAuth.MSIDLab.com` installed
   through the approved lab setup. `LabAuthenticationHelper` uses it to authenticate to
   the protected vaults. Do not copy its private key or credentials into source or chat.
2. The lab user comes from `KeyVaultSecrets.UserPublicCloud` (`User-PublicCloud-Config`)
   through `LabResponseHelper`. The helper obtains the password from the protected credential
   vault. The fixture obtains the expected user object ID from that same configuration;
   it does not embed a user identity or require a separately maintained principal ID.
3. Use the dedicated ID-JAG client, RAS `bd882607-9f3a-47e2-8517-4188efba08ca`, and existing
   `AppS2S` upstream in ID4SLAB1. The client has ID-JAG enabled. Both it and the upstream
   already have the public certificate matching the existing vault certificate named `LabAuth`.
   No new upstream registration, certificate or private-key storage is needed. The tests retrieve
   the certificate's private material in memory through `KeyVaultSecretsProvider`, as the
   existing confidential-client tests do. Do not add a `/web` redirect to the shared upstream;
   the automated OBO fixture deliberately uses its existing root callback.
   Certificate rotation must also update the public certificate registered on these apps;
   the fixture deliberately does not pin a certificate version or thumbprint.
4. The dedicated RAS maps Entra permission `IdJag.Read` to downstream scope `files.read`
   for `https://resource.example.test/api`, and maps the ID-JAG client to RAS client identifier
   `msal-id-jag-client`. The dedicated middle tier exposes `access_as_user` and issues v2 tokens.
   Principal-scoped consent grants authorize only the selected lab user for client-to-RAS
   and upstream-to-middle-tier access. The shared upstream registration and its previous
   consent relationships are unchanged. The fixture contains no directory-provisioning logic.
5. No automated configuration file, extra environment variable, consent-record ID or new
    Key Vault record is required. `CreateAutomatedSettings` combines the checked-in client,
    RAS, resource, scope and deployment values with the existing lab-user configuration.
    Passwords and certificate material remain in their existing protected stores.

The fixture uses only the checked-in lab settings and explicit `dc` route.
Update `AutomatedDeployment` when the approved test deployment changes; it does
not fall back to normal production routing.

### Run the automated tests

Use the existing Selenium runner prerequisites and lab credential setup. These cases carry
`TestCategories.Selenium` and follow the neighboring confidential-client tests' exclusion of
OneBranch builds. They are discovered by the existing integration-test assembly selection;
no new pipeline or credential mechanism is introduced.

Install Chrome and a ChromeDriver matching its browser build. The shared Selenium helper
uses the `CHROMEWEBDRIVER` directory when set, otherwise the test output's `drivers` directory.
Local driver paths are machine-specific and must not be committed.

Run these tests in the same trusted integration jobs as the existing Selenium tests. The
normal lab credentials and browser setup are sufficient; no ID-JAG-specific file is deployed
to the runner. Missing lab access or a missing/wrong-tenant user fails the test instead of
silently skipping for absent local configuration. The existing OneBranch exclusion remains
unchanged.

```powershell
dotnet test tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.netcore.csproj --filter TestCategory=IdJagAutomated
```

Individual categories are `IdJagAutomatedAuthorizationCode`, `IdJagAutomatedRefreshToken`,
and `IdJagAutomatedObo`. There are no interactive test entry points or manual opt-in flags.

Run `TestCategory=IdJagAutomatedPrerequisites` first to check the built-in ID-JAG settings,
lab-user tenant and existing vault application certificate without launching a browser or exercising the
grant flows. This check performs no provisioning or consent operations. The browser scenarios
may record the selected lab user's basic sign-in consent for the dedicated app through the
normal sign-in UI; they do not grant tenant-wide access or provision app registrations.

Run the credential-free configuration, routing and privacy checks with:

```powershell
dotnet test tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.netcore.csproj --filter TestCategory=IdJagLiveConfiguration
```

### Coverage and diagnostics

The suite contains three automated grant scenarios, one protected prerequisite check, and
credential-free validation, routing and privacy tests. There are no manual scenarios in the
fixture. Missing lab credentials fail protected tests instead of silently skipping them.

The OBO scenario obtains an access token for the dedicated middle tier through the shared
upstream app's authorization-code flow. It validates the token's signature, issuer, audience,
lifetime, tenant, user, upstream client and delegated scope before using it as the assertion.
Cache serialization stays in memory, and assertions do not print token contents.

Grant cache-hit assertions run only when the returned grant has more than six minutes remaining.
Shorter lifetimes still exercise persistence, forced refresh and ordinary-token isolation, but
must not be reported as live cache-hit coverage. The HTTP-mocked tests exercise cache hits
with controlled lifetimes. No test redeems a grant at an external RAS.

Optional transport diagnostics use `MSAL_IDJAG_HTTP_CAPTURE_DIR`. Captures retain only allowlisted
protocol fields and diagnostic headers; credentials, tokens and unknown fields are redacted,
and non-JSON response bodies are omitted. Keep these generated captures out of source control.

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