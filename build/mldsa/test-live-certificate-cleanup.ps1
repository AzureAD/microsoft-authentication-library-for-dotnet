# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param([Parameter(Mandatory)][string] $ResultsPath, [string] $CasePattern = '*')
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\live-certificate-ownership.ps1"
$ownership = Join-Path ([IO.Path]::GetTempPath()) ('msal-cleanup-tests-' + [Guid]::NewGuid().ToString('N'))
$results = [Collections.Generic.List[object]]::new()
$fixtures = [Collections.Generic.List[object]]::new()
$keyEvidence = [Collections.Generic.List[object]]::new()

function Assert-True($Value, [string] $Message) {
    if (-not $Value) { throw $Message }
}
function Assert-Fails([scriptblock] $Action) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    Assert-True $failed 'Expected the operation to fail.'
}
function Test-Case([string] $Name, [scriptblock] $Action) {
    if ($Name -notlike $CasePattern) { return }
    try {
        & $Action
        $results.Add([pscustomobject]@{ Name = $Name; Outcome = 'Passed' })
        Write-Host "PASS $Name"
    }
    catch {
        $results.Add([pscustomobject]@{ Name = $Name; Outcome = 'Failed'; Error = $_.Exception.Message })
        Write-Warning "FAIL $Name : $($_.Exception.Message)"
    }
}
function New-Fixture([string] $Algorithm = 'RSA', [switch] $Keep, [string] $Provider = 'Microsoft Software Key Storage Provider') {
    if ($Algorithm -eq 'ML-DSA-87') {
        $key = [Security.Cryptography.MLDsa]::GenerateKey([Security.Cryptography.MLDsaAlgorithm]::MLDsa87)
        try {
            $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=MSAL cleanup $([Guid]::NewGuid())", $key)
            $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddDays(1))
            try {
                $fixture = [pscustomobject]@{
                    Thumbprint = $cert.Thumbprint; Der = $cert.RawData; Keep = $false
                    Pfx = $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pkcs12, '')
                }
                $fixtures.Add($fixture)
                return $fixture
            }
            finally { $cert.Dispose() }
        }
        finally { $key.Dispose() }
    }
    $cert = New-SelfSignedCertificate -Subject "CN=MSAL cleanup $([Guid]::NewGuid())" `
        -KeyAlgorithm $Algorithm -Provider $Provider -KeyExportPolicy Exportable `
        -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(1)
    $fixture = [pscustomobject]@{
        Thumbprint = $cert.Thumbprint; Pfx = $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pkcs12, '')
        Der = $cert.RawData; Identity = [MsalLiveCredentials.Store]::Identity($cert); Keep = [bool]$Keep
    }
    $fixtures.Add($fixture)
    if (-not $Keep) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey -Force }
    $cert.Dispose()
    return $fixture
}
function Install-Fixture($Fixture, [string] $Job, [string] $Location = 'CurrentUser') {
    $env:MSAL_LIVE_CERTIFICATE_SECRET = [Convert]::ToBase64String($Fixture.Pfx)
    & "$PSScriptRoot\install-live-certificate.ps1" -Thumbprint $Fixture.Thumbprint -StoreLocation $Location `
        -OwnershipDirectory $ownership -JobId $Job -Attempt 1 | Out-Null
}
function Cleanup([string] $Job) {
    & "$PSScriptRoot\remove-live-certificates.ps1" -OwnershipDirectory $ownership -JobId $Job -Attempt 1
}
function Entries([string] $Job) {
    (Read-LiveCertificateRecord (Get-LiveCertificateRecordPath $ownership $Job 1) $Job 1).Entries
}
function Assert-Removed($Entry) {
    Assert-True (-not (Test-Path -LiteralPath "Cert:\$($Entry.StoreLocation)\My\$($Entry.Thumbprint)")) 'Certificate remains.'
    Assert-True (-not [MsalLiveCredentials.Store]::Exists($Entry.Key.Name, $Entry.Key.Machine)) 'Persisted key remains.'
    $keyEvidence.Add([pscustomobject]@{
        Thumbprint = $Entry.Thumbprint; KeyName = $Entry.Key.Name; StoreLocation = $Entry.StoreLocation
        CertificateAbsent = $true; PersistedProviderKeyAbsent = $true
    })
}
function Assert-Usable([string] $Thumbprint) {
    $cert = Get-LiveCertificate 'CurrentUser' $Thumbprint
    try {
        [MsalLiveCredentials.Store]::RequireUsable($cert)
        $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
        $public = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
        try {
            $data = [byte[]]@(1, 2, 3)
            $signature = $key.SignData($data, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
            Assert-True ($public.VerifyData($data, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256,
                [Security.Cryptography.RSASignaturePadding]::Pkcs1)) 'Preserved certificate cannot sign.'
        }
        finally { $key.Dispose(); $public.Dispose() }
    }
    finally { $cert.Dispose() }
}

try {
    Protect-LiveCertificateDirectory $ownership
    foreach ($algorithm in @('RSA', 'ECDSA_nistP256')) {
        Test-Case "Delete actual $algorithm certificate and provider key; repeated cleanup" {
            $fixture = New-Fixture $algorithm
            $job = 'owned-' + $algorithm.Replace('_', '-')
            Install-Fixture $fixture $job
            $entry = @(Entries $job)[0]
            Assert-True ([MsalLiveCredentials.Store]::Exists($entry.Key.Name, $false)) 'Persisted key was not created.'
            Cleanup $job
            Assert-Removed $entry
            Cleanup $job
        }
    }
    if (('Security.Cryptography.MLDsa' -as [type]) -and [Security.Cryptography.MLDsa]::IsSupported) {
            foreach ($hostName in @('pwsh', 'powershell')) {
                Test-Case "Delete actual ML-DSA-87 certificate and provider key ($hostName)" {
                    $fixture = New-Fixture 'ML-DSA-87'
                    $job = 'mldsa-' + $hostName
                    $env:MSAL_LIVE_CERTIFICATE_SECRET = [Convert]::ToBase64String($fixture.Pfx)
                    & "$hostName.exe" -NoProfile -File "$PSScriptRoot\install-live-certificate.ps1" `
                        -Thumbprint $fixture.Thumbprint -StoreLocation CurrentUser -OwnershipDirectory $ownership -JobId $job -Attempt 1
                    Assert-True ($LASTEXITCODE -eq 0) 'ML-DSA import failed.'
                    $entry = @(Entries $job)[0]
                    & "$hostName.exe" -NoProfile -File "$PSScriptRoot\remove-live-certificates.ps1" `
                        -OwnershipDirectory $ownership -JobId $job -Attempt 1
                    Assert-True ($LASTEXITCODE -eq 0) 'ML-DSA cleanup failed.'
                    Assert-Removed $entry
                    Remove-Item Env:\MSAL_LIVE_CERTIFICATE_SECRET -ErrorAction SilentlyContinue
            }
        }
    }
    foreach ($provider in @('Microsoft Software Key Storage Provider', 'Microsoft Enhanced RSA and AES Cryptographic Provider')) {
        Test-Case "Preserve existing usable credential ($provider)" {
            $fixture = New-Fixture -Keep -Provider $provider
            $job = 'existing-' + [Guid]::NewGuid().ToString('N')
            Install-Fixture $fixture $job
            Assert-True (-not @(Entries $job)[0].Owned) 'Pre-existing key was claimed.'
            Cleanup $job
            $cert = Get-LiveCertificate 'CurrentUser' $fixture.Thumbprint
            try { Assert-True (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($cert)) $fixture.Identity) 'Key identity changed.' }
            finally { $cert.Dispose() }
            Assert-Usable $fixture.Thumbprint
        }
    }
    Test-Case 'Existing public-only certificate is not modified' {
        $fixture = New-Fixture
        $public = [Security.Cryptography.X509Certificates.X509Certificate2]::new($fixture.Der)
        $store = [Security.Cryptography.X509Certificates.X509Store]::new('My', 'CurrentUser')
        try { $store.Open('ReadWrite'); $store.Add($public) } finally { $store.Dispose(); $public.Dispose() }
        try {
            Assert-Fails { Install-Fixture $fixture 'public-only' }
            Cleanup 'public-only'
            $cert = Get-LiveCertificate 'CurrentUser' $fixture.Thumbprint
            try {
                Assert-True ($null -ne $cert) 'Pre-existing public certificate was removed.'
                Assert-Fails { [MsalLiveCredentials.Store]::RequireUsable($cert) }
            }
            finally { if ($cert) { $cert.Dispose() } }
        }
        finally { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($fixture.Thumbprint)" -Force }
    }
    Test-Case 'Wrong thumbprint and multiple certificates fail before persistent import' {
        $one = New-Fixture
        $two = New-Fixture
        $wrong = [pscustomobject]@{ Thumbprint = $two.Thumbprint; Pfx = $one.Pfx }
        Assert-Fails { Install-Fixture $wrong 'wrong-thumbprint' }
        $collection = [Security.Cryptography.X509Certificates.X509Certificate2Collection]::new()
        $collection.Import($one.Pfx, '', [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet -bor
            [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable)
        $public = [Security.Cryptography.X509Certificates.X509Certificate2]::new($two.Der)
        try {
            $null = $collection.Add($public)
            $multiple = [pscustomobject]@{ Thumbprint = $one.Thumbprint; Pfx = $collection.Export('Pkcs12', '') }
            try { Assert-Fails { Install-Fixture $multiple 'multiple' } }
            finally { [Array]::Clear($multiple.Pfx, 0, $multiple.Pfx.Length) }
        }
        finally { foreach ($cert in $collection) { $cert.Dispose() } }
        foreach ($job in @('wrong-thumbprint', 'multiple')) {
            Assert-True (@(Entries $job).Count -eq 0) 'Invalid input reached persistent import.'
            Cleanup $job
        }
        Assert-True (-not (Test-Path "Cert:\CurrentUser\My\$($one.Thumbprint)")) 'Unexpected certificate persisted.'
    }
    Test-Case 'Partial import with only a journaled persisted key is recoverable' {
        $fixture = New-Fixture
        $job = 'partial'
        $recordPath = Get-LiveCertificateRecordPath $ownership $job 1
        $record = Read-LiveCertificateRecord $recordPath $job 1
        $entry = [pscustomobject]@{
            Thumbprint = $fixture.Thumbprint; StoreLocation = 'CurrentUser'; Owned = $true; Complete = $false
            Key = [pscustomobject]@{ Name = 'msal-live-' + [Guid]::NewGuid().ToString('N'); Provider = [MsalLiveCredentials.Store]::Provider; Machine = $false; ProviderType = 0 }
        }
        $record.Entries += $entry
        Save-LiveCertificateRecord $record $recordPath
        $prepared = [MsalLiveCredentials.Store]::Prepare($fixture.Pfx, $fixture.Thumbprint)
        try { [MsalLiveCredentials.Store]::ImportKey($prepared, $entry.Key.Name, $false, "$job-1") }
        finally { $prepared.Dispose() }
        Assert-True ([MsalLiveCredentials.Store]::Exists($entry.Key.Name, $false)) 'Partial import did not persist a key.'
        Cleanup $job
        Assert-Removed $entry
    }
    Test-Case 'A failed test still permits independent cleanup' {
        $fixture = New-Fixture
        Install-Fixture $fixture 'failed-test'
        $entry = @(Entries 'failed-test')[0]
        try { Assert-Fails { throw 'Synthetic test failure' } }
        finally { Cleanup 'failed-test' }
        Assert-Removed $entry
    }
    Test-Case 'Failed certificate insertion preserves the existing credential and deletes the new key' {
        $fixture = New-Fixture -Keep
        $job = 'concurrent-certificate'
        $recordPath = Get-LiveCertificateRecordPath $ownership $job 1
        $record = Read-LiveCertificateRecord $recordPath $job 1
        $entry = [pscustomobject]@{
            Thumbprint = $fixture.Thumbprint; StoreLocation = 'CurrentUser'; Owned = $true; Complete = $false
            Key = [pscustomobject]@{ Name = 'msal-live-' + [Guid]::NewGuid().ToString('N'); Provider = [MsalLiveCredentials.Store]::Provider; Machine = $false; ProviderType = 0 }
        }
        $record.Entries += $entry
        Save-LiveCertificateRecord $record $recordPath
        $prepared = [MsalLiveCredentials.Store]::Prepare($fixture.Pfx, $fixture.Thumbprint)
        try {
            [MsalLiveCredentials.Store]::ImportKey($prepared, $entry.Key.Name, $false, "$job-1")
            Assert-Fails { [MsalLiveCredentials.Store]::AddCertificate($prepared.Certificate, $entry.Key.Name, $false) }
        }
        finally { $prepared.Dispose() }
        Cleanup $job
        Assert-True (-not [MsalLiveCredentials.Store]::Exists($entry.Key.Name, $false)) 'The failed insertion left its new key.'
        $cert = Get-LiveCertificate 'CurrentUser' $fixture.Thumbprint
        try { Assert-True (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($cert)) $fixture.Identity) 'The concurrent credential changed.' }
        finally { $cert.Dispose() }
        Assert-Usable $fixture.Thumbprint
        Cleanup $job
    }
    Test-Case 'Interrupted temporary PFX setup is recoverable before any persistent import' {
        $fixture = New-Fixture
        $job = 'interrupted-setup'
        $recordPath = Get-LiveCertificateRecordPath $ownership $job 1
        $record = Read-LiveCertificateRecord $recordPath $job 1
        foreach ($writePfx in @($false, $true)) {
            $directory = Join-Path $ownership ("$job-1-" + [Guid]::NewGuid().ToString('N'))
            $record.TemporaryDirectories += $directory
            Save-LiveCertificateRecord $record $recordPath
            Protect-LiveCertificateDirectory $directory
            if ($writePfx) { [IO.File]::WriteAllBytes((Join-Path $directory 'credential.pfx'), $fixture.Pfx) }
            Cleanup $job
            Assert-True (-not (Test-Path -LiteralPath $directory)) 'Interrupted setup left its PFX/directory.'
        }
        Cleanup $job
    }
    Test-Case 'One removal failure does not prevent remaining removals and retry' {
        $one = New-Fixture
        $two = New-Fixture
        Install-Fixture $one 'removal-failure'
        Install-Fixture $two 'removal-failure'
        $entries = @(Entries 'removal-failure')
        $blockedPath = "Cert:\CurrentUser\My\$($one.Thumbprint)"
        function Remove-Item {
            [CmdletBinding()] param([string] $LiteralPath, [switch] $DeleteKey, [switch] $Force)
            if ($LiteralPath -eq $blockedPath) { throw 'Injected removal failure' }
            Microsoft.PowerShell.Management\Remove-Item @PSBoundParameters
        }
        try { Assert-Fails { Cleanup 'removal-failure' } }
        finally { Microsoft.PowerShell.Management\Remove-Item Function:\Remove-Item }
        Assert-Removed $entries[1]
        Assert-True ([MsalLiveCredentials.Store]::Exists($entries[0].Key.Name, $false)) 'Failed removal was incorrectly recorded as complete.'
        Cleanup 'removal-failure'
        Assert-Removed $entries[0]
    }
    foreach ($order in @('owner-first', 'borrowers-first')) {
        Test-Case "One cleanup per job deletes the key after the final consumer ($order)" {
            $fixture = New-Fixture
            $owner = "$order-owner"
            $firstBorrower = "$order-borrower1"
            $lastBorrower = "$order-borrower2"
            Install-Fixture $fixture $owner
            $entry = @(Entries $owner)[0]
            Install-Fixture $fixture $firstBorrower
            Install-Fixture $fixture $lastBorrower
            if ($order -eq 'owner-first') {
                Cleanup $owner
                Assert-True (@(Entries $owner)[0].DeletionDeferred) 'Owner cleanup did not record the handoff.'
                Assert-Usable $fixture.Thumbprint
                # The owner's agent temp directory need not survive until its borrowers finish.
                Remove-Item -LiteralPath (Get-LiveCertificateRecordPath $ownership $owner 1)
            }
            Cleanup $firstBorrower
            Assert-Usable $fixture.Thumbprint
            Cleanup $lastBorrower
            if ($order -eq 'borrowers-first') {
                Assert-Usable $fixture.Thumbprint
                Cleanup $owner
            }
            Assert-Removed $entry
        }
    }
    Test-Case 'Windows PowerShell reads UTF-8 ownership paths and removes interrupted PFX files' {
        $unicodeOwnership = Join-Path $ownership ('unicode-' + [char]0x00e9 + [char]0x4e2d)
        $job = 'unicode-path'
        Protect-LiveCertificateDirectory $unicodeOwnership
        $recordPath = Get-LiveCertificateRecordPath $unicodeOwnership $job 1
        $record = Read-LiveCertificateRecord $recordPath $job 1
        $directory = Join-Path $unicodeOwnership ("$job-1-" + [Guid]::NewGuid().ToString('N'))
        $record.TemporaryDirectories += $directory
        Save-LiveCertificateRecord $record $recordPath
        Protect-LiveCertificateDirectory $directory
        [IO.File]::WriteAllBytes((Join-Path $directory 'credential.pfx'), [byte[]]@(1, 2, 3))
        try {
            & powershell.exe -NoProfile -File "$PSScriptRoot\remove-live-certificates.ps1" `
                -OwnershipDirectory $unicodeOwnership -JobId $job -Attempt 1
            Assert-True ($LASTEXITCODE -eq 0) 'Windows PowerShell misread the UTF-8 ownership journal.'
            Assert-True (-not (Test-Path -LiteralPath $directory)) 'The interrupted PFX/directory remains.'
        }
        finally {
            & "$PSScriptRoot\remove-live-certificates.ps1" -OwnershipDirectory $unicodeOwnership -JobId $job -Attempt 1
            Remove-Item -LiteralPath $recordPath
            Remove-Item -LiteralPath $unicodeOwnership
        }
    }
    Test-Case 'A key shared with another certificate is not deleted' {
        $fixture = New-Fixture
        Install-Fixture $fixture 'shared-key'
        $entry = @(Entries 'shared-key')[0]
        $shared = New-SelfSignedCertificate -Subject "CN=MSAL shared $([Guid]::NewGuid())" `
            -ExistingKey -Container $entry.Key.Name -Provider $entry.Key.Provider `
            -KeyAlgorithm RSA -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(1)
        try {
            Assert-True (Test-LiveCertificateKeyIdentity ([MsalLiveCredentials.Store]::Identity($shared)) $entry.Key) 'The second certificate must reference the same key.'
            Assert-Fails { Cleanup 'shared-key' }
            Assert-Usable $shared.Thumbprint
        }
        finally {
            Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($shared.Thumbprint)" -Force
            $shared.Dispose()
        }
        Cleanup 'shared-key'
        Assert-Removed $entry
    }
    Test-Case 'Canceled consumer process is cleaned while the agent remains available' {
        $fixture = New-Fixture
        $ready = Join-Path $ownership 'consumer-ready'
        $command = @"
`$ErrorActionPreference = 'Stop'
& '$PSScriptRoot\install-live-certificate.ps1' -Thumbprint '$($fixture.Thumbprint)' -StoreLocation CurrentUser -OwnershipDirectory '$ownership' -JobId canceled-consumer -Attempt 1
[IO.File]::WriteAllText('$ready', 'ready')
Start-Sleep -Seconds 300
"@
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = 'powershell.exe'
        $start.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.EnvironmentVariables['MSAL_LIVE_CERTIFICATE_SECRET'] = [Convert]::ToBase64String($fixture.Pfx)
        $process = [Diagnostics.Process]::Start($start)
        try {
            $deadline = (Get-Date).AddSeconds(30)
            while (-not (Test-Path -LiteralPath $ready) -and -not $process.HasExited -and (Get-Date) -lt $deadline) {
                Start-Sleep -Milliseconds 50
            }
            if ($process.HasExited -and -not (Test-Path -LiteralPath $ready)) {
                throw ("Consumer startup failed: " + $process.StandardError.ReadToEnd())
            }
            Assert-True (Test-Path -LiteralPath $ready) 'Consumer did not start.'
            $entry = @(Entries 'canceled-consumer')[0]
            Stop-Process -Id $process.Id -Force
            $process.WaitForExit()
            Cleanup 'canceled-consumer'
            Assert-Removed $entry
        }
        finally {
            if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force; $process.WaitForExit() }
            $process.Dispose()
            if (Test-Path -LiteralPath $ready) { Remove-Item -LiteralPath $ready }
            Cleanup 'canceled-consumer'
        }
    }
    if (([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Test-Case 'Delete actual LocalMachine persisted key' {
            $fixture = New-Fixture
            Install-Fixture $fixture 'machine' 'LocalMachine'
            $entry = @(Entries 'machine')[0]
            Cleanup 'machine'
            Assert-Removed $entry
        }
    }
    else {
        $results.Add([pscustomobject]@{ Name = 'LocalMachine persisted-key deletion'; Outcome = 'Blocked'; Reason = 'Requires an elevated Windows process.' })
    }
}
finally {
    # Only records and fixtures created under this test's unique directory are eligible.
    if (Test-Path -LiteralPath $ownership) {
        foreach ($file in Get-ChildItem -LiteralPath $ownership -Filter '*.json') {
            $record = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
            try { Cleanup $record.JobId } catch { Write-Warning $_.Exception.Message }
            $remaining = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
            if (@($remaining.Entries | Where-Object { -not $_.Complete }).Count -eq 0 -and
                @($remaining.TemporaryDirectories | Where-Object { Test-Path -LiteralPath $_ }).Count -eq 0) {
                Remove-Item -LiteralPath $file.FullName
            }
        }
        if (@(Get-ChildItem -LiteralPath $ownership).Count -eq 0) { Remove-Item -LiteralPath $ownership }
    }
    foreach ($fixture in $fixtures) {
        if ($fixture.Keep -and (Test-Path -LiteralPath "Cert:\CurrentUser\My\$($fixture.Thumbprint)")) {
            Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($fixture.Thumbprint)" -DeleteKey -Force
        }
        [Array]::Clear($fixture.Pfx, 0, $fixture.Pfx.Length)
    }
    $results | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ResultsPath
    $keyEvidence | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$ResultsPath.keys.json"
}
if (@($results | Where-Object Outcome -eq 'Failed').Count) { throw 'Certificate lifecycle regression tests failed; see the results.' }
