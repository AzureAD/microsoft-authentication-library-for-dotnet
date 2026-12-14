# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $OwnershipDirectory,
    [Parameter(Mandatory)][string] $JobId,
    [Parameter(Mandatory)][int] $Attempt
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\live-certificate-ownership.ps1"
$recordPath = Get-LiveCertificateRecordPath $OwnershipDirectory $JobId $Attempt
Invoke-LiveCertificateLock {
    $record = Read-LiveCertificateRecord $recordPath $JobId $Attempt
    $failures = @()
    foreach ($entry in $record.Entries) {
        if ($entry.Complete) { continue }
        try {
            $deletionOwner = "$JobId-$Attempt"
            if (-not $entry.Owned) {
                $identity = [MsalLiveCredentials.KeyIdentity]::new()
                foreach ($name in @('Name', 'Provider', 'Machine', 'ProviderType')) { $identity.$name = $entry.Key.$name }
                $deletionOwner = [MsalLiveCredentials.Store]::Borrow($identity, "$JobId-$Attempt", $false)
            }
            if ($deletionOwner) {
                if ($entry.Thumbprint -notmatch '\A[0-9A-Fa-f]{40}\z' -or
                    $entry.StoreLocation -notin @('CurrentUser', 'LocalMachine') -or
                    $entry.Key.Name -notmatch '\Amsal-live-[0-9a-f]{32}\z' -or
                    $entry.Key.Provider -cne [MsalLiveCredentials.Store]::Provider -or $entry.Key.ProviderType -ne 0 -or
                    $entry.Key.Machine -ne ($entry.StoreLocation -eq 'LocalMachine')) {
                    throw 'Invalid job-owned credential identity.'
                }
                $exists = [MsalLiveCredentials.Store]::Exists($entry.Key.Name, $entry.Key.Machine)
                if ($exists) {
                    if ($entry.Owned -and -not [MsalLiveCredentials.Store]::RequestDeletion(
                        $entry.Key.Name, $entry.Key.Machine, $deletionOwner)) {
                        $entry | Add-Member -NotePropertyName DeletionDeferred -NotePropertyValue $true -Force
                        Save-LiveCertificateRecord $record $recordPath
                        Write-Output "Deferred cleanup for $($entry.Thumbprint) to its last borrowing job."
                        continue
                    }
                    [MsalLiveCredentials.Store]::RequireUnshared($entry.Key.Name, $entry.Key.Machine, $deletionOwner)
                    Assert-LiveCertificateKeyNotShared $entry
                }
                $certificate = Get-LiveCertificate $entry.StoreLocation $entry.Thumbprint
                try {
                    if ($certificate -and (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($certificate)) $entry.Key)) {
                        $path = "Cert:\$($entry.StoreLocation)\My\$($entry.Thumbprint)"
                        Remove-Item -LiteralPath $path -Force -ErrorAction Stop
                    }
                    if ($exists) {
                        # Use the recorded provider identity even if certificate deletion already
                        # happened, or an interrupted import never added the certificate.
                        [MsalLiveCredentials.Store]::Delete($entry.Key.Name, $entry.Key.Machine)
                    }
                }
                finally { if ($certificate) { $certificate.Dispose() } }
                $remaining = Get-LiveCertificate $entry.StoreLocation $entry.Thumbprint
                try {
                    if ([MsalLiveCredentials.Store]::Exists($entry.Key.Name, $entry.Key.Machine) -or
                        ($remaining -and (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($remaining)) $entry.Key))) {
                        throw 'Certificate or persisted private-key removal could not be verified.'
                    }
                }
                finally { if ($remaining) { $remaining.Dispose() } }
            }
            $entry.Complete = $true
            if ($entry.PSObject.Properties['DeletionDeferred']) { $entry.DeletionDeferred = $false }
            Save-LiveCertificateRecord $record $recordPath
        }
        catch {
            $failures += $entry.Thumbprint
            Write-Warning "Live credential cleanup failed for $($entry.Thumbprint): $($_.Exception.Message)"
        }
    }
    foreach ($directory in $record.TemporaryDirectories) {
        try {
            $fullPath = [IO.Path]::GetFullPath($directory)
            $expectedParent = [IO.Path]::GetFullPath($OwnershipDirectory).TrimEnd('\')
            $leafPattern = '\A' + [regex]::Escape("$JobId-$Attempt-") + '[0-9a-f]{32}\z'
            if ([IO.Path]::GetDirectoryName($fullPath) -ine $expectedParent -or
                [IO.Path]::GetFileName($fullPath) -notmatch $leafPattern) {
                throw 'Invalid job-owned temporary path.'
            }
            $pfx = Join-Path $fullPath 'credential.pfx'
            if (Test-Path -LiteralPath $pfx) { Remove-Item -LiteralPath $pfx -Force -ErrorAction Stop }
            if (Test-Path -LiteralPath $fullPath) { Remove-Item -LiteralPath $fullPath -Force -ErrorAction Stop }
        }
        catch {
            $failures += $directory
            Write-Warning "Live credential temporary-file cleanup failed: $($_.Exception.Message)"
        }
    }
    if ($failures.Count) { throw "Live credential cleanup failed for $($failures.Count) entries. Ownership records retained for retry." }
}
