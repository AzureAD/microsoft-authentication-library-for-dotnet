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
& "$PSScriptRoot\prepare-mldsa-consumer.ps1" -ArtifactDirectory $ArtifactDirectory -OutputDirectory $output -DependencySource $DependencySource
if (-not $OpenSsl -and $Layer -eq 'Integration') {
    $OpenSsl = & "$PSScriptRoot\get-mldsa-validation-openssl.ps1" -OutputDirectory "$output\tools"
    Copy-Item "$output\tools\tool-evidence.json" "$output\results"
}
$saved = @{}
$liveConfig = $null
foreach ($name in @('MSAL_MLDSA_WORK', 'MSAL_MLDSA_REPOSITORY', 'MSAL_MLDSA_OPENSSL', 'MSAL_MLDSA_LIVE_CONFIG', 'MSAL_MLDSA_E2E_ALGORITHM', 'MSAL_REQUIRE_NATIVE_MLDSA')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    if ($Layer -eq 'E2E' -and -not $env:MSAL_MLDSA_LIVE_CONFIG) {
        foreach ($name in @('MLDSA_AUTHORITY', 'MLDSA_CLIENT_ID', 'MLDSA_SCOPE')) {
            $value = [Environment]::GetEnvironmentVariable($name)
            if (-not $value -or $value.StartsWith('$(')) { throw "Required E2E configuration $name is absent." }
        }
        $pfx = if ($env:MLDSA_PFX -and -not $env:MLDSA_PFX.StartsWith('$(')) { $env:MLDSA_PFX } else { $null }
        $thumbprint = if ($env:MLDSA_THUMBPRINT -and -not $env:MLDSA_THUMBPRINT.StartsWith('$(')) { $env:MLDSA_THUMBPRINT } else { $null }
        if (-not $env:MLDSA_CREDENTIALS -and (-not $env:MLDSA_ALGORITHM -or (-not $pfx -and -not $thumbprint))) {
            throw 'Required E2E needs a credential matrix or a configured algorithm and PFX/store credential.'
        }
        $manifest = Get-Content "$ArtifactDirectory\package-evidence.json" -Raw | ConvertFrom-Json
        $liveConfig = Join-Path ([IO.Path]::GetTempPath()) ("mldsa-live-" + [guid]::NewGuid().ToString('N') + '.json')
        $requested = if ($env:MLDSA_CREDENTIALS) { $env:MLDSA_CREDENTIALS | ConvertFrom-Json } else {
            [pscustomobject]@{CredentialId='configured-live-credential';Algorithm=$env:MLDSA_ALGORITHM;Thumbprint=$thumbprint;PfxPath=$pfx}
        }
        $requested = @($requested)
        if ($requested.Count -eq 0) { throw 'The required live credential matrix is empty.' }
        $configurations = @($requested | ForEach-Object {
            @{
                Algorithm = $_.Algorithm; Authority = $env:MLDSA_AUTHORITY
                ClientId = $env:MLDSA_CLIENT_ID; Scopes = @($env:MLDSA_SCOPE)
                CredentialId = $_.CredentialId; SendX5C = $env:MLDSA_X5C -eq 'true'
                DataCenter = $_.DataCenter
                PfxPath = $_.PfxPath; Thumbprint = $_.Thumbprint; StoreLocation = 'LocalMachine'
                PasswordEnvironmentVariable = 'MSAL_MLDSA_LIVE_PASSWORD'; LoadingFlags = 'EphemeralKeySet'
                Commit = $manifest.commit; PackageSha256 = $manifest.sha256
            }
        })
        ConvertTo-Json -InputObject $configurations | Set-Content $liveConfig
        $env:MSAL_MLDSA_LIVE_CONFIG = $liveConfig
        $env:MSAL_MLDSA_E2E_ALGORITHM = $env:MLDSA_ALGORITHM
    }
    $env:MSAL_MLDSA_WORK = $output
    $env:MSAL_MLDSA_REPOSITORY = $root
    $env:MSAL_MLDSA_OPENSSL = $OpenSsl
    $env:MSAL_REQUIRE_NATIVE_MLDSA = '1'
    $category = if ($Layer -eq 'Integration') { 'MlDsaIntegration' } else { 'MlDsaE2E' }
    $windowsHost = [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)
    $expectedDisabled = 0
    $expected = if ($Layer -eq 'E2E') {
        $credentials = Get-Content $env:MSAL_MLDSA_LIVE_CONFIG -Raw | ConvertFrom-Json
        $credentials = @($credentials)
        if ($credentials.Count -eq 0) { throw 'Required live credentials were not configured.' }
        $disabledCredentials = @($credentials | Where-Object { $_.Algorithm -in @('ES384', 'ML-DSA-87') })
        $expectedDisabled = 4 * $disabledCredentials.Count
        if ($disabledCredentials.Count -eq $credentials.Count) {
            throw 'At least one enabled live credential is required; an entirely disabled suite is not a successful live run.'
        }
        4 * $credentials.Count
    } elseif ($windowsHost) { 36 } else { 14 }
    $filter = "TestCategory=$category"
    if (-not $windowsHost) { $filter += '&TestCategory!=WindowsOnly' }
    $project = Join-Path $root 'tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.NetCore.csproj'
    $results = Join-Path $output 'results'
    & dotnet test $project `
        -c Release --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM= --filter $filter `
        --logger "trx;LogFileName=$category.trx" --results-directory $results
    $exitCode = $LASTEXITCODE
    $trxPath = "$output\results\$category.trx"
    if (-not (Test-Path -LiteralPath $trxPath)) { throw 'Required MSTest results were not produced.' }
    [xml]$trx = Get-Content $trxPath -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    $disabledResults = @($trx.TestRun.Results.UnitTestResult | Where-Object outcome -eq 'NotExecuted')
    foreach ($result in $disabledResults) {
        $authorized = @($disabledCredentials | Where-Object {
            $result.testName.Contains('"' + $_.Algorithm + '"') -and
            $result.testName.Contains('"' + $_.CredentialId + '"')
        })
        if ($Layer -ne 'E2E' -or $authorized.Count -ne 1) {
            throw "An unexpected test was skipped: $($result.testName)"
        }
    }
    if ($exitCode -or [int]$counters.total -ne $expected -or
        [int]$counters.passed -ne ($expected - $expectedDisabled) -or
        $disabledResults.Count -ne $expectedDisabled) {
        throw "Required $category coverage needs $($expected - $expectedDisabled) passes and exactly $expectedDisabled explicitly disabled live cases."
    }
}
finally {
    if ($liveConfig) {
        Remove-Item -LiteralPath $liveConfig
        Remove-Item Env:\MSAL_MLDSA_LIVE_CONFIG
    }
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
