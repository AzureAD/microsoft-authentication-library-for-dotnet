# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $OpenSsl = 'openssl'
)

$ErrorActionPreference = 'Stop'
if (-not $env:MSAL_MLDSA_TEST_PASSWORD) {
    throw 'Set MSAL_MLDSA_TEST_PASSWORD to protect the disposable test keys.'
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Force $output | Out-Null
foreach ($algorithm in @('ML-DSA-44', 'ML-DSA-65', 'ML-DSA-87')) {
    $key = Join-Path $output "$algorithm.key.pem"
    $cert = Join-Path $output "$algorithm.cert.pem"
    $pfx = Join-Path $output "$algorithm.pfx"
    if ((Test-Path $key) -or (Test-Path $cert) -or (Test-Path $pfx)) {
        throw "Refusing to overwrite existing fixtures for $algorithm."
    }
    try {
        & $OpenSsl genpkey -algorithm $algorithm -aes-256-cbc -pass env:MSAL_MLDSA_TEST_PASSWORD -out $key
        if ($LASTEXITCODE) { throw "OpenSSL key generation failed for $algorithm." }
        & $OpenSsl req -new -x509 -key $key -passin env:MSAL_MLDSA_TEST_PASSWORD -subj '/CN=MSAL disposable ML-DSA test' -days 2 -out $cert
        if ($LASTEXITCODE) { throw "OpenSSL certificate generation failed for $algorithm." }
        & $OpenSsl pkcs12 -export -inkey $key -in $cert -passin env:MSAL_MLDSA_TEST_PASSWORD -passout env:MSAL_MLDSA_TEST_PASSWORD -out $pfx
        if ($LASTEXITCODE) { throw "OpenSSL PFX generation failed for $algorithm." }
    }
    finally {
        if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key }
    }
}
& $OpenSsl version
