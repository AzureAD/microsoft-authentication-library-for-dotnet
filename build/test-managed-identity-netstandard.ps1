# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [string] $BuildConfiguration = 'Release',
    [ValidateSet('netstandard2.0', 'net462')][string] $TargetFramework = 'netstandard2.0',
    [ValidateSet('v2', 'v1')][string] $Scenario
)

$ErrorActionPreference = 'Stop'

if (-not [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
    throw 'This check must run on Windows so the OS guard cannot mask a missing target-framework guard.'
}

if (-not $Scenario) {
    $failures = @()
    foreach ($case in @(
        @{ Target = 'netstandard2.0'; Scenario = 'v2' },
        @{ Target = 'netstandard2.0'; Scenario = 'v1' },
        @{ Target = 'net462'; Scenario = 'v1' })) {
        & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $PSCommandPath `
            -BuildConfiguration $BuildConfiguration -TargetFramework $case.Target -Scenario $case.Scenario
        if ($LASTEXITCODE -ne 0) { $failures += "$($case.Target)/$($case.Scenario)" }
    }
    if ($failures.Count) { throw "Compiled-asset regressions failed: $($failures -join ', ')" }
    return
}

# Each child starts without MSAL, inherited source-selection state, or discovery/endpoint caches.
foreach ($name in @('IDENTITY_ENDPOINT', 'IDENTITY_HEADER', 'IMDS_ENDPOINT', 'MSI_ENDPOINT', 'MSI_SECRET',
    'IDENTITY_SERVER_THUMBPRINT', 'DEFAULT_IDENTITY_CLIENT_ID', 'MSAL_MI_DISABLE_IMDS_V2')) {
    [Environment]::SetEnvironmentVariable($name, $null, 'Process')
}
[Environment]::SetEnvironmentVariable('AZURE_POD_IDENTITY_AUTHORITY_HOST', 'http://127.0.0.1:45999', 'Process')
if ([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq 'Microsoft.Identity.Client' }) {
    throw 'MSAL was already loaded; the compiled-asset check requires a fresh process.'
}
$repoRoot = Split-Path $PSScriptRoot -Parent
$msalPath = (Resolve-Path (Join-Path $repoRoot "src\client\Microsoft.Identity.Client\bin\$BuildConfiguration\$TargetFramework\Microsoft.Identity.Client.dll")).Path
$abstractionsPath = (Resolve-Path (Join-Path $repoRoot "tests\Microsoft.Identity.Test.Unit\bin\$BuildConfiguration\net10.0\Microsoft.IdentityModel.Abstractions.dll")).Path
Add-Type -Path $abstractionsPath
Add-Type -Path $msalPath

$assembly = [Microsoft.Identity.Client.ManagedIdentityPopExtensions].Assembly
$actualFramework = $assembly.GetCustomAttributes([Runtime.Versioning.TargetFrameworkAttribute], $false)[0].FrameworkName
$expected = if ($TargetFramework -eq 'netstandard2.0') { '.NETStandard,Version=v2.0' } else { '.NETFramework,Version=v4.6.2' }
if ($actualFramework -ne $expected -or $assembly.Location -ne $msalPath) {
    throw "Expected $msalPath ($expected), but loaded $($assembly.Location) ($actualFramework)."
}
Write-Host "Loaded actual asset: $($assembly.Location) [$actualFramework]"

# Compile the factory against the shared Standard contract; the verified asset above supplies it at runtime.
$factoryReference = Join-Path $repoRoot "src\client\Microsoft.Identity.Client\bin\$BuildConfiguration\netstandard2.0\Microsoft.Identity.Client.dll"
Add-Type -ReferencedAssemblies @(
    $factoryReference,
    (Join-Path $PSHOME 'ref\System.Runtime.dll'),
    (Join-Path $PSHOME 'ref\System.Reflection.dll'),
    (Join-Path $PSHOME 'ref\System.Net.Http.dll'),
    (Join-Path $PSHOME 'ref\System.Net.Primitives.dll'),
    (Join-Path $PSHOME 'ref\netstandard.dll')
) -TypeDefinition @'
using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

public sealed class NetStandardGuardHttpClientFactory : HttpMessageHandler, IMsalHttpClientFactory
{
    public HttpClient Client { get; }
    public int RequestCount { get; private set; }
    public int ComputeCount { get; private set; }
    public bool V2Available { get; set; }
    public static int KeyProviderCalls { get; private set; }

    public NetStandardGuardHttpClientFactory()
    {
        Client = new HttpClient(this, disposeHandler: false);
    }

    public HttpClient GetHttpClient() => Client;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        if (request.RequestUri.Host != "127.0.0.1" || request.Method != HttpMethod.Get)
            throw new InvalidOperationException("Unexpected discovery request: " + request.RequestUri);

        string path = request.RequestUri.AbsolutePath;
        if (path == "/metadata/identity/getplatformmetadata")
            return Task.FromResult(new HttpResponseMessage(V2Available ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound));
        if (path == "/metadata/identity/oauth2/token")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        if (path == "/metadata/instance/compute")
        {
            ComputeCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("{\"osType\":\"Windows\",\"securityProfile\":{\"securityType\":\"TrustedLaunch\"}}")
            });
        }
        throw new InvalidOperationException("Unexpected discovery endpoint: " + path);
    }

    // Tripwire: even the pre-fix discovery must never provision real platform keys.
    public static object CreateKeyProviderTripwire(Type providerType)
    {
        return typeof(NetStandardGuardHttpClientFactory).GetMethod(nameof(CreateLazy))
            .MakeGenericMethod(providerType).Invoke(null, null);
    }

    public static Lazy<T> CreateLazy<T>()
    {
        return new Lazy<T>(() => {
            KeyProviderCalls++;
            throw new InvalidOperationException("Unsupported assets must not access the key provider.");
        });
    }
}
'@

$factory = [NetStandardGuardHttpClientFactory]::new()
$factory.V2Available = $Scenario -eq 'v2'
try {
    $app = [Microsoft.Identity.Client.ManagedIdentityApplicationBuilder]::Create(
        [Microsoft.Identity.Client.AppConfig.ManagedIdentityId]::SystemAssigned
    ).WithHttpClientFactory($factory).Build()

    $flags = [Reflection.BindingFlags]'Instance,Public,NonPublic'
    $bundle = $assembly.GetType('Microsoft.Identity.Client.ClientApplicationBase').GetProperty('ServiceBundle', $flags).GetValue($app)
    $proxy = $bundle.GetType().GetProperty('PlatformProxy', $flags).GetValue($bundle)
    $field = $assembly.GetType('Microsoft.Identity.Client.PlatformsCommon.Shared.AbstractPlatformProxy').GetField('_miKeyProvider', $flags)
    $field.SetValue($proxy, [NetStandardGuardHttpClientFactory]::CreateKeyProviderTripwire($field.FieldType.GenericTypeArguments[0]))

    $capabilities = $app.GetManagedIdentityCapabilitiesAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if ($capabilities.Source.ToString() -ne 'Imds' -or
        $capabilities.MaxSupportedBindingStrength.ToString() -ne 'None' -or $capabilities.IsMtlsPopSupportedByHost) {
        throw "$TargetFramework/$Scenario advertised unavailable binding: Source=$($capabilities.Source), Strength=$($capabilities.MaxSupportedBindingStrength), Supported=$($capabilities.IsMtlsPopSupportedByHost)."
    }
    $expectedProbes = if ($Scenario -eq 'v2' -or $TargetFramework -eq 'net462') { 1 } else { 2 }
    if ($factory.RequestCount -ne $expectedProbes -or $factory.ComputeCount -ne 0 -or
        [NetStandardGuardHttpClientFactory]::KeyProviderCalls -ne 0) {
        throw "$TargetFramework/$Scenario must retain source probes without compute grading or key-provider work."
    }
    Write-Host "Passed: $TargetFramework/$Scenario reports Imds/None/false with $expectedProbes mocked probes and no capability grading."
    $discoveryRequestCount = $factory.RequestCount

    $cases = [ordered]@{
        'PoP' = { param($request) [Microsoft.Identity.Client.ManagedIdentityPopExtensions]::WithMtlsProofOfPossession($request) }
        'PoP with options' = { param($request) [Microsoft.Identity.Client.ManagedIdentityPopExtensions]::WithMtlsProofOfPossession($request, [Microsoft.Identity.Client.AppConfig.PoPOptions]::new()) }
        'Bearer over mTLS' = { param($request) [Microsoft.Identity.Client.ManagedIdentityPopExtensions]::WithRequestOverMtls($request) }
    }

    foreach ($case in $cases.GetEnumerator()) {
        $request = $app.AcquireTokenForManagedIdentity('https://management.azure.com/')
        $rejected = $false
        try {
            & $case.Value $request | Out-Null
        }
        catch {
            $exception = $_.Exception.GetBaseException()
            if ($exception -isnot [Microsoft.Identity.Client.MsalClientException] -or
                $exception.ErrorCode -ne [Microsoft.Identity.Client.MsalError]::MtlsNotSupportedForManagedIdentity) {
                throw
            }
            $rejected = $true
        }

        if (-not $rejected -or $factory.RequestCount -ne $discoveryRequestCount) {
            throw "$($case.Key) must reject $TargetFramework before its own HTTP request."
        }
        Write-Host "Passed: $($case.Key) rejects $TargetFramework without additional HTTP."
    }
}
finally {
    $factory.Client.Dispose()
    $factory.Dispose()
}
