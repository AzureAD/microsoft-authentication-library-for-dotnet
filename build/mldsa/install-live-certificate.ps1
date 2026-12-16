# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $Thumbprint,
    [ValidateSet('CurrentUser', 'LocalMachine')][string] $StoreLocation = 'LocalMachine',
    [Parameter(Mandatory)][string] $OwnershipDirectory,
    [Parameter(Mandatory)][string] $JobId,
    [Parameter(Mandatory)][int] $Attempt
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\live-certificate-ownership.ps1"
if ($Thumbprint -notmatch '\A[0-9A-Fa-f]{40}\z') { throw 'An exact certificate thumbprint is required.' }
$recordPath = Get-LiveCertificateRecordPath $OwnershipDirectory $JobId $Attempt
$owner = "$JobId-$Attempt"
$directory = Join-Path ([IO.Path]::GetFullPath($OwnershipDirectory)) ("$owner-" + [Guid]::NewGuid().ToString('N'))
$pfx = Join-Path $directory 'credential.pfx'
$bytes = $null
$prepared = $null
try {
    Invoke-LiveCertificateLock {
        Protect-LiveCertificateDirectory $OwnershipDirectory
        $record = Read-LiveCertificateRecord $recordPath $JobId $Attempt
        $existing = Get-LiveCertificate $StoreLocation $Thumbprint
        if ($existing) {
            try {
                [MsalLiveCredentials.Store]::RequireUsable($existing)
                $identity = [MsalLiveCredentials.Store]::Identity($existing)
                if (-not $identity) { throw 'The existing certificate has no persisted private key identity.' }
                $prior = @($record.Entries | Where-Object { -not $_.Complete -and $_.Thumbprint -eq $Thumbprint -and $_.StoreLocation -eq $StoreLocation })
                if ($prior.Count -eq 0) {
                    $record.Entries += [pscustomobject]@{
                        Thumbprint = $Thumbprint; StoreLocation = $StoreLocation; Key = $identity; Owned = $false; Complete = $false
                    }
                    Save-LiveCertificateRecord $record $recordPath
                    $prior = @($record.Entries[-1])
                }
                if ($prior.Count -ne 1 -or -not (Test-LiveCertificateKeyIdentity $prior[0].Key $identity)) {
                    throw 'The existing certificate no longer matches this job attempt record.'
                }
                if (-not $prior[0].Owned) { [MsalLiveCredentials.Store]::Borrow($identity, $owner, $true) }
                Write-Output "Reused existing certificate $Thumbprint without importing or claiming ownership."
                return
            }
            finally { $existing.Dispose() }
        }
        if (-not $env:MSAL_LIVE_CERTIFICATE_SECRET) { throw 'The Key Vault PFX secret is missing.' }
        # Journal temporary paths before creation so cancellation during setup is recoverable.
        $record.TemporaryDirectories += $directory
        Save-LiveCertificateRecord $record $recordPath
        Protect-LiveCertificateDirectory $directory
        $bytes = [Convert]::FromBase64String($env:MSAL_LIVE_CERTIFICATE_SECRET)
        try {
            [IO.File]::WriteAllBytes($pfx, $bytes)
            $prepared = [MsalLiveCredentials.Store]::Prepare($bytes, $Thumbprint)
            try {
                $machine = $StoreLocation -eq 'LocalMachine'
                $name = 'msal-live-' + [Guid]::NewGuid().ToString('N')
                if ([MsalLiveCredentials.Store]::Exists($name, $machine)) { throw 'The proposed key name already exists.' }
                $record.Entries += [pscustomobject]@{
                    Thumbprint = $Thumbprint; StoreLocation = $StoreLocation; Owned = $true; Complete = $false
                    Key = [pscustomobject]@{ Name = $name; Provider = [MsalLiveCredentials.Store]::Provider; Machine = $machine; ProviderType = 0 }
                }
                Save-LiveCertificateRecord $record $recordPath
                [MsalLiveCredentials.Store]::ImportKey($prepared, $name, $machine, $owner)
                # Do not replace a certificate provisioned by a non-cooperating process during preparation.
                $concurrent = Get-LiveCertificate $StoreLocation $Thumbprint
                if ($concurrent) { $concurrent.Dispose(); throw 'The certificate appeared during installation; refusing to replace it.' }
                [MsalLiveCredentials.Store]::AddCertificate($prepared.Certificate, $name, $machine)
                $installed = Get-LiveCertificate $StoreLocation $Thumbprint
                try {
                    if (-not $installed -or -not (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($installed)) $record.Entries[-1].Key)) {
                        throw 'The installed certificate does not reference the job-owned key.'
                    }
                    [MsalLiveCredentials.Store]::RequireUsable($installed)
                }
                finally { if ($installed) { $installed.Dispose() } }
            }
            finally { if ($prepared) { $prepared.Dispose() } }
        }
        finally { if ($bytes) { [Array]::Clear($bytes, 0, $bytes.Length) } }
        Write-Output "Installed job-owned certificate $Thumbprint into $StoreLocation\My."
    }
}
finally {
    try {
        if (Test-Path -LiteralPath $pfx) { Remove-Item -LiteralPath $pfx -Force }
    }
    finally {
        if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Force }
        Remove-Item Env:\MSAL_LIVE_CERTIFICATE_SECRET -ErrorAction SilentlyContinue
    }
}
