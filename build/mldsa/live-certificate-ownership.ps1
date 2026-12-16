# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

if (-not ('MsalLiveCredentials.Store' -as [type])) {
    if ($PSVersionTable.PSVersion.Major -le 5) { Add-Type -Path "$PSScriptRoot\LiveCertificateStore.cs" }
    else { Add-Type -Path "$PSScriptRoot\LiveCertificateStore.cs" -CompilerOptions '/define:MODERN_RUNTIME' }
}

function Invoke-LiveCertificateLock([scriptblock] $Action) {
    $mutex = [Threading.Mutex]::new($false, 'Global\MSAL.LiveCertificateLifecycle.v1')
    $held = $false
    try {
        try { $held = $mutex.WaitOne(120000) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw 'Timed out waiting for the live certificate lifecycle lock.' }
        & $Action
    }
    finally {
        if ($held) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

function Protect-LiveCertificateDirectory([string] $Path) {
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl',
        'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    if ($PSVersionTable.PSVersion.Major -le 5) { ([IO.DirectoryInfo]::new($Path)).SetAccessControl($acl) }
    else { [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($Path), $acl) }
}

function Get-LiveCertificateRecordPath([string] $OwnershipDirectory, [string] $JobId, [int] $Attempt) {
    if ($JobId -notmatch '\A[A-Za-z0-9-]{1,128}\z' -or $Attempt -lt 1) { throw 'A valid job ID and attempt are required.' }
    Join-Path ([IO.Path]::GetFullPath($OwnershipDirectory)) "$JobId-$Attempt.json"
}

function Read-LiveCertificateRecord([string] $Path, [string] $JobId, [int] $Attempt) {
    if (Test-Path -LiteralPath $Path) {
        $record = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($record.Version -ne 1 -or $record.JobId -ne $JobId -or $record.Attempt -ne $Attempt) {
            throw 'The certificate ownership record does not belong to this job attempt.'
        }
        $record.Entries = @($record.Entries)
        if (-not $record.PSObject.Properties['TemporaryDirectories']) {
            $record | Add-Member -NotePropertyName TemporaryDirectories -NotePropertyValue @()
        }
        $record.TemporaryDirectories = @($record.TemporaryDirectories)
        return $record
    }
    [pscustomobject]@{ Version = 1; JobId = $JobId; Attempt = $Attempt; Entries = @(); TemporaryDirectories = @() }
}

function Save-LiveCertificateRecord($Record, [string] $Path) {
    $temporary = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temporary, ($Record | ConvertTo-Json -Depth 8))
        [MsalLiveCredentials.Store]::CommitRecord($temporary, $Path)
    }
    finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force } }
}

function Test-LiveCertificateKeyIdentity($Left, $Right) {
    $null -ne $Left -and $null -ne $Right -and
        $Left.Name -ceq $Right.Name -and $Left.Provider -ceq $Right.Provider -and
        $Left.Machine -eq $Right.Machine -and $Left.ProviderType -eq $Right.ProviderType
}

function Get-LiveCertificate([string] $StoreLocation, [string] $Thumbprint) {
    $store = [Security.Cryptography.X509Certificates.X509Store]::new('My', $StoreLocation)
    try {
        $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly -bor
            [Security.Cryptography.X509Certificates.OpenFlags]::OpenExistingOnly)
        foreach ($certificate in $store.Certificates) {
            if ($certificate.Thumbprint -eq $Thumbprint) { $certificate }
            else { $certificate.Dispose() }
        }
    }
    finally { $store.Dispose() }
}

function Assert-LiveCertificateKeyNotShared($Entry) {
    # Check all accessible stores, including certificates with a different thumbprint.
    foreach ($location in @('CurrentUser', 'LocalMachine')) {
        foreach ($store in Get-ChildItem "Cert:\$location" -ErrorAction Stop) {
            try { $certificates = @(Get-ChildItem -LiteralPath "Cert:\$location\$($store.Name)" -ErrorAction Stop) }
            catch [Management.Automation.ItemNotFoundException] { continue } # Registered but not yet created store.
            foreach ($certificate in $certificates) {
                try {
                    if ($location -eq $Entry.StoreLocation -and $store.Name -eq 'My' -and
                        $certificate.Thumbprint -eq $Entry.Thumbprint) { continue }
                    if (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($certificate)) $Entry.Key) {
                        throw 'Another certificate references the job-owned key; refusing to delete it.'
                    }
                }
                finally { $certificate.Dispose() }
            }
        }
    }
}
