# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [string[]] $TargetFramework = @('net8.0', 'net10.0'),
    [string] $OpenSsl = 'openssl',
    [Parameter(Mandatory)][string] $WilsonVersion,
    [string] $ResultsDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$results = if ($ResultsDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsDirectory) } else {
    Join-Path $root "artifacts\mldsa-validation\unit\$([Guid]::NewGuid().ToString('N'))"
}
$filter = 'FullyQualifiedName~ClientAssertionMlDsaTests|FullyQualifiedName~ClientAssertionCryptoAgilityTests|FullyQualifiedName~ConfidentialClientWithCertTests|FullyQualifiedName~ConfidentialClientApplicationExtensibilityTests|FullyQualifiedName~CryptographyTests|FullyQualifiedName~DeviceAuthHelperTests|FullyQualifiedName~PoPTests'
if (-not [Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows)) {
    $filter = "($filter)&TestCategory!=WindowsOnly"
}
$saved = @{}
foreach ($name in @('MSAL_REQUIRE_NATIVE_MLDSA', 'MSAL_REQUIRE_SYMCRYPT', 'MSAL_MLDSA_SIGNATURE_EVIDENCE_DIRECTORY')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    $env:MSAL_REQUIRE_NATIVE_MLDSA = '1'
    $env:MSAL_REQUIRE_SYMCRYPT = '1'
    foreach ($tfm in $TargetFramework) {
        $evidence = Join-Path $results "$tfm-evidence"
        $env:MSAL_MLDSA_SIGNATURE_EVIDENCE_DIRECTORY = $evidence
        & dotnet test (Join-Path $root 'tests\Microsoft.Identity.Test.Unit\Microsoft.Identity.Test.Unit.csproj') `
            -c Release -f $tfm --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM= -p:PlatformTarget=x64 `
            "-p:IdentityModelSymCryptVersion=$WilsonVersion" -p:SymCryptNonShippingValidation=true `
            --filter $filter --logger "trx;LogFileName=$tfm.trx" --results-directory $results `
            -- RunConfiguration.DisableAppDomain=true
        if ($LASTEXITCODE) { throw "ML-DSA validation failed for $tfm." }
        [xml]$trx = Get-Content (Join-Path $results "$tfm.trx") -Raw
        $counters = $trx.TestRun.ResultSummary.Counters
        if ([int]$counters.total -eq 0 -or $counters.total -ne $counters.passed) {
            throw "The required $tfm validation must execute and pass every selected case, without skips."
        }
        $signatures = @(Get-ChildItem $evidence -Filter '*.signature')
        if ($signatures.Count -ne 6) { throw 'Expected all three algorithms and both capability-failure cases.' }
        foreach ($signature in $signatures) {
            $prefix = Join-Path $evidence $signature.BaseName
            & $OpenSsl x509 -inform DER -in "$prefix.cer" -pubkey -noout -out "$prefix.pub.pem"
            if ($LASTEXITCODE) { throw 'Could not extract the certificate public key.' }
            & $OpenSsl pkeyutl -verify -pubin -inkey "$prefix.pub.pem" -rawin -in "$prefix.input" -sigfile $signature.FullName
            if ($LASTEXITCODE) { throw "OpenSSL verification failed for $($signature.BaseName)." }
        }
    }
}
finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}
