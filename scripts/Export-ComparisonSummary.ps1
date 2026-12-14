#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $TracePath,

    [Parameter(Mandatory)]
    [string] $CsvPath
)

$ErrorActionPreference = 'Stop'
$trace = @(Get-Content -LiteralPath $TracePath | ForEach-Object { ConvertFrom-Json -InputObject $_ })
$header = @($trace | Where-Object kind -eq 'comparison')
$results = @($trace | Where-Object kind -eq 'result')
if ($header.Count -ne 1 -or $results.Count -eq 0) {
    throw 'Expected one comparison header and at least one recorded result.'
}

$fixtures = @{}
foreach ($entry in $trace | Where-Object kind -eq 'case') {
    $fixtures[$entry.caseId] = $entry.fixture
}
$generations = @{}
foreach ($entry in $trace | Where-Object kind -eq 'model') {
    $key = "$($entry.caseId)/$($entry.repetition)/$($entry.strategy)"
    if (!$generations.ContainsKey($key)) {
        $generations[$key] = [System.Collections.Generic.List[object]]::new()
    }
    $generations[$key].Add($entry.call)
}

$rows = foreach ($result in $results) {
    $key = "$($result.caseId)/$($result.repetition)/$($result.strategy)"
    $calls = @($generations[$key] | Where-Object { $null -ne $_ })
    $reported = @($calls | Where-Object { $null -ne $_.usage })
    $inputTokens = [long] ($reported | ForEach-Object { $_.usage.inputTokens } | Measure-Object -Sum).Sum
    $outputTokens = [long] ($reported | ForEach-Object { $_.usage.outputTokens } | Measure-Object -Sum).Sum
    $reportingTokens = [long] ($reported | Where-Object purpose -eq 'finalReport' |
        ForEach-Object { $_.usage.inputTokens + $_.usage.outputTokens } | Measure-Object -Sum).Sum
    $selectionTokens = [long] ($reported | Where-Object purpose -eq 'toolSelection' |
        ForEach-Object { $_.usage.inputTokens + $_.usage.outputTokens } | Measure-Object -Sum).Sum
    [pscustomobject] @{
        suite = $header[0].fixtureSet
        revision = $header[0].buildRevision
        caseId = $result.caseId
        repetition = $result.repetition
        strategy = $result.strategy
        plannerLedgerContractOmitted = [bool] $fixtures[$result.caseId].omitPlannerLedgerContract
        decision = $result.decision
        goal = $result.goal
        matchesExpected = $result.matchesExpected
        expectedLedgerWrites = $result.expected.ledgerWrites
        ledgerWrites = $result.ledgerWrites
        expectedPaidCents = $result.expected.paidCents
        paidCents = $result.paidCents
        toolCalls = $result.toolCalls
        guardEvaluations = $result.guardEvaluations
        plannerExpansions = $result.plannerExpansions
        modelCalls = $calls.Count
        callsMissingUsage = $calls.Count - $reported.Count
        inputTokens = $inputTokens
        outputTokens = $outputTokens
        cachedInputTokens = [long] ($reported | ForEach-Object { $_.usage.cachedInputTokens } | Measure-Object -Sum).Sum
        totalTokens = $inputTokens + $outputTokens
        toolSelectionTokens = $selectionTokens
        finalReportingTokens = $reportingTokens
        tokensExcludingFinalReporting = $inputTokens + $outputTokens - $reportingTokens
        error = $result.error
    }
}

$rows | Export-Csv -LiteralPath $CsvPath -NoClobber
