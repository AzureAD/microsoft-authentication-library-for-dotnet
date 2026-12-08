# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [string] $MergeScript = (Join-Path $PSScriptRoot 'merge-net8-mobile-packages.ps1'),
    [string] $OnlyCase
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
$root = Join-Path ([IO.Path]::GetTempPath()) "msal-mobile-merge-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null

function Add-TextEntry($Archive, $Name, $Text) {
    $stream = $Archive.CreateEntry($Name).Open()
    $writer = [IO.StreamWriter]::new($stream)
    try { $writer.Write($Text) } finally { $writer.Dispose() }
}

function Read-TextEntry($Archive, $Name) {
    $reader = [IO.StreamReader]::new($Archive.GetEntry($Name).Open())
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function New-Fixture(
    $Name,
    $CompatibilityVersion = '1.2.3',
    $PrimaryVersion = '1.2.3',
    $CompatibilitySymbolsVersion,
    $SymbolsVersion,
    [switch]$MissingIos,
    [switch]$MissingIosPdb,
    [switch]$MissingModernPdb) {
    $repository = Join-Path $root $Name
    $project = Join-Path $repository 'src\client\Microsoft.Identity.Client'
    $bin = Join-Path $project 'bin\Release'
    $compatibility = Join-Path $repository 'artifacts\net8-mobile'
    New-Item -ItemType Directory -Path $bin, $compatibility -Force | Out-Null
    foreach ($extension in @('.nupkg', '.snupkg')) {
        $assetExtension = if ($extension -eq '.nupkg') { '.dll' } else { '.pdb' }
        foreach ($old in @($false, $true)) {
            $directory = if ($old) { $compatibility } else { $bin }
            $version = if ($old) { $CompatibilityVersion } else { $PrimaryVersion }
            if ($extension -eq '.snupkg') {
                if ($SymbolsVersion) { $version = $SymbolsVersion }
                if ($old -and $CompatibilitySymbolsVersion) { $version = $CompatibilitySymbolsVersion }
            }
            $frameworks = if ($old) {
                @('net8.0-android34.0', 'net8.0-ios18.0')
            } else {
                @('net8.0', 'net10.0', 'net10.0-android36.0', 'net10.0-ios26.0')
            }
            $archive = [IO.Compression.ZipFile]::Open(
                (Join-Path $directory "Microsoft.Identity.Client.1.2.3$extension"),
                [IO.Compression.ZipArchiveMode]::Create)
            try {
                $groups = ($frameworks | ForEach-Object {
                    "<group targetFramework=`"$_`"><dependency id=`"Microsoft.IdentityModel.Abstractions`" version=`"8.14.0`" /></group>"
                }) -join ''
                Add-TextEntry $archive 'Microsoft.Identity.Client.nuspec' "<package xmlns=`"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd`"><metadata><id>Microsoft.Identity.Client</id><version>$version</version><dependencies>$groups</dependencies></metadata></package>"
                foreach ($framework in $frameworks) {
                    if ($old -and $MissingIos -and $framework -like '*ios*') { continue }
                    if ($old -and $MissingIosPdb -and $extension -eq '.snupkg' -and $framework -like '*ios*') { continue }
                    if (-not $old -and $MissingModernPdb -and $extension -eq '.snupkg' -and $framework -like '*ios*') { continue }
                    Add-TextEntry $archive "lib/$framework/Microsoft.Identity.Client$assetExtension" "original-$framework"
                    if ($old) {
                        $target = if ($framework -like '*android*') { 'net8.0-android' } else { 'net8.0-ios' }
                        $output = Join-Path $bin $target
                        New-Item -ItemType Directory -Path $output -Force | Out-Null
                        Set-Content (Join-Path $output "Microsoft.Identity.Client$assetExtension") "staged-signed-$framework" -NoNewline
                    }
                }
            }
            finally { $archive.Dispose() }
        }
    }
    return $project
}

function Test-SuccessfulComposition {
    $core = Join-Path $PSScriptRoot '..\src\client\Microsoft.Identity.Client'
    $intermediate = Join-Path $core 'obj'
    New-Item -ItemType Directory -Path $intermediate -Force | Out-Null
    $oldJar = Join-Path $intermediate "sdk10-intermediate-$([Guid]::NewGuid().ToString('N')).jar"
    New-Item -ItemType File -Path $oldJar | Out-Null
    try {
        $evaluation = & dotnet msbuild (Join-Path $core 'Microsoft.Identity.Client.csproj') -nologo `
            -getItem:None -p:TargetFramework=net8.0 -p:INCLUDE_MOBILE_AND_LEGACY_TFM=true `
            -p:MobileTargetFrameworkVersion=8.0 "-p:BaseIntermediateOutputPath=$root\obj\"
        if ($LASTEXITCODE -ne 0) { throw 'Evaluating compatibility build inputs failed.' }
        $inputs = ($evaluation | ConvertFrom-Json).Items.None
        if ($inputs | Where-Object { $_.FullPath -eq [IO.Path]::GetFullPath($oldJar) }) {
            throw 'SDK 10 intermediates must not become SDK 8 source inputs.'
        }
        Write-Host 'Passed: compatibility builds exclude the existing SDK 10 intermediate tree.'
    }
    finally {
        Remove-Item -LiteralPath $oldJar
    }

    $project = New-Fixture 'valid'
    & $MergeScript -ProjectDirectory $project
    & $MergeScript -ProjectDirectory $project
    foreach ($extension in @('.nupkg', '.snupkg')) {
        $assetExtension = if ($extension -eq '.nupkg') { '.dll' } else { '.pdb' }
        $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $project "bin\Release\Microsoft.Identity.Client.1.2.3$extension"))
        try {
            foreach ($framework in @('net8.0-android34.0', 'net8.0-ios18.0')) {
                if ((Read-TextEntry $archive "lib/$framework/Microsoft.Identity.Client$assetExtension") -cne "staged-signed-$framework") {
                    throw 'The combined package must contain staged, potentially signed binaries.'
                }
            }
            foreach ($framework in @('net8.0', 'net10.0', 'net10.0-android36.0', 'net10.0-ios26.0')) {
                if ((Read-TextEntry $archive "lib/$framework/Microsoft.Identity.Client$assetExtension") -cne "original-$framework") {
                    throw "The modern asset was modified: $framework"
                }
            }
            [xml]$manifest = Read-TextEntry $archive 'Microsoft.Identity.Client.nuspec'
            $groups = @($manifest.package.metadata.dependencies.group)
            if ($groups.Count -ne 6 -or @($groups.targetFramework | Select-Object -Unique).Count -ne 6) {
                throw 'Both compatibility dependency groups must be retained alongside the modern groups.'
            }
        }
        finally { $archive.Dispose() }
    }
    Write-Host 'Passed: repeated composition, exact staged bytes, modern contents, dependency groups, and .NET 8/9/10 mobile selection. Fixtures do not prove signing.'
}

try {
    if (-not $OnlyCase) { Test-SuccessfulComposition }
    $cases = @(
        @{ Name = 'version-mismatch'; Arguments = @{ CompatibilityVersion = '9.9.9' }; Error = '*IDs and versions must match*' },
        @{ Name = 'missing-ios'; Arguments = @{ MissingIos = $true }; Error = '*Missing compatibility asset*' },
        @{ Name = 'symbols-version'; Arguments = @{ CompatibilitySymbolsVersion = '9.9.9' }; Error = '*IDs and versions must match*' },
        @{ Name = 'symbols-ios-pdb'; Arguments = @{ MissingIosPdb = $true }; Error = '*Missing compatibility asset*' },
        @{ Name = 'missing-symbols'; Arguments = @{}; Error = '*Missing primary or .NET 8 compatibility package*'; RemovePath = 'artifacts\net8-mobile\Microsoft.Identity.Client.1.2.3.snupkg' },
        @{ Name = 'missing-primary-symbols'; Arguments = @{}; Error = '*Missing primary or .NET 8 compatibility package*'; RemovePath = 'src\client\Microsoft.Identity.Client\bin\Release\Microsoft.Identity.Client.1.2.3.snupkg' },
        @{ Name = 'symbols-pair-version'; Arguments = @{ SymbolsVersion = '9.9.9' }; Error = '*IDs and versions must match*' },
        @{ Name = 'invalid-version'; Arguments = @{ PrimaryVersion = 'not-a-version'; CompatibilityVersion = 'not-a-version' }; Error = '*Invalid package version*' },
        @{ Name = 'missing-modern-pdb'; Arguments = @{ MissingModernPdb = $true }; Error = '*Missing modern symbol asset*' },
        @{ Name = 'missing-staged-pdb'; Arguments = @{}; Error = '*Missing staged mobile build output*'; RemovePath = 'src\client\Microsoft.Identity.Client\bin\Release\net8.0-ios\Microsoft.Identity.Client.pdb' },
        @{ Name = 'malformed-symbols'; Arguments = @{}; Error = '*preparing*'; Corrupt = $true },
        @{ Name = 'malformed-symbol-manifest'; Arguments = @{}; Error = '*preparing*'; CorruptManifest = $true }
    )
    if ($OnlyCase) {
        $cases = @($cases | Where-Object Name -EQ $OnlyCase)
        if ($cases.Count -ne 1) { throw "Unknown regression case: $OnlyCase" }
    }
    foreach ($case in $cases) {
        $arguments = $case.Arguments
        $project = New-Fixture $case.Name @arguments
        $repository = Split-Path (Split-Path (Split-Path $project -Parent) -Parent) -Parent
        if ($case.RemovePath) { Remove-Item -LiteralPath (Join-Path $repository $case.RemovePath) }
        if ($case.Corrupt) {
            Set-Content -LiteralPath (Join-Path $repository 'artifacts\net8-mobile\Microsoft.Identity.Client.1.2.3.snupkg') -Value 'not a ZIP archive'
        }
        if ($case.CorruptManifest) {
            $archive = [IO.Compression.ZipFile]::Open(
                (Join-Path $repository 'artifacts\net8-mobile\Microsoft.Identity.Client.1.2.3.snupkg'),
                [IO.Compression.ZipArchiveMode]::Update)
            try {
                $archive.GetEntry('Microsoft.Identity.Client.nuspec').Delete()
                Add-TextEntry $archive 'Microsoft.Identity.Client.nuspec' '<package><metadata>'
            }
            finally { $archive.Dispose() }
        }
        $bin = Join-Path $project 'bin\Release'
        $before = @{}
        foreach ($extension in @('.nupkg', '.snupkg')) {
            $path = Join-Path $bin "Microsoft.Identity.Client.1.2.3$extension"
            if (Test-Path -LiteralPath $path) { $before[$path] = (Get-FileHash -LiteralPath $path).Hash }
        }
        $rejected = $false
        try {
            & $MergeScript -ProjectDirectory $project
        }
        catch {
            if ($_.Exception.Message -notlike $case.Error) { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw "$($case.Name) was not rejected." }
        foreach ($path in $before.Keys) {
            if ((Get-FileHash -LiteralPath $path).Hash -cne $before[$path]) {
                throw "$($case.Name) changed the original $([IO.Path]::GetExtension($path)) before all inputs were validated."
            }
        }
        if (Get-ChildItem -LiteralPath $bin -Recurse -Filter '*.tmp' -File) {
            throw "$($case.Name) left temporary package output behind."
        }
        Write-Host "Passed: $($case.Name) rejected with both originals unchanged and no temporary outputs."
    }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
