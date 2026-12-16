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
function Test-Secp256k1Support {
    $key = $null
    try {
        $curve = [System.Security.Cryptography.ECCurve]::CreateFromValue('1.3.132.0.10')
        $key = [System.Security.Cryptography.ECDsa]::Create($curve)
        return $true
    }
    catch {
        if ($_.Exception.GetBaseException() -isnot [PlatformNotSupportedException]) { throw }
        Write-Warning 'secp256k1 unavailable; excluding only native ES256K tests.'
        return $false
    }
    finally {
        if ($null -ne $key) { $key.Dispose() }
    }
}

function Test-CompositeCngSupport {
    # BCL composite support does not guarantee that the Windows key storage provider accepts composite keys.
    $parameters = [System.Security.Cryptography.CngKeyCreationParameters]::new()
    $parameters.Parameters.Add([System.Security.Cryptography.CngProperty]::new(
        'ParameterSetName', [Text.Encoding]::Unicode.GetBytes("44-ECDSA-P256-SHA256`0"),
        [System.Security.Cryptography.CngPropertyOptions]::None))
    $key = $null
    try {
        $key = [System.Security.Cryptography.CngKey]::Create(
            [System.Security.Cryptography.CngAlgorithm]::new('Composite-ML-DSA'), [NullString]::Value, $parameters)
        return $true
    }
    catch {
        $cause = $_.Exception.GetBaseException()
        # NTE_NOT_SUPPORTED or NTE_BAD_ALGID. Other failures must still fail the lane.
        if ($cause -is [System.Security.Cryptography.CryptographicException] -and
            $cause.HResult -in @(-2146893783, -2146893816)) {
            Write-Warning "Composite CNG unavailable ($($cause.HResult)); native composite certificate tests not selected. Portable profile and pure ML-DSA tests remain required."
            return $false
        }
        throw
    }
    finally {
        if ($null -ne $key) { $key.Dispose() }
    }
}

$filter = 'FullyQualifiedName~ClientAssertionMlDsaTests|FullyQualifiedName~ClientAssertionCryptoAgilityTests|FullyQualifiedName~ConfidentialClientWithCertTests|FullyQualifiedName~ConfidentialClientApplicationExtensibilityTests|FullyQualifiedName~CryptographyTests|FullyQualifiedName~DeviceAuthHelperTests|FullyQualifiedName~PoPTests'
if (-not [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
    $filter = "($filter)&TestCategory!=WindowsOnly"
}
elseif (Test-CompositeCngSupport) {
    $filter += '|FullyQualifiedName~ClientAssertionCompositeMlDsaTests'
}
if (-not (Test-Secp256k1Support)) {
    $filter = "($filter)&TestCategory!=RequiresSecp256k1"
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
