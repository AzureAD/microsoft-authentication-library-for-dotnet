# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $Version = '99.0.0-mldsa-native-validation.1',
    [string] $DependencySource = 'https://api.nuget.org/v3/index.json',
    [string] $OpenSsl
)
$ErrorActionPreference = 'Stop'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
& "$PSScriptRoot\prepare-mldsa-package.ps1" -OutputDirectory "$output\artifact" -Version $Version
& "$PSScriptRoot\test-mldsa-integration.ps1" -ArtifactDirectory "$output\artifact" `
    -OutputDirectory "$output\execution" -DependencySource $DependencySource -OpenSsl $OpenSsl
