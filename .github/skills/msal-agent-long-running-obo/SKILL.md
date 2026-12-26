---
name: msal-agent-long-running-obo
description: Long-running On-Behalf-Of (OBO) for a Microsoft Entra agent identity in MSAL.NET, with the agent identity blueprint providing the client assertion through an FMI token. Covers token caching across service instances, session keys, and error handling.
---

# Long-Running OBO for Agent Identities

## Overview
A service that works for a user as an agent identity often needs downstream tokens long after the user's token expires.
MSAL.NET long-running OBO (`ILongRunningWebApi`) does one OBO grant when the work starts, and refresh token grants after that.

An agent identity has no credential of its own. Its client assertion is a token that the agent identity blueprint gets with `fmi_path` set to the agent identity client ID.

Reference implementation, public MSAL.NET APIs only: [AgentLongRunningOboClient.cs](AgentLongRunningOboClient.cs)

## When to Use
- The service acts as an agent identity, and the blueprint has the credential (certificate, managed identity, or federated identity credential).
- Users send a token issued to the blueprint, and the work continues after that token expires.
- If the work always ends before the user token expires, use the [OBO flow](../msal-obo-flow/SKILL.md) instead.

## Protocol
| Request | Grant | `client_id` | `client_assertion` | Other parameters |
|---|---|---|---|---|
| Blueprint token | `client_credentials` | Blueprint | Blueprint credential | `scope=api://AzureADTokenExchange/.default`, `fmi_path={agent identity client ID}` |
| Start session | OBO (`jwt-bearer`) | Agent identity | Blueprint token | `assertion={user token}`, `requested_token_use=on_behalf_of` |
| Refresh | `refresh_token` | Agent identity | Blueprint token | Refresh token from the cache |

## Prerequisites
- The audience of the user token is the blueprint (`api://{blueprint client ID}`). Otherwise OBO fails with AADSTS50013.
- Users sign in to a separate client application that has consent for a delegated scope of the blueprint. Otherwise the client gets AADSTS65001. The blueprint can't get the user token itself: ROPC as the blueprint fails with AADSTS82002.
- An admin has granted the agent identity the delegated permissions for the downstream API, for example as permissions inherited from the blueprint. Agent identities can't prompt users for consent.
- A tenant-specific authority. The reference implementation rejects `common`, `organizations`, and `consumers`.
- MSAL.NET 4.68.0 or later (`WithFmiPath`).

## Usage
```csharp
// Once per process. Share the blueprint application across agent identities.
IConfidentialClientApplication blueprint = ConfidentialClientApplicationBuilder
    .Create(blueprintClientId)
    .WithAuthority($"https://login.microsoftonline.com/{tenantId}/")
    .WithCertificate(certificate, sendX5C: true)
    .Build();

// Once per agent identity, for the lifetime of the process.
var agent = new AgentLongRunningOboClient(blueprint, agentIdentityClientId, $"https://login.microsoftonline.com/{tenantId}/");

// Attach a distributed cache, partitioned by SuggestedCacheKey, to agent.AgentApplication.UserTokenCache.

// When the work starts. Always calls the identity provider.
string sessionKey = $"{userObjectId}.{tenantId}.{taskId}";
await agent.StartSessionAsync(userAccessToken, scopes, sessionKey);

// During the work, from any instance that shares the cache.
AuthenticationResult result = await agent.AcquireTokenAsync(scopes, sessionKey);

// When the work ends.
await agent.StopSessionAsync(sessionKey);
```

## Caching
| Token | Cache | Renewed |
|---|---|---|
| Blueprint token | App token cache of the blueprint application, one entry per agent identity | When expired, at the next token request of the agent identity |
| Agent identity access and refresh tokens | User token cache of `AgentApplication`, tagged with the session key | Access token: with the refresh token, when expired or on `forceRefresh` |

- Cache hits don't call the blueprint or the identity provider.
- `TokenCacheNotificationArgs.SuggestedCacheKey` is the session key. Store one session per distributed cache entry, keyed by it. The Microsoft.Identity.Web distributed token cache adapters do this.
- Don't serialize the whole user token cache into one entry. Refresh token cache keys don't include the session key, so two sessions of the same user overwrite each other.
- `SuggestedCacheExpiry` is `null` for long-running OBO. Give distributed cache entries an absolute expiration that covers your longest session.

## Session Keys
- You choose the key and pass it to `StartSessionAsync`. Use one key per user and task, for example `{oid}.{tid}.{taskId}`.
- MSAL finds the refresh token by session key (case-insensitive) and client ID. It doesn't check the user, so never reuse a key for a different user.
- A session belongs to one client ID. The agent identity can't use sessions started by another application, so moving existing sessions to an agent identity requires new user tokens.

## Error Handling
`AgentLongRunningOboClient.RequiresNewSession(exception)` returns `true` when the user must send a new token, and you must call `StartSessionAsync` again:
- `MsalUiRequiredException`: the refresh token is expired or revoked, or the user must satisfy a policy.
- `MsalClientException` with `MsalError.OboCacheKeyNotInCacheError`: the session was never started, was stopped or evicted, or belongs to another client ID.

If a refresh fails with a transient service error, MSAL returns the cached access token while it's valid, and throws otherwise. Retry transient errors.
Blueprint token errors, such as an invalid certificate, are thrown by `StartSessionAsync` and `AcquireTokenAsync`.

## Alternative: Two Hops
If clients can't get user tokens for the blueprint, keep long-running OBO on an existing application, and have it get user tokens for `api://{blueprint client ID}/.default`.
Then call `AcquireTokenOnBehalfOf` on the agent identity application with each of those tokens.
This needs the existing application to have permission to call the blueprint, and adds an OBO grant for each new user token.

## Tests
- Unit tests with mocked HTTP: [AgentLongRunningOboTests.cs](../../../tests/Microsoft.Identity.Test.Unit/RequestsTests/AgentLongRunningOboTests.cs)
- Integration tests in the lab tenant: [AgentLongRunningOboTests.cs](../../../tests/Microsoft.Identity.Test.Integration.netcore/HeadlessTests/AgentLongRunningOboTests.cs). One covers the full flow. The other covers a refresh token grant by the agent identity, with a blueprint token as the client assertion.
