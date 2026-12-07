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
$root = Split-Path $PSScriptRoot -Parent
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
& "$PSScriptRoot\prepare-mldsa-consumer.ps1" -ArtifactDirectory $ArtifactDirectory -OutputDirectory $output -DependencySource $DependencySource
if (-not $OpenSsl -and $Layer -eq 'Integration') {
    $OpenSsl = & "$PSScriptRoot\get-mldsa-validation-openssl.ps1" -OutputDirectory "$output\tools"
    Copy-Item "$output\tools\tool-evidence.json" "$output\results"
}
$saved = @{}
foreach ($name in @('MSAL_MLDSA_WORK', 'MSAL_MLDSA_REPOSITORY', 'MSAL_MLDSA_OPENSSL')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $env:MSAL_MLDSA_WORK = $output
    $env:MSAL_MLDSA_REPOSITORY = $root
    $env:MSAL_MLDSA_OPENSSL = $OpenSsl
    $category = if ($Layer -eq 'Integration') { 'MlDsaIntegration' } else { 'MlDsaE2E' }
    $expected = if ($Layer -eq 'Integration') { 66 } else { 4 }
    & dotnet test "$root\tests\Microsoft.Identity.Test.Integration.netcore\Microsoft.Identity.Test.Integration.netcore.csproj" `
        -c Release --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM= --filter "TestCategory=$category" `
        --logger "trx;LogFileName=$category.trx" --results-directory "$output\results"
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
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
