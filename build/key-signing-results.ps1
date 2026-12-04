# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

function Get-KeySigningTestSummary([xml] $TestRun) {
    $results = @($TestRun.SelectNodes("//*[local-name()='UnitTestResult']"))
    $counters = $TestRun.SelectSingleNode("//*[local-name()='Counters']")
    $passed = @($results | Where-Object outcome -EQ 'Passed').Count
    $nonPassed = @($results | Where-Object outcome -NE 'Passed' | ForEach-Object {
        [ordered]@{
            name = $_.testName
            outcome = $_.outcome
            reason = $_.Output.ErrorInfo.Message
        }
    })
    [pscustomobject]@{
        total = $results.Count
        passed = $passed
        skipped = @($results | Where-Object outcome -In @('NotExecuted', 'Inconclusive')).Count
        nonPassed = $nonPassed
        succeeded = ($results.Count -gt 0 -and $nonPassed.Count -eq 0 -and $null -ne $counters -and
            [int] $counters.total -eq $results.Count -and [int] $counters.passed -eq $passed)
    }
}
