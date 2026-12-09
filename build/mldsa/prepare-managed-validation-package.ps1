# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $WilsonPackage,
    [string] $DependencySource = 'https://api.nuget.org/v3/index.json'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ($Version -notmatch '^\d+\.\d+\.\d+-mldsa-validation\.') { throw 'Use an explicitly nonshipping MSAL version.' }
if (Test-Path -LiteralPath $output) { throw 'Use a fresh artifact directory.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $WilsonPackage).Path)
try {
    $entry = @($archive.Entries | Where-Object FullName -like '*.nuspec')
    if ($entry.Count -ne 1) { throw 'Expected one Wilson nuspec.' }
    $reader = [IO.StreamReader]::new($entry[0].Open())
    try { [xml]$spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    if ($spec.package.metadata.id -ne 'Microsoft.IdentityModel.SymCrypt') { throw 'Wrong Wilson package ID.' }
    $wilsonVersion = [string]$spec.package.metadata.version
} finally { $archive.Dispose() }
New-Item -ItemType Directory "$output\feed", "$output\consumer", "$output\build" | Out-Null
Copy-Item $WilsonPackage "$output\feed"
[xml]$config = '<configuration><packageSources><clear /></packageSources></configuration>'
foreach ($source in @(@('validation', 'feed'), @('dependencies', $DependencySource))) {
    $entry = $config.CreateElement('add')
    $entry.SetAttribute('key', $source[0]); $entry.SetAttribute('value', $source[1])
    $null = $config.configuration.packageSources.AppendChild($entry)
}
$config.Save("$output\NuGet.Config")
$project = Join-Path $root 'src\client\Microsoft.Identity.Client\Microsoft.Identity.Client.csproj'
$properties = @("-p:IdentityModelSymCryptVersion=$wilsonVersion", '-p:SymCryptNonShippingValidation=true',
    "-p:MicrosoftIdentityClientVersion=$Version", '-p:INCLUDE_MOBILE_AND_LEGACY_TFM=')
& dotnet restore $project @properties --configfile "$output\NuGet.Config"
if ($LASTEXITCODE) { throw 'MSAL package restore failed.' }
& dotnet pack $project -c Release --no-restore @properties -o "$output\feed"
if ($LASTEXITCODE) { throw 'MSAL validation pack failed.' }
$package = Get-Item "$output\feed\Microsoft.Identity.Client.$Version.nupkg"
@{
    commit = (& git -C $root rev-parse HEAD); version = $Version; package = $package.Name
    workingTreeDirty = [bool](& git -C $root status --porcelain)
    sha256 = (Get-FileHash $package.FullName -Algorithm SHA256).Hash
    nonshipping = $true; msalNativeAssetsIncluded = $false
    wilsonVersion = $wilsonVersion; wilsonSha256 = (Get-FileHash $WilsonPackage -Algorithm SHA256).Hash
} | ConvertTo-Json | Set-Content "$output\package-evidence.json"
Get-ChildItem (Join-Path $root 'tests\devapps\MlDsaValidation') -File |
    Where-Object { $_.Extension -in '.cs', '.csproj', '.props', '.manifest' } |
    Copy-Item -Destination "$output\consumer"
foreach ($name in @('prepare-mldsa-consumer.ps1', 'new-mldsa-validation-fixtures.ps1', 'get-mldsa-validation-openssl.ps1')) {
    Copy-Item (Join-Path $PSScriptRoot $name) "$output\build"
}
