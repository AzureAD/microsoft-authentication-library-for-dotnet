# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $Thumbprint,
    [ValidateSet('CurrentUser', 'LocalMachine')][string] $StoreLocation = 'LocalMachine'
)
$ErrorActionPreference = 'Stop'
if ($Thumbprint -notmatch '\A[0-9A-Fa-f]{40}\z') { throw 'An exact certificate thumbprint is required.' }
if (-not $env:MSAL_LIVE_CERTIFICATE_SECRET) { throw 'The Key Vault PFX secret is missing.' }
$directory = Join-Path ([IO.Path]::GetTempPath()) ('msal-live-install-' + [Guid]::NewGuid().ToString('N'))
$pfx = Join-Path $directory 'credential.pfx'
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $acl = Get-Acl $directory
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl',
        'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    Set-Acl -LiteralPath $directory -AclObject $acl
    $bytes = [Convert]::FromBase64String($env:MSAL_LIVE_CERTIFICATE_SECRET)
    [IO.File]::WriteAllBytes($pfx, $bytes)
    [Array]::Clear($bytes, 0, $bytes.Length)
    $imported = @(Import-PfxCertificate -FilePath $pfx -CertStoreLocation "Cert:\$StoreLocation\My")
    if ($imported.Count -ne 1 -or $imported[0].Thumbprint -ne $Thumbprint -or -not $imported[0].HasPrivateKey) {
        throw 'The installed leaf certificate does not match the required credential or has no private key.'
    }
    Write-Output "Installed certificate $Thumbprint with its private key into $StoreLocation\My."
}
finally {
    if (Test-Path -LiteralPath $pfx) { Remove-Item -LiteralPath $pfx -Force }
    Remove-Item -LiteralPath $directory -Force
    Remove-Item Env:\MSAL_LIVE_CERTIFICATE_SECRET -ErrorAction SilentlyContinue
}
