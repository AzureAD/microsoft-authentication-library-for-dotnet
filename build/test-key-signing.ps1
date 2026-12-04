# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [string] $Version = ("4.61.0-keysigning." + [DateTime]::UtcNow.ToString('yyyyMMddHHmmss')),
    [string] $ArtifactDirectory,
    [string] $OpenSsl = 'C:\Program Files\Git\usr\bin\openssl.exe',
    [switch] $OfflineValidation
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'key-signing-results.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$baseSha = '0c7f4d5f9bd70a9ac2fee4847ce9e05543c3de8f'
if (-not $ArtifactDirectory) { $ArtifactDirectory = Join-Path $repo "artifacts\keysigning\$Version" }
$output = [IO.Path]::GetFullPath($ArtifactDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new artifact directory; existing evidence is never overwritten.' }
if (-not (Test-Path -LiteralPath $OpenSsl)) { throw 'Specify an installed OpenSSL 3.5+ verifier. This script installs nothing.' }
New-Item -ItemType Directory -Path $output | Out-Null
$feed = Join-Path $output 'packages'
$baselineFeed = Join-Path $output 'baseline-packages'
$fixtures = Join-Path $output 'fixtures'
$audit = @()
if ($OfflineValidation) { $audit = @('-p:NuGetAudit=false') }
$versionProperty = "-p:MsalInternalVersion=$Version"
$consumerProperty = "-p:KeySigningPrototypeVersion=$Version"
$baselineVersion = "$Version.baseline"
$core = Join-Path $repo 'src\client\Microsoft.Identity.Client\Microsoft.Identity.Client.csproj'

function Invoke-DotNet([string[]] $Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed ($LASTEXITCODE)." }
}

function Get-CoreHashes {
    $result = @{}
    foreach ($tfm in @('net462', 'net472', 'netstandard2.0', 'net8.0', 'net10.0')) {
        $path = Join-Path $repo "src\client\Microsoft.Identity.Client\bin\Release\$tfm\Microsoft.Identity.Client.dll"
        $result[$tfm] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    }
    return $result
}

function Invoke-OverloadConsumer([string] $Bin, [string] $Framework) {
    if ($Framework -eq 'net472') { $lines = & (Join-Path $Bin 'KeySigning.OverloadCompatibility.exe') }
    else { $lines = & dotnet (Join-Path $Bin 'KeySigning.OverloadCompatibility.dll') }
    if ($LASTEXITCODE -ne 0) { throw "The $Framework overload/binary-compatibility consumer failed." }
    return $lines
}

function Test-ExistingAmbiguity([string] $Project, [string] $Framework, [string] $PackageVersion, [string] $Label) {
    $log = Join-Path $output "$Label-$Framework-default-literal.log"
    $lines = & dotnet build $Project '-c' 'Release' '-f' $Framework '--no-restore' '--nologo' '--verbosity' 'quiet' `
        "-p:KeySigningPrototypeVersion=$PackageVersion" '-p:SigningProviderCalls=false' '-p:AmbiguousCalls=true' 2>&1
    $exitCode = $LASTEXITCODE
    $lines | Set-Content -LiteralPath $log
    $errors = @($lines | Select-String 'error (CS[0-9]+)' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Sort-Object -Unique)
    if ($exitCode -eq 0 -or $errors.Count -ne 1 -or $errors[0] -ne 'CS0121' -or
        -not ($lines -match 'AmbiguousCalls.cs')) {
        throw "The expected baseline default-literal ambiguity was not reproduced: $log"
    }
}

function Read-CorePackage([string] $Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('Microsoft.Identity.Client.nuspec').Open())
        try { [xml] $manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $dependencies = @($manifest.package.metadata.dependencies.group | ForEach-Object {
            $framework = $_.targetFramework
            foreach ($dependency in $_.dependency) { "$framework|$($dependency.id)|$($dependency.version)|$($dependency.exclude)" }
        }) | Sort-Object
        $assets = @($zip.Entries | Where-Object FullName -Match '^lib/[^/]+/Microsoft.Identity.Client.dll$' | ForEach-Object {
            [ordered]@{ asset = $_.FullName; bytes = $_.Length }
        })
        return [ordered]@{ bytes = (Get-Item -LiteralPath $Path).Length; dependencies = @($dependencies); assets = $assets }
    }
    finally { $zip.Dispose() }
}

Push-Location $repo
$oldFixtures = $env:KEYSIGNING_FIXTURES
$oldOpenSsl = $env:KEYSIGNING_OPENSSL
$oldSigningProviderCalls = $env:SigningProviderCalls
$oldAmbiguousCalls = $env:AmbiguousCalls
try {
    git merge-base --is-ancestor $baseSha HEAD
    if ($LASTEXITCODE -ne 0) { throw 'The selected .NET 10 baseline is not an ancestor of this checkout.' }
    $baselineTree = Join-Path $output 'baseline-checkout'
    git -c core.longpaths=true worktree add --detach $baselineTree $baseSha
    if ($LASTEXITCODE -ne 0) { throw 'Creating the isolated read-only baseline checkout failed.' }
    Invoke-DotNet (@('pack', (Join-Path $baselineTree 'src\client\Microsoft.Identity.Client\Microsoft.Identity.Client.csproj'),
        '-c', 'Release', '--nologo', '--verbosity', 'quiet', '--output', $baselineFeed,
        "-p:MsalInternalVersion=$baselineVersion") + $audit)

    $env:KEYSIGNING_FIXTURES = $fixtures
    $env:KEYSIGNING_OPENSSL = $OpenSsl
    Invoke-DotNet (@('run', '--project', 'tests\devapps\KeySigning.Probe\KeySigning.Probe.csproj',
        '-f', 'net10.0', '-c', 'Release') + $audit + @('--', $fixtures))
    Invoke-DotNet (@('test', 'tests\Microsoft.Identity.Test.KeySigning\Microsoft.Identity.Test.KeySigning.csproj',
        '-c', 'Release', '--nologo', '--verbosity', 'minimal', '--logger', 'trx', '--results-directory',
        (Join-Path $output 'test-results')) + $audit)
    & (Join-Path $PSScriptRoot 'test-key-signing-results.ps1')
    $testSummaries = @()
    $trxFiles = @(Get-ChildItem -LiteralPath (Join-Path $output 'test-results') -Filter '*.trx')
    if ($trxFiles.Count -eq 0) { throw 'No signing test reports were produced.' }
    foreach ($trx in $trxFiles) {
        [xml] $testRun = Get-Content -LiteralPath $trx.FullName -Raw
        $summary = Get-KeySigningTestSummary $testRun
        $testSummaries += [ordered]@{ file = $trx.Name; summary = $summary }
        $testSummaries | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'test-summary.json')
        if (-not $summary.succeeded) {
            throw 'Required signing tests failed or were unavailable. Do not describe this run as passed.'
        }
    }

    foreach ($project in @($core,
        (Join-Path $repo 'src\client\Microsoft.Identity.Client.KeySigning\Microsoft.Identity.Client.KeySigning.csproj'),
        (Join-Path $repo 'src\client\Microsoft.Identity.Client.KeySigning.DotNet\Microsoft.Identity.Client.KeySigning.DotNet.csproj'))) {
        Invoke-DotNet (@('pack', $project, '-c', 'Release', '--nologo', '--verbosity', 'quiet',
            '--output', $feed, $versionProperty) + $audit)
    }
    $before = Get-CoreHashes
    $before | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'frozen-core-before.json')

    $compatibility = @()
    $compatibilityProject = 'tests\devapps\KeySigning.OverloadCompatibility\KeySigning.OverloadCompatibility.csproj'
    $baselineBindings = @{}
    foreach ($variant in @(
        @{ Label = 'baseline'; Version = $baselineVersion; Feed = $baselineFeed; NewCalls = 'false' },
        @{ Label = 'corrected'; Version = $Version; Feed = $feed; NewCalls = 'true' })) {
        $property = "-p:KeySigningPrototypeVersion=$($variant.Version)"
        Invoke-DotNet (@('restore', $compatibilityProject, "-p:RestoreAdditionalProjectSources=$($variant.Feed)", $property) + $audit)
        foreach ($tfm in @('net472', 'net10.0')) {
            $bin = Join-Path $output "overload-compatibility\$($variant.Label)\$tfm"
            Invoke-DotNet @('build', $compatibilityProject, '-c', 'Release', '-f', $tfm, '--no-restore',
                '--nologo', '--verbosity', 'quiet', '--output', $bin, $property, "-p:SigningProviderCalls=$($variant.NewCalls)")
            $bindings = @(Invoke-OverloadConsumer $bin $tfm)
            $bindings | Set-Content -LiteralPath (Join-Path $bin 'bindings.txt')
            if ($variant.Label -eq 'baseline') {
                $baselineBindings[$tfm] = $bindings
                $consumer = Join-Path $bin "KeySigning.OverloadCompatibility.$(if ($tfm -eq 'net472') { 'exe' } else { 'dll' })"
                $consumerHash = (Get-FileHash -LiteralPath $consumer).Hash
                Copy-Item -LiteralPath (Join-Path $repo "src\client\Microsoft.Identity.Client\bin\Release\$tfm\Microsoft.Identity.Client.dll") `
                    -Destination (Join-Path $bin 'Microsoft.Identity.Client.dll') -Force
                if ((Get-FileHash -LiteralPath (Join-Path $bin 'Microsoft.Identity.Client.dll')).Hash -ne $before[$tfm]) {
                    throw 'The binary-compatibility probe did not receive the exact frozen core.'
                }
                if ((Compare-Object $bindings @(Invoke-OverloadConsumer $bin $tfm)) -or
                    (Get-FileHash -LiteralPath $consumer).Hash -ne $consumerHash) {
                    throw 'The unchanged baseline-compiled consumer changed behavior against corrected core.'
                }
            }
            elseif (Compare-Object $baselineBindings[$tfm] $bindings) {
                throw 'An existing method-group target or private-key validation changed.'
            }
            Test-ExistingAmbiguity $compatibilityProject $tfm $variant.Version $variant.Label
            $compatibility += [ordered]@{
                package = $variant.Version; target = $tfm; legacySource = 'compiled';
                legacyBindings = $bindings; defaultLiteral = 'CS0121, as on baseline';
                newCalls = $variant.NewCalls; unchangedBaselineBinary = $(if ($variant.Label -eq 'baseline') { 'passed against frozen corrected core' } else { 'see baseline entry' })
            }
        }
    }
    $compatibility | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'overload-compatibility.json')

    foreach ($sample in @('KeySigning.LegacySample', 'KeySigning.Sample')) {
        $project = "tests\devapps\$sample\$sample.csproj"
        Invoke-DotNet (@('restore', $project, "-p:RestoreAdditionalProjectSources=$feed", $consumerProperty) + $audit)
        Invoke-DotNet @('build', $project, '-c', 'Release', '--no-restore', '--nologo', '--verbosity', 'quiet', $consumerProperty)
        foreach ($tfm in @('net472', 'net10.0')) {
            $bin = Join-Path $repo "tests\devapps\$sample\bin\Release\$tfm"
            if ((Get-FileHash -LiteralPath (Join-Path $bin 'Microsoft.Identity.Client.dll')).Hash -ne $before[$tfm]) {
                throw "The packed $tfm consumer did not use the frozen MSAL core binary."
            }
            if ($sample -eq 'KeySigning.LegacySample') {
                if (Get-ChildItem -LiteralPath $bin -Filter 'Microsoft.Identity.Client.KeySigning*.dll') { throw 'The core-only app acquired an optional KeySigning assembly.' }
                if (Test-Path -LiteralPath (Join-Path $bin 'Microsoft.Bcl.Cryptography.dll')) { throw 'The core-only app acquired the optional ML-DSA backend dependency.' }
                if ($tfm -eq 'net472') { & (Join-Path $bin "$sample.exe") } else { & dotnet (Join-Path $bin "$sample.dll") }
                if ($LASTEXITCODE -ne 0) { throw 'The unchanged legacy sample failed.' }
            }
            else {
                foreach ($mode in @('rsa', 'mldsa', 'ecdsa')) {
                    if ($tfm -eq 'net472') { & (Join-Path $bin "$sample.exe") $mode } else { & dotnet (Join-Path $bin "$sample.dll") $mode }
                    if ($LASTEXITCODE -ne 0) { throw "The packed $tfm $mode sample failed." }
                }
            }
        }
    }

    $after = Get-CoreHashes
    foreach ($tfm in $before.Keys) {
        if ($before[$tfm] -ne $after[$tfm]) { throw "MSAL core changed while compiling the independent provider: $tfm" }
    }
    $after | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'frozen-core-after.json')

    $formatTargets = @(
        @{ Project = $core; Paths = @(
            'src\client\Microsoft.Identity.Client\Extensibility\ClientAssertionSigningCredential.cs',
            'src\client\Microsoft.Identity.Client\Extensibility\CertificateSigningExtensions.cs',
            'src\client\Microsoft.Identity.Client\Internal\ClientCredential\SigningProviderClientCredential.cs') },
        @{ Project = 'src\client\Microsoft.Identity.Client.KeySigning\Microsoft.Identity.Client.KeySigning.csproj'; Paths = @('src\client\Microsoft.Identity.Client.KeySigning\KeySigningProviders.cs') },
        @{ Project = 'src\client\Microsoft.Identity.Client.KeySigning.DotNet\Microsoft.Identity.Client.KeySigning.DotNet.csproj'; Paths = @('src\client\Microsoft.Identity.Client.KeySigning.DotNet\DotNetMlDsaSigningProviders.cs') },
        @{ Project = 'tests\Microsoft.Identity.Test.KeySigning\Microsoft.Identity.Test.KeySigning.csproj'; Paths = @(
            'tests\Microsoft.Identity.Test.KeySigning\SigningProviderTests.cs',
            'tests\Microsoft.Identity.Test.KeySigning\CertificateRegistrationTests.cs',
            'tests\Microsoft.Identity.Test.KeySigning\TestCredentials.cs',
            'tests\Microsoft.Identity.Test.KeySigning\ControlledTransport.cs') },
        @{ Project = 'tests\devapps\KeySigning.LegacySample\KeySigning.LegacySample.csproj'; Paths = @('tests\devapps\KeySigning.LegacySample\Program.cs') },
        @{ Project = 'tests\devapps\KeySigning.Sample\KeySigning.Sample.csproj'; Paths = @('tests\devapps\KeySigning.Sample\Program.cs') },
        @{ Project = 'tests\devapps\KeySigning.Probe\KeySigning.Probe.csproj'; Paths = @('tests\devapps\KeySigning.Probe\Program.cs') },
        @{ Project = 'tests\devapps\KeySigning.ExternalEcdsaProvider\KeySigning.ExternalEcdsaProvider.csproj'; Paths = @('tests\devapps\KeySigning.ExternalEcdsaProvider\ExternalEcdsaProvider.cs') }
        @{ Project = $compatibilityProject; Paths = @(
            'tests\devapps\KeySigning.OverloadCompatibility\Program.cs',
            'tests\devapps\KeySigning.OverloadCompatibility\BaselineCalls.cs',
            'tests\devapps\KeySigning.OverloadCompatibility\NewCalls.cs',
            'tests\devapps\KeySigning.OverloadCompatibility\AmbiguousCalls.cs') }
    )
    foreach ($target in $formatTargets) {
        if ($target.Project -eq $compatibilityProject) {
            $env:SigningProviderCalls = 'true'
            $env:AmbiguousCalls = 'true'
        }
        Invoke-DotNet (@('format', 'whitespace', $target.Project, '--include') + $target.Paths +
            @('--no-restore', '--verify-no-changes', '--verbosity', 'quiet'))
    }

    $baselinePackage = (Get-ChildItem -LiteralPath $baselineFeed -Filter 'Microsoft.Identity.Client.*.nupkg').FullName
    $prototypePackage = Join-Path $feed "Microsoft.Identity.Client.$Version.nupkg"
    $baseline = Read-CorePackage $baselinePackage
    $prototype = Read-CorePackage $prototypePackage
    if (Compare-Object @($baseline.dependencies) @($prototype.dependencies)) { throw 'Default MSAL dependency groups changed.' }
    if (Compare-Object @($baseline.assets.asset) @($prototype.assets.asset)) { throw 'Default MSAL framework assets changed.' }

    $selections = @()
    foreach ($sample in @('KeySigning.LegacySample', 'KeySigning.Sample')) {
        $assets = Get-Content -LiteralPath (Join-Path $repo "tests\devapps\$sample\obj\project.assets.json") -Raw | ConvertFrom-Json
        foreach ($target in $assets.targets.PSObject.Properties) {
            foreach ($dependency in $target.Value.PSObject.Properties | Where-Object Name -Match '^Microsoft.Identity.Client(/|.KeySigning)') {
                $selections += [ordered]@{ consumer = $sample; target = $target.Name; package = $dependency.Name; runtimeAssets = @($dependency.Value.runtime.PSObject.Properties.Name) }
            }
        }
    }
    [ordered]@{
        baseSha = $baseSha
        prototypeVersion = $Version
        sdk = (& dotnet --version)
        os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
        architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
        independentVerifier = (& $OpenSsl version)
        nugetAdvisoryAudit = $(if ($OfflineValidation) { 'NOT RUN: advisory endpoint unavailable; command-line override only' } else { 'Enabled' })
        baseline = $baseline
        prototype = $prototype
        frozenCoreSha256 = $before
        frozenCoreUnchanged = $true
        tests = $testSummaries
        overloadCompatibility = $compatibility
        consumerSelections = $selections
        entra = 'NOT RUN: no approved ML-DSA tenant, registration contract, credentials or endpoint supplied'
        linux = 'NOT RUN: this run is Windows only'
    } | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $output 'report.json')
    Write-Host "PASS: local packages, required Windows consumers and independently compiled ES256 provider with unchanged MSAL core."
    Write-Host "Evidence: $output"
}
finally {
    # Delete only the three explicitly generated ephemeral private test-key files.
    foreach ($algorithm in @('ML-DSA-44', 'ML-DSA-65', 'ML-DSA-87')) {
        $privateFixture = Join-Path $fixtures "$algorithm.cer.pfx"
        if (Test-Path -LiteralPath $privateFixture) { Remove-Item -LiteralPath $privateFixture -Force }
    }
    $env:KEYSIGNING_FIXTURES = $oldFixtures
    $env:KEYSIGNING_OPENSSL = $oldOpenSsl
    $env:SigningProviderCalls = $oldSigningProviderCalls
    $env:AmbiguousCalls = $oldAmbiguousCalls
    Pop-Location
}
