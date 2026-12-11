# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.
param(
    [Parameter(Mandatory)][string] $ArtifactDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $WilsonVersion,
    [string] $DependencySource = 'https://api.nuget.org/v3/index.json'
)
$ErrorActionPreference = 'Stop'
$manifest = Get-Content (Join-Path $ArtifactDirectory 'package-evidence.json') -Raw | ConvertFrom-Json
if ($WilsonVersion -ne $manifest.wilsonVersion) { throw 'WilsonVersion must match the exact supplied package artifact.' }
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Set-Location $root
if (-not ((& openssl list -key-managers) -match 'ML-DSA-87')) { throw 'An ML-DSA-capable OpenSSL is required.' }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
[xml]$config = '<configuration><packageSources><clear /></packageSources></configuration>'
foreach ($source in @(@('validation', (Join-Path $ArtifactDirectory 'feed')), @('dependencies', $DependencySource))) {
    $entry = $config.CreateElement('add')
    $entry.SetAttribute('key', $source[0]); $entry.SetAttribute('value', $source[1])
    $null = $config.configuration.packageSources.AppendChild($entry)
}
$config.Save((Join-Path $OutputDirectory 'repository.nuget.config'))
foreach ($project in @('tests/Microsoft.Identity.Test.Unit/Microsoft.Identity.Test.Unit.csproj',
    'tests/Microsoft.Identity.Test.Integration.netcore/Microsoft.Identity.Test.Integration.NetCore.csproj')) {
    dotnet restore $project -p:INCLUDE_MOBILE_AND_LEGACY_TFM= "-p:IdentityModelSymCryptVersion=$WilsonVersion" -p:SymCryptNonShippingValidation=true --configfile (Join-Path $OutputDirectory 'repository.nuget.config')
    if ($LASTEXITCODE) { throw "Restore failed: $project" }
}
& "$PSScriptRoot/test-mldsa.ps1" -TargetFramework net10.0 -OpenSsl openssl -ResultsDirectory "$OutputDirectory/provider" -WilsonVersion $WilsonVersion
dotnet build src/client/Microsoft.Identity.Client/Microsoft.Identity.Client.csproj -c Release --no-restore -p:INCLUDE_MOBILE_AND_LEGACY_TFM= "-p:IdentityModelSymCryptVersion=$WilsonVersion" -p:SymCryptNonShippingValidation=true
if ($LASTEXITCODE) { throw 'Package guard product inputs failed to build.' }
& "$PSScriptRoot/test-mldsa-integration.ps1" -ArtifactDirectory $ArtifactDirectory -OutputDirectory "$OutputDirectory/package" -OpenSsl openssl -DependencySource $DependencySource
