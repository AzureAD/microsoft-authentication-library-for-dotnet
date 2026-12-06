# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $ArtifactDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $DependencySource = 'https://api.nuget.org/v3/index.json'
)
$ErrorActionPreference = 'Stop'
$artifact = (Resolve-Path -LiteralPath $ArtifactDirectory).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a fresh consumer directory and package cache.' }
$manifest = Get-Content "$artifact\package-evidence.json" -Raw | ConvertFrom-Json
$package = Join-Path $artifact "feed\$($manifest.package)"
if ((Get-FileHash $package -Algorithm SHA256).Hash -ne $manifest.sha256) { throw 'Package artifact hash mismatch.' }
New-Item -ItemType Directory "$output\consumer", "$output\results" | Out-Null
Copy-Item "$artifact\consumer\*" "$output\consumer"
Copy-Item "$artifact\package-evidence.json" "$output\results"
[xml]$config = '<configuration><packageSources><clear /></packageSources></configuration>'
foreach ($source in @(@('validation', "$artifact\feed"), @('dependencies', $DependencySource))) {
    $entry = $config.CreateElement('add')
    $entry.SetAttribute('key', $source[0]); $entry.SetAttribute('value', $source[1])
    $null = $config.configuration.packageSources.AppendChild($entry)
}
$config.Save("$output\consumer\NuGet.Config")
$project = "$output\consumer\MlDsaValidation.csproj"
& dotnet restore $project "-p:MsalValidationVersion=$($manifest.version)" -p:PlatformTarget=x64 `
    --packages "$output\packages" --configfile "$output\consumer\NuGet.Config"
if ($LASTEXITCODE) { throw 'Clean package restore failed.' }
$restored = "$output\packages\microsoft.identity.client\$($manifest.version)\microsoft.identity.client.$($manifest.version).nupkg"
if ((Get-FileHash $restored -Algorithm SHA256).Hash -ne $manifest.sha256) { throw 'Restored package hash mismatch.' }
foreach ($tfm in @('net10.0', 'net8.0', 'net462', 'net472')) {
    & dotnet build $project -c Release -f $tfm --no-restore "-p:MsalValidationVersion=$($manifest.version)" -p:PlatformTarget=x64
    if ($LASTEXITCODE) { throw "The $tfm package consumer did not build." }
}
$os = Get-CimInstance Win32_OperatingSystem
$windows = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$framework = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full'
@{
    Caption = $os.Caption; BuildNumber = $os.BuildNumber; UpdateBuildRevision = $windows.UBR
    OSArchitecture = $os.OSArchitecture; FrameworkVersion = $framework.Version; FrameworkRelease = $framework.Release
} | ConvertTo-Json | Set-Content "$output\results\platform.json"
