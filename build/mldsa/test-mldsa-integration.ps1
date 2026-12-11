# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $ArtifactDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $DependencySource = 'https://api.nuget.org/v3/index.json',
    [string] $OpenSsl,
    [ValidateSet('Integration', 'E2E')][string] $Layer = 'Integration'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$manifest = Get-Content "$ArtifactDirectory\package-evidence.json" -Raw | ConvertFrom-Json
& "$PSScriptRoot\prepare-mldsa-consumer.ps1" -ArtifactDirectory $ArtifactDirectory -OutputDirectory $output -DependencySource $DependencySource
if (-not $OpenSsl -and $Layer -eq 'Integration') {
    $OpenSsl = & "$PSScriptRoot\get-mldsa-validation-openssl.ps1" -OutputDirectory "$output\tools"
    Copy-Item "$output\tools\tool-evidence.json" "$output\results"
}
$saved = @{}
$liveConfig = $null
foreach ($name in @('MSAL_MLDSA_WORK', 'MSAL_MLDSA_REPOSITORY', 'MSAL_MLDSA_OPENSSL', 'MSAL_MLDSA_LIVE_CONFIG', 'MSAL_MLDSA_E2E_ALGORITHM')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    if ($Layer -eq 'E2E' -and -not $env:MSAL_MLDSA_LIVE_CONFIG) {
        foreach ($name in @('MLDSA_AUTHORITY', 'MLDSA_CLIENT_ID', 'MLDSA_SCOPE', 'MLDSA_ALGORITHM')) {
            $value = [Environment]::GetEnvironmentVariable($name)
            if (-not $value -or $value.StartsWith('$(')) { throw "Required E2E configuration $name is absent." }
        }
        $pfx = if ($env:MLDSA_PFX -and -not $env:MLDSA_PFX.StartsWith('$(')) { $env:MLDSA_PFX } else { $null }
        $thumbprint = if ($env:MLDSA_THUMBPRINT -and -not $env:MLDSA_THUMBPRINT.StartsWith('$(')) { $env:MLDSA_THUMBPRINT } else { $null }
        if (-not $pfx -and -not $thumbprint) { throw 'Required E2E needs the configured secure file or existing store credential.' }
        $manifest = Get-Content "$ArtifactDirectory\package-evidence.json" -Raw | ConvertFrom-Json
        $liveConfig = Join-Path ([IO.Path]::GetTempPath()) ("mldsa-live-" + [guid]::NewGuid().ToString('N') + '.json')
        $backend = if ($env:MLDSA_EXPECTED_BACKEND -and -not $env:MLDSA_EXPECTED_BACKEND.StartsWith('$(')) { $env:MLDSA_EXPECTED_BACKEND } else { $null }
        if ($backend -and $backend -notin 'Native','SymCrypt') { throw 'Expected backend must be Native or SymCrypt.' }
        @{
            Algorithm = $env:MLDSA_ALGORITHM; Authority = $env:MLDSA_AUTHORITY
            ClientId = $env:MLDSA_CLIENT_ID; Scopes = @($env:MLDSA_SCOPE)
            CredentialId = 'configured-live-credential'; SendX5C = $env:MLDSA_X5C -eq 'true'
            PfxPath = $pfx; Thumbprint = $thumbprint; StoreLocation = 'LocalMachine'
            PasswordEnvironmentVariable = 'MSAL_MLDSA_LIVE_PASSWORD'; LoadingFlags = 'EphemeralKeySet'
            Commit = $manifest.commit; PackageSha256 = $manifest.sha256; ExpectedBackend = $backend
        } | ConvertTo-Json | Set-Content $liveConfig
        $env:MSAL_MLDSA_LIVE_CONFIG = $liveConfig
        $env:MSAL_MLDSA_E2E_ALGORITHM = $env:MLDSA_ALGORITHM
    }
    $env:MSAL_MLDSA_WORK = $output
    $env:MSAL_MLDSA_REPOSITORY = $root
    $env:MSAL_MLDSA_OPENSSL = $OpenSsl
    $category = if ($Layer -eq 'Integration') { 'MlDsaIntegration' } else { 'MlDsaE2E' }
    $windowsHost = [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)
    $expected = if ($Layer -eq 'Integration') { if ($windowsHost) { 66 } else { 21 } } else { 4 }
    if ($Layer -eq 'E2E' -and
        (Get-Content $env:MSAL_MLDSA_LIVE_CONFIG -Raw | ConvertFrom-Json).ExpectedBackend -eq 'SymCrypt') { $expected = 3 }
    $filter = "TestCategory=$category"
    if (-not $windowsHost) { $filter += '&TestCategory!=WindowsOnly' }
    $project = Join-Path $root 'tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.NetCore.csproj'
    $results = Join-Path $output 'results'
    & dotnet test $project `
        -c Release --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM= "-p:IdentityModelSymCryptVersion=$($manifest.wilsonVersion)" -p:SymCryptNonShippingValidation=true --filter $filter `
        --logger "trx;LogFileName=$category.trx" --results-directory $results
    $exitCode = $LASTEXITCODE
    $trxPath = "$output\results\$category.trx"
    if (-not (Test-Path -LiteralPath $trxPath)) { throw 'Required MSTest results were not produced.' }
    [xml]$trx = Get-Content $trxPath -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    if ($exitCode -or [int]$counters.total -ne $expected -or [int]$counters.passed -ne $expected) {
        throw "Required $category coverage must execute and pass all $expected cases, with no missing or skipped cases."
    }
}
finally {
    if ($liveConfig) {
        Remove-Item -LiteralPath $liveConfig
        Remove-Item Env:\MSAL_MLDSA_LIVE_CONFIG
    }
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
