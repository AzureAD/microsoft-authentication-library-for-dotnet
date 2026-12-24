# MSAL Cache Key Extensibility Proposal

This document looks at defining a strategy for extending how tokens are cached internally by MSAL, allowing app developers to cache multiple tokens by a custom key.

## Functional Requirements

- Allow higher level SDKs to extend the default cache key semantics that all MSALs come with.
- Non-breaking changes
- Implementations MUST be consistent across confidential client MSALs
- `AcquireTokenForClient` (client_credentials) MUST support this mechanism. Other confidential client flows (web app, web api, ROPC) SHOULD support it.

## Non-Functional Requirements

- Performance of cache look-up operations does not degrade.
- Forward compatibility strategy - older MSALs must continue to work on the with the same cache as the new ones, to support upgrade scenarios. If this is not possible, an intermediate version of MSAL must be released that supports this.
- Logging must be extended so that MSAL developers can understand a cache miss.

### Example scenarios that will use this extensibility point

- Associate tokens with the client certificate used to obtain them.
- Associtate tokens with the client secrets used to obtain them.
- Allow an application to associate tokens with a SPIFEE type of identifier which is known upfront by the clients.

### Prior art

The cache key schema is defined [here](https://identitydivision.visualstudio.com/DevEx/_git/AuthLibrariesApiReview?path=/SSO/Schema.md) and extended for POP tokens [here](https://identitydivision.visualstudio.com/DevEx/_git/AuthLibrariesApiReview?path=/SSO/change_proposals/11232019-accesstoken_with_authscheme.md). A related cache extensiblity enhancement has been done [here](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/issues/4922).

## Developer Experience

#### MSAL 

```csharp

var app = ConfidentialClientApplicationBuilder.Create("client_id")             
              .WithClientCertifiacte(x509Cert)
              .WithExperimentalFeatures(true)               // All extensiblity APIs remain experimental
              .BuildConcrete();

var result = await app.AcquireTokenForClient("https://graph.microsoft.com/.default")
    .WithAdditionalCacheKeyComponents(new Dictionary<string, string>{ // New API
        {"cert_thubprint", x509Cert.GetSha2THumbprint() }, 
        {"spiffee_id", "37" }
    });
    .ExecuteAsync();   
```

After executing the AcquireToken instruction, MSAL shall associate the token with the existing components - authority, scope and client_id. In addition, it will assocaite the token with "cert_thumbprint" and "spifee_id". 

#### Higher level APIs

Do not expose this logic in higher level APIs.

## Token Schema changes

### Cache Key

Similar to the [POP](https://identitydivision.visualstudio.com/DevEx/_git/AuthLibrariesApiReview?path=/SSO/change_proposals/11232019-accesstoken_with_authscheme.md&_a=preview) enhancement, a new credential type will be used - `atext`.

The access token cache key will also add a suffix composed as follows (all operations are ordinal case sensitive):

1. Take the key-value pair list of components and **order** it alphabetically by the key (e.g. "key1": "val1", "key2": "val2")
1. Concatenate this list  (e.g. "key1val1key2val2")
1. Hash this using SHA256 - (e.g. `cc252f65706f969930208e4b2403435a95f7f7d9c964bd190ae2c6e032938235`)

So for the token in the example above the cache entry will be: 

`-login.microsoftonline.com-atext-client_id-tenant_id-https://graph.microsoft.com/.deafult-cc252f65706f969930208e4b2403435a95f7f7d9c964bd190ae2c6e032938235`

### Cache payload

Each key value pair must be included in the cache payload. Avoid collisions with existing documented keys.

Example: 

```json
{
  "AccessToken": {
    "-login.microsoftonline.com-atext-client_id-tenant_id-https://graph.microsoft.com/.deafult-cc252f65706f969930208e4b2403435a95f7f7d9c964bd190ae2c6e032938235": {
      "home_account_id": "6afc833f-49c0-4fd5-b685-2998a6cc8d8d.469fdeb4-d4fd-4fde-991e-308a78e4bea4",
      "environment": "login.microsoftonline.de",     
      "client_id": "0615b6ca-88d4-4884-8729-b178178f7c27",
      "secret": "omitted",
      "credential_type": "atext", // new!
      "realm": "469fdeb4-d4fd-4fde-991e-308a78e4bea4",
      "target": "https://graph.cloudapi.de/62e90394-69f5-4237-9190-012177145e10 https://graph.cloudapi.de/.default",      
      "cached_at": "1553819803",
      "expires_on": "1553823402",
      "key1": "val1",  // new!
      "key2": "val2",  // new! }
    }
}
```

Note: in case the values contain reserved JSON characters, use standard JSON escape rules to serialize.

### Cache lookup logic

Both the hash value and the actual payload values must be taken into account when performing cache lookups.

### External cache key

MSALs which suggest a distributed cache key must include this differentiator in the cache key

### Interop with POP key

Leave the keyID logic as is. We can come back to this.

### User token cache key

In user flows, only the access tokens will be cached by the new schema. Refresh tokens and Id tokens remain shared. For simplicity, do **not** extend this API to user flows until a few scenarios crop up!

## Acceptance tests

1. The following tests assume a call to `AcquireTokenForClient` with `WithAdditionalCacheKeyComponents` set to "key1"="val1", "key2"="val2". Always assert suggested cache key.

- Call `AcquireTokenForClient` with the same "key1"="val1", "key2"="val2". Assert cache hit.
- Call `AcquireTokenForClient` with no extensibility. Assert cache miss.
- Call `AcquireTokenForClient` with the same "key1"="val1". Assert cache miss.
- Call `AcquireTokenForClient` with the same "key1"="val1", "key2"="foo". Assert cache miss.
- Call `AcquireTokenForClient` with the same "Key1"="val1", "key2"="val2". Assert cache miss (uppercase "K" used in "key1")

2. Forwards compatibility test: old MSAL must function side by side with new MSAL, i.e. old MSAL must ignore the new access token cache entries. 

3. Try to use `WithAdditionalCacheKeyComponents` set to `client_id` -> error
4. POP Access token (all known schemes) and WithAdditionalCacheKeyComponents. Assert external cache key.

## Process-local token cache snapshots

Use the optional `ITokenCacheSnapshotProvider` interface to cache isolated `TokenCacheSnapshot` objects in memory, avoiding JSON serialization on each access. It works with both `AppTokenCache` and `UserTokenCache`.

### Example

For a single application instance using default cache synchronization:

```csharp
TokenCacheSnapshot snapshot = null;

app.AppTokenCache.SetBeforeAccess(args =>
{
    var provider = (ITokenCacheSnapshotProvider)args.TokenCache;
    provider.RestoreSnapshot(snapshot);
});

app.AppTokenCache.SetAfterAccess(args =>
{
    if (args.HasStateChanged)
    {
        snapshot = ((ITokenCacheSnapshotProvider)args.TokenCache).CreateSnapshot();
    }
});
```

### Usage notes

- **Synchronization:** Call snapshot methods inside cache callbacks; they do not acquire locks. Keep MSAL's default synchronization or provide an equivalent. Partitioned providers must select snapshots by cache key and synchronize storage shared across application instances.
- **Isolation:** Capture and restore copy mutable state. Snapshots can be reused across independent caches, but app and user snapshots are not interchangeable.
- **Restore behavior:** Matches `DeserializeMsalV3(payload, shouldClearExistingCache: true)`, including unknown fields and retained application metadata. Restoring `null` clears tokens and accounts but retains metadata and existing unknown top-level fields.
- **Storage:** Snapshots are process-local, not a transport or cross-version format. Use `snapshot.SerializeMsalV3()` for persistent or distributed storage.
- **Security and memory:** Snapshots contain credentials. Never log them; protect them and bound retention. They may retain more memory than JSON bytes.
- **Sizing:** `snapshot.EstimateSizeInBytes()` provides an approximation for cache admission or eviction accounting, with structural sizes calibrated against x64 heap graphs. It is not a hard memory limit: runtime, sharing and provider overhead can make actual usage different. Summing estimates counts immutable data shared across snapshots repeatedly; there is no cross-snapshot ownership tracking. Choose any additional safety margin in the provider rather than assuming one is built into the estimate. Unknown fields can retain the complete original serialized cache; the estimate uses its payload length and, on legacy targets, the materialized structure without serializing those fields, so these estimates are less precise.
- **Limitations:** Unsupported on mobile or with internal cache options such as shared caching.

### Benchmarks

- `TokenCacheSnapshotBenchmarks` compares JSON and snapshots for capture, restore, and warm `AcquireTokenForClient` calls with 1, 10, and 100 tokens per partition.
- `TokenCacheRetentionBenchmarks` reports estimated live memory as `Retained/partition`, using the median of three full-GC measurements. Time and `Allocated` measure the whole batch, not one partition.
- `TokenCacheStrategyBenchmarks` compares three application-token caching strategies: MSAL with snapshots, MSAL with JSON serialization, and an external in-memory cache of `AuthenticationResult` objects with MSAL's internal cache disabled. All three use the same synthetic tokens, two tenant partitions, and 1, 10, or 100 tokens per partition.

Run the three-strategy comparison from the repository root:

```powershell
dotnet run --project tests\Microsoft.Identity.Test.Performance -c Release -f net10.0 -- --filter "*TokenCacheStrategyBenchmarks*"
```

The scenarios are warm hits, misses for an absent scope, and expiry-triggered acquisition of a new access token. Client credentials do not use refresh tokens. Miss/refresh state is reset before each single-invocation iteration, outside the measured operation, so repeated measurements cannot become cache hits. Setup verifies token contents, tenant/scope isolation, network-call counts, external-cache MSAL-call counts, and persistence after each acquisition. Iteration cleanup also checks that every measured miss/refresh makes exactly one mocked HTTP request.

`BenchmarkDotNet.Artifacts\results\token-cache-strategies.md` contains a table of mean time, standard deviation, and allocated bytes for all three strategies, followed by a side-by-side speedup and allocation comparison against JSON. Standard BenchmarkDotNet reports and full JSON results are emitted alongside it. Pipeline 1697 publishes the tables in its build summary and retains the reports as the `performance-benchmarks` artifact.

These are single-threaded, process-local microbenchmarks with mocked HTTP. They do not measure identity-service or distributed-cache latency, concurrent cache access, or stampede protection. External cache hits include an expiry check and bypass MSAL entirely; misses and expired entries acquire through MSAL and update the external cache. Allocations per operation are not retained cache size; use the retention benchmarks for that distinction. Results depend on the machine, runtime, and run and are not performance guarantees.

These benchmarks use local MSAL and are excluded from the existing Identity.Web package mode.
