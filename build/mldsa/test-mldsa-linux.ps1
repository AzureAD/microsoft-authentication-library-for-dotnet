# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.
param(
    [Parameter(Mandatory)][string] $ArtifactDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $DependencySource = 'https://api.nuget.org/v3/index.json'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Set-Location $root
if (-not ((& openssl list -key-managers) -match 'ML-DSA-87')) { throw 'An ML-DSA-capable OpenSSL is required.' }
& "$PSScriptRoot/get-symcrypt-validation-assets.ps1"
foreach ($project in @('tests/Microsoft.Identity.Test.Unit/Microsoft.Identity.Test.Unit.csproj',
    'tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.NetCore.csproj')) {
    dotnet restore $project -p:INCLUDE_MOBILE_AND_LEGACY_TFM= --source $DependencySource
    if ($LASTEXITCODE) { throw "Restore failed: $project" }
}
& "$PSScriptRoot/test-mldsa.ps1" -TargetFramework net10.0 -OpenSsl openssl -ResultsDirectory "$OutputDirectory/provider"
dotnet build src/client/Microsoft.Identity.Client/Microsoft.Identity.Client.csproj -c Release --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM=
if ($LASTEXITCODE) { throw 'Package guard product inputs failed to build.' }
& "$PSScriptRoot/test-mldsa-integration.ps1" -ArtifactDirectory $ArtifactDirectory -OutputDirectory "$OutputDirectory/package" -OpenSsl openssl -DependencySource $DependencySource
