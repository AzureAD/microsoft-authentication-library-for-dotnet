# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

# Run with Windows PowerShell 5.1 and pwsh. These are offline gate tests, not live token tests.
$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('msal-mldsa-gate-' + [guid]::NewGuid().ToString('N'))
$saved = @{}
foreach ($name in @('MSAL_MLDSA_LIVE_CONFIG', 'MLDSA_CREDENTIALS', 'MLDSA_AUTHORITY', 'MLDSA_CLIENT_ID', 'MLDSA_SCOPE')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $scripts = New-Item -ItemType Directory -Path "$fixture\build\mldsa"
    Copy-Item "$PSScriptRoot\test-mldsa-integration.ps1" $scripts.FullName
    @'
param($ArtifactDirectory, $OutputDirectory, $DependencySource)
New-Item -ItemType Directory -Force "$OutputDirectory\results" | Out-Null
'@ | Set-Content "$scripts\prepare-mldsa-consumer.ps1"
    '{"commit":"offline-fixture","sha256":"offline-fixture"}' | Set-Content "$fixture\package-evidence.json"
    $env:MLDSA_AUTHORITY = 'https://example.invalid/tenant'
    $env:MLDSA_CLIENT_ID = 'offline-fixture'
    $env:MLDSA_SCOPE = 'https://example.invalid/.default'

    # Replace only the external test process; run the actual configuration and TRX gate unchanged.
    function dotnet {
        $config = Get-Content $env:MSAL_MLDSA_LIVE_CONFIG -Raw | ConvertFrom-Json
        $config = @($config)
        if ($config.Count -ne $expectedCredentialCount) {
            throw "Credential matrix was not preserved: expected $expectedCredentialCount, got $($config.Count)."
        }
        $rows = @()
        $passed = 0
        foreach ($credential in $config) {
            if ($credential.Algorithm -isnot [string] -or $credential.CredentialId -isnot [string]) {
                throw 'Each credential must retain scalar algorithm and identity fields.'
            }
            $expectedDataCenter = if ($credential.CredentialId -like '*-routed') { 'test-dc' } else { $null }
            if ($credential.DataCenter -cne $expectedDataCenter) {
                throw 'The configured data-center route was lost or added to an unrouted credential.'
            }
            foreach ($framework in @('net462', 'net472', 'net8.0', 'net10.0')) {
                $outcome = if ($credential.Algorithm -in @('ES256', 'ML-DSA-44', 'ML-DSA-65')) { $passed++; 'Passed' } else { 'NotExecuted' }
                $name = [Security.SecurityElement]::Escape(
                    ('Live("{0}","{1}","{2}")' -f $framework, $credential.Algorithm, $credential.CredentialId))
                $rows += '<UnitTestResult testName="' + $name + '" outcome="' + $outcome + '"/>'
            }
        }
        $total = $rows.Count
        "<TestRun><Results>$($rows -join '')</Results><ResultSummary><Counters total=`"$total`" passed=`"$passed`"/></ResultSummary></TestRun>" |
            Set-Content "$env:MSAL_MLDSA_WORK\results\MlDsaE2E.trx"
        $global:LASTEXITCODE = 0
    }

    $single = '{"CredentialId":"p256","Algorithm":"ES256","Thumbprint":"offline-fixture"}'
    $routed = '{"CredentialId":"p256-routed","Algorithm":"ES256","Thumbprint":"offline-fixture","DataCenter":"test-dc"}'
    $matrix = '[' + $single + ',{"CredentialId":"p384","Algorithm":"ES384"},{"CredentialId":"mldsa87","Algorithm":"ML-DSA-87"}]'
    $pure = @'
[
  {"CredentialId":"mldsa44-self","Algorithm":"ML-DSA-44","Thumbprint":"offline-44-self"},
  {"CredentialId":"mldsa44-issued-routed","Algorithm":"ML-DSA-44","Thumbprint":"offline-44-issued","DataCenter":"test-dc"},
  {"CredentialId":"mldsa65-self","Algorithm":"ML-DSA-65","Thumbprint":"offline-65-self"},
  {"CredentialId":"mldsa65-issued-routed","Algorithm":"ML-DSA-65","Thumbprint":"offline-65-issued","DataCenter":"test-dc"}
]
'@
    foreach ($source in @('environment', 'file')) {
        foreach ($case in @(
            @{ Name = 'three-credentials'; Json = $matrix; Count = 3 },
            @{ Name = 'pure-mldsa-certificates'; Json = $pure; Count = 4 },
            @{ Name = 'single-object'; Json = $single; Count = 1 },
            @{ Name = 'single-array'; Json = "[$single]"; Count = 1 },
            @{ Name = 'routed-object'; Json = $routed; Count = 1 },
            @{ Name = 'mixed-routing'; Json = "[$routed,$single]"; Count = 2 }
        )) {
            $expectedCredentialCount = $case['Count']
            $env:MSAL_MLDSA_LIVE_CONFIG = $null
            $env:MLDSA_CREDENTIALS = $null
            if ($source -eq 'environment') {
                $env:MLDSA_CREDENTIALS = $case.Json
            } else {
                $case.Json | Set-Content "$fixture\credentials.json"
                $env:MSAL_MLDSA_LIVE_CONFIG = "$fixture\credentials.json"
            }
            & "$scripts\test-mldsa-integration.ps1" -ArtifactDirectory $fixture `
                -OutputDirectory "$fixture\output" -Layer E2E
            Write-Host "PASS $source/$($case.Name) (PowerShell $($PSVersionTable.PSVersion))"
        }
    }
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
