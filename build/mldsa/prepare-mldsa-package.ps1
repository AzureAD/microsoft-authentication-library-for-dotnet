# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $Version,
    [switch] $WithoutSymCrypt
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a fresh package artifact directory.' }
New-Item -ItemType Directory "$output\feed", "$output\consumer", "$output\build" | Out-Null
$project = Join-Path $root 'src\client\Microsoft.Identity.Client\Microsoft.Identity.Client.csproj'
$arguments = @('pack', $project, '-c', 'Release', "--no-restore", '-p:INCLUDE_MOBILE_AND_LEGACY_TFM=',
    "-p:MicrosoftIdentityClientVersion=$Version", '-o', "$output\feed")
if (-not $WithoutSymCrypt) { $arguments += "-p:MsalSymCryptValidationAssets=$root\artifacts\symcrypt" }
& dotnet @arguments
if ($LASTEXITCODE) { throw 'MSAL validation pack failed.' }
$package = Get-Item "$output\feed\Microsoft.Identity.Client.$Version.nupkg"
@{
    commit = (& git -C $root rev-parse HEAD); version = $Version; package = $package.Name
    workingTreeDirty = [bool](& git -C $root status --porcelain)
    sha256 = (Get-FileHash $package.FullName -Algorithm SHA256).Hash
    nonshipping = $true; symCryptRelease = 'v103.13.0'; symCryptAssets = -not $WithoutSymCrypt
} | ConvertTo-Json | Set-Content "$output\package-evidence.json"
Get-ChildItem (Join-Path $root 'tests\devapps\MlDsaValidation') -File |
    Where-Object { $_.Extension -in '.cs', '.csproj', '.props', '.manifest' } |
    Copy-Item -Destination "$output\consumer"
foreach ($name in @('prepare-mldsa-consumer.ps1', 'new-mldsa-validation-fixtures.ps1', 'get-mldsa-validation-openssl.ps1')) {
    Copy-Item (Join-Path $PSScriptRoot $name) "$output\build"
}
