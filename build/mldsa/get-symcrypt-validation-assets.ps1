# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

# Developer/CI acquisition only. MSAL never downloads native code at application runtime.
param(
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')]
    [string[]] $RuntimeIdentifier = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64'),
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\..\artifacts\symcrypt')
)

$ErrorActionPreference = 'Stop'
$lock = Get-Content (Join-Path $PSScriptRoot 'symcrypt-assets.json') -Raw | ConvertFrom-Json
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Force $output | Out-Null
foreach ($asset in $lock.assets | Where-Object { $_.rid -in $RuntimeIdentifier }) {
    $archive = Join-Path $output $asset.name
    if (-not (Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest -Uri "https://github.com/$($lock.repository)/releases/download/$($lock.tag)/$($asset.name)" `
            -OutFile $archive -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $asset.sha256) {
        throw "Checksum mismatch for $($asset.name)."
    }
    $extracted = Join-Path $output "extracted\$($asset.rid)"
    New-Item -ItemType Directory -Force $extracted | Out-Null
    if ($asset.name.EndsWith('.zip', [StringComparison]::Ordinal)) {
        Expand-Archive -LiteralPath $archive -DestinationPath $extracted -Force
    }
    else {
        & tar -xzf $archive -C $extracted
        if ($LASTEXITCODE) { throw "Could not extract $($asset.name)." }
    }
    $binary = Join-Path $extracted $asset.binary
    if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) {
        throw "The pinned archive did not contain $($asset.binary)."
    }
    $native = Join-Path $output "runtimes\$($asset.rid)\native"
    New-Item -ItemType Directory -Force $native | Out-Null
    $name = if ($asset.rid.StartsWith('win-', [StringComparison]::Ordinal)) { 'symcrypt.dll' } else { 'libsymcrypt.so' }
    Copy-Item -LiteralPath $binary -Destination (Join-Path $native $name) -Force
    foreach ($notice in @('LICENSE.txt', 'NOTICE.txt')) {
        Copy-Item -LiteralPath (Join-Path $extracted $notice) -Destination (Join-Path $native $notice) -Force
    }
    Write-Host "Verified $($asset.rid): $($asset.name) SHA256=$($asset.sha256)"
}
