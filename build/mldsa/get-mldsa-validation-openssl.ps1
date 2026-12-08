# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

# Test tooling only: no installation, PATH changes, product assets or customer dependency.
param([Parameter(Mandatory)][string] $OutputDirectory)

$ErrorActionPreference = 'Stop'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$name = 'PortableGit-2.56.1.2-64-bit.7z.exe'
$digest = '61c3b2828a05e801c8b0f70abfd6df3d8af8c25dfd117d96aadb28f6f326f391'
$archive = Join-Path $output $name
New-Item -ItemType Directory -Force $output | Out-Null
if (-not (Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest -UseBasicParsing `
        -Uri "https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2/$name" -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $digest) {
    throw 'The official portable Git archive does not match its published GitHub asset SHA-256.'
}
$tools = Join-Path $output 'portable-git'
$process = Start-Process -FilePath $archive -ArgumentList @('-y', "-o`"$tools`"") -WindowStyle Hidden -Wait -PassThru
if ($process.ExitCode) { throw 'Portable validation-tool extraction failed.' }
$openssl = Join-Path $tools 'usr\bin\openssl.exe'
if (-not (Test-Path -LiteralPath $openssl)) { throw 'The pinned distribution did not contain OpenSSL.' }
$capabilities = & $openssl list -key-managers
if ($LASTEXITCODE -or ($capabilities -join "`n") -notmatch 'ML-DSA-87') {
    throw 'The pinned OpenSSL tool cannot execute ML-DSA validation.'
}
@{
    source = "https://github.com/git-for-windows/git/releases/tag/v2.56.1.windows.2"
    archive = $name; archiveSha256 = $digest; opensslVersion = (& $openssl version)
} | ConvertTo-Json | Set-Content (Join-Path $output 'tool-evidence.json')
Write-Output $openssl
