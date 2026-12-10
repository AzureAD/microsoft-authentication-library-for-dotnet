# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [string[]] $TargetFramework = @('net8.0', 'net10.0'),
    [string] $ResultsDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$results = if ($ResultsDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsDirectory) } else {
    Join-Path $root "artifacts\mldsa-validation\unit\$([Guid]::NewGuid().ToString('N'))"
}
New-Item -ItemType Directory -Force -Path $results | Out-Null
$filter = 'FullyQualifiedName~ClientAssertionCompositeTests|FullyQualifiedName~ClientAssertionMlDsaTests|FullyQualifiedName~ClientAssertionCryptoAgilityTests|FullyQualifiedName~ConfidentialClientWithCertTests|FullyQualifiedName~ConfidentialClientApplicationExtensibilityTests|FullyQualifiedName~CryptographyTests|FullyQualifiedName~DeviceAuthHelperTests|FullyQualifiedName~PoPTests'
if (-not [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
    $filter = "($filter)&TestCategory!=WindowsOnly"
}
$saved = @{}
foreach ($name in @('MSAL_REQUIRE_NATIVE_MLDSA')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    $env:MSAL_REQUIRE_NATIVE_MLDSA = '1'
    foreach ($tfm in $TargetFramework) {
        & dotnet test (Join-Path $root 'tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj') `
            -c Release -f $tfm --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM= `
            --filter $filter --logger "trx;LogFileName=$tfm.trx" --results-directory $results `
            -- RunConfiguration.DisableAppDomain=true
        if ($LASTEXITCODE) { throw "ML-DSA validation failed for $tfm." }
        [xml]$trx = Get-Content (Join-Path $results "$tfm.trx") -Raw
        $counters = $trx.TestRun.ResultSummary.Counters
        if ([int]$counters.total -eq 0 -or $counters.total -ne $counters.passed) {
            throw "The required $tfm validation must execute and pass every selected case, without skips."
        }
    }
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}
