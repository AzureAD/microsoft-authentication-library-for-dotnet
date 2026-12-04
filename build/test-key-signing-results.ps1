# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'key-signing-results.ps1')
foreach ($outcome in @('NotExecuted', 'Inconclusive', 'Failed', 'Timeout', 'Aborted')) {
    [xml] $trx = "<TestRun><ResultSummary><Counters total='1' passed='0' notExecuted='0'/></ResultSummary><Results><UnitTestResult testName='synthetic case' outcome='$outcome'><Output><ErrorInfo><Message>synthetic reason</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>"
    $summary = Get-KeySigningTestSummary $trx
    if ($summary.succeeded -or $summary.nonPassed.Count -ne 1 -or $summary.nonPassed[0].reason -ne 'synthetic reason') {
        throw "An individual $outcome outcome was overlooked."
    }
}
[xml] $passed = "<TestRun><ResultSummary><Counters total='1' passed='1'/></ResultSummary><Results><UnitTestResult testName='synthetic case' outcome='Passed'/></Results></TestRun>"
if (-not (Get-KeySigningTestSummary $passed).succeeded) { throw 'A passing case was rejected.' }
[xml] $empty = "<TestRun><ResultSummary><Counters total='0' passed='0'/></ResultSummary><Results/></TestRun>"
if ((Get-KeySigningTestSummary $empty).succeeded) { throw 'An empty test run was accepted.' }
$passed.TestRun.ResultSummary.Counters.total = '2'
if ((Get-KeySigningTestSummary $passed).succeeded) { throw 'A partial test report was accepted.' }
Write-Output 'PASS: eight test-result gate cases, including skipped outcomes with a zero aggregate skip counter.'
