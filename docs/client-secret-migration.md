# Migrating from client-secret configuration

MSAL.NET proposes a warning-only soft deprecation of
`ConfidentialClientApplicationBuilder.WithClientSecret(string)` and
`ConfidentialClientApplicationOptions.ClientSecret`. Both APIs remain callable,
but emit `CS0618` and are hidden from IntelliSense. Builds that treat warnings as
errors must migrate or narrowly suppress the diagnostic at intentional legacy
calls.

This is an SDK API recommendation, not removal of Microsoft Entra ID support for
`client_secret`, confidential-client authentication, or the authorization code
flow. Signatures, input validation, configuration binding, credential selection,
token requests, and caching are unchanged. No runtime warning is emitted.
`CreateWithApplicationOptions`, the options type, and read-only
`IAppConfig.ClientSecret` are not deprecated.

The public API baseline files retain the existing signatures: the API analyzer
does not encode these attributes. Metadata tests cover the warning-only and
IntelliSense annotations and the unannotated compatibility surfaces.

## Recommended: a registered certificate

Register the public certificate on the application registration, provision its
private key securely for the application, and arrange certificate rotation.
Changing only the method call is insufficient. MSAL signs the client assertion
for you; do not export or log the private key.

```csharp
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

public static class CertificateClient
{
    // Supply a securely loaded certificate with its private key.
    public static IConfidentialClientApplication Create(
        string clientId, string tenantId, X509Certificate2 certificate)
    {
        return ConfidentialClientApplicationBuilder.Create(clientId)
            .WithTenantId(tenantId)
            .WithCertificate(certificate)
            .Build();
    }
}
```

Keep the certificate usable for the application's lifetime. If an external
provider rotates certificate objects, use the supported dynamic certificate
provider described in the `WithCertificate` XML documentation.

## Supported federation or externally signed assertions

Use the callback overload, not the obsolete string overload, of
`WithClientAssertion`. Return a non-expired assertion. For federation, configure a
federated identity credential on the target application registration with the
issuer, subject, and audience matching the assertion provider.

The following example uses a user-assigned managed identity in an Azure
environment that supports managed identity and trusts it on the target
application. The audience shown is for the public cloud; configure the correct
audience and authority for other clouds.

```csharp
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.AppConfig;

public static class FederatedClient
{
    public static IConfidentialClientApplication Create(
        string clientId, string tenantId, string managedIdentityClientId)
    {
        var managedIdentity = ManagedIdentityApplicationBuilder
            .Create(ManagedIdentityId.WithUserAssignedClientId(managedIdentityClientId))
            .Build();

        return ConfidentialClientApplicationBuilder.Create(clientId)
            .WithTenantId(tenantId)
            .WithClientAssertion(async (AssertionRequestOptions _) =>
            {
                var result = await managedIdentity
                    .AcquireTokenForManagedIdentity("api://AzureADTokenExchange")
                    .ExecuteAsync()
                    .ConfigureAwait(false);
                return result.AccessToken;
            })
            .Build();
    }
}
```

For externally signed assertions, register the signing certificate and have the
callback obtain an appropriately signed, non-expired assertion for the requested
token endpoint. See [client assertions](https://aka.ms/msal-net-client-assertion)
and [managed identity as a federated identity credential](https://learn.microsoft.com/entra/workload-id/workload-identity-federation-config-app-trust-managed-identity).
Reuse the built application and retain the existing token-acquisition flow and
cache configuration.

## Options, JSON, and existing applications

JSON/configuration files do **not** receive compiler warnings. A bound
`ClientSecret` continues to work through `CreateWithApplicationOptions`.
Inventory configuration and secret stores as well as C# call sites when planning
migration. Remove the configured secret when migrating and configure the
certificate or assertion callback on the builder returned by
`CreateWithApplicationOptions(options)`, before `Build()`.

Direct `WithClientSecret` calls still reject null, empty, or whitespace input;
blank options are still ignored. Subsequent credential configuration continues
to take precedence. Existing secret applications need not change flows or PKCE
settings. If a legacy integration must retain the secret API, suppress `CS0618`
only around that intentional use, not project-wide.

## Microsoft.Identity.Web release gate

Microsoft.Identity.Web calls `WithClientSecret` and reads/writes MSAL's
`ConfidentialClientApplicationOptions.ClientSecret`. Its warnings-as-errors
source builds can fail on a package bump even though already compiled
applications retain runtime compatibility. Both legacy `ClientSecret`
configuration and secret-backed `ClientCredentials` must be covered.

Before release, coordinate with Identity.Web owners to:

1. Build Identity.Web against a candidate MSAL package and identify all new
   diagnostics, preserving legacy configuration with narrowly scoped
   compatibility suppressions where necessary.
2. Exercise legacy `ClientSecret`, secret-backed `ClientCredentials`,
   certificate, and supported federation paths against the candidate package;
   verify configuration mapping and token acquisition.
3. Agree on companion migration guidance and package rollout before publishing.

This is a separate release gate, not a claim of owner approval or a prerequisite
to opening the .NET proposal PR. No release or removal date is set.

## Deferred documentation follow-up

Microsoft Learn protocol-page cleanup is separate work: distinguish required
confidential-client authentication from the choice of credential method, lead
with recommended certificate/federation alternatives, and retain supported
secret examples. The SDK warning does not deprecate the authorization code flow
or the protocol's `client_secret` parameter.
