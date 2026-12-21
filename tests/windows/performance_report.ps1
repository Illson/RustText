#Requires -Version 7.4
param([Parameter(Mandatory)][string]$RawJsonPath)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../tools/Performance/Report.ps1')

function Assert-Signal($Metric, $Before, $After, $Expected, $Count = 6, $Smoke = $false) {
    $rows = @(foreach ($i in 1..$Count) {
        $order = 2 - $i % 2
        @{ app = 'baseline'; iteration = $i; order = $order; status = 'ok'; $Metric = $Before }
        @{ app = 'candidate'; iteration = $i; order = 3 - $order; status = 'ok'; $Metric = $After }
    })
    $actual = Get-PerformancePairs $rows $Metric $Count $Smoke
    if ($actual.signal -ne $Expected) { throw "Unexpected signal: $($actual.text)" }
    $rows[-1].$Metric = $Before
    if ((Get-PerformancePairs $rows $Metric $Count $Smoke).signal) { throw 'A tie must break unanimity.' }
}

Assert-Signal ms 10 11 1
Assert-Signal ms 10 9 -1 8
Assert-Signal ms 100 109 0
Assert-Signal ms 1 1.99 0
Assert-Signal ms 1 100 0 4
Assert-Signal ms 1 100 0 6 $true
Assert-Signal cpuMs 0 100 0
Assert-Signal managedBytes 65536 131071 0
Assert-Signal managedBytes 65536 131072 1
Assert-Signal workingSetBytes 1MB (2MB - 1) 0
Assert-Signal peakWorkingSetBytes 1MB 2MB 1

function Must-Fail([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw "Accepted an invalid observation: $Action"
}

# Exercise the same schema as the CI smoke without drawing conclusions from runner timings.
$a = Get-Content -Raw -LiteralPath $RawJsonPath | ConvertFrom-Json
$a.smoke = $false
$a.iterations = 6
$a.coreRuns = @(foreach ($scenario in $coreScenarios) {
    foreach ($i in 1..6) {
        $order = 2 - $i % 2
        @{ scenario = $scenario; app = 'baseline'; iteration = $i; order = $order; status = 'ok'; ms = 10; managedBytes = 1MB; cpuMs = 0 }
        @{ scenario = $scenario; app = 'candidate'; iteration = $i; order = 3 - $order; status = 'ok'; ms = 11; managedBytes = 512KB; cpuMs = 0 }
    }
})
$b = $a | ConvertTo-Json -Depth 10 | ConvertFrom-Json
$b.runId = [guid]::NewGuid().ToString('N')
$b.startedUtc = $a.startedUtc.AddDays(1)
$b.coreRuns[1].ms = 9
$a.coreRuns[-1].ms = 10
$report = Join-Path (Split-Path -Parent $RawJsonPath) 'classifier-test.md'
if (Test-Path -LiteralPath $report) { throw "File already exists: $report" }
try {
    Write-PerformanceReport $a $report 'a.json' $b 'b.json'
    $text = Get-Content -Raw -LiteralPath $report
    foreach ($expected in 'Подтверждённые регрессии: literal-miss/ms', 'Подтверждённые улучшения: log-index/managedBytes',
        '+10.00% | неопределённо', 'сигнал только в повторе', 'Не проверено: empty-cold') {
        if (!$text.Contains($expected)) { throw "Missing $expected" }
    }
    Must-Fail { Assert-IndependentRepeat $a $a }
    $b.environment.machine += '-other'
    Must-Fail { Assert-IndependentRepeat $a $b }
    $b.environment.machine = $a.environment.machine
    $harness = $a.harness
    $a.harness = $b.harness = @()
    Must-Fail { Assert-IndependentRepeat $a $b }
    $a.harness = $b.harness = $harness
    $b.coreFixtures[0].bytes++
    Must-Fail { Assert-IndependentRepeat $a $b }
    $a.coreRuns[0].order = 2
    Must-Fail { Get-PerformanceMeasurements $a }
    $a.coreRuns[0].order = 1
    $a.coreRuns[0].ms = $null
    Must-Fail { Get-PerformanceMeasurements $a }
    $b.coreRuns = $b.coreRuns[1..($b.coreRuns.Count - 1)]
    Must-Fail { Get-PerformanceMeasurements $b }
} finally {
    Remove-Item -LiteralPath $report -ErrorAction SilentlyContinue
}

# Validate all extended columns without creating a desktop or a large log on the runner.
$path = Join-Path $PSScriptRoot '../../docs/performance-runs/2026-12-21-guards-full.json'
$full = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
$metrics = @(Get-PerformanceMeasurements $full)
if ($metrics.Count -ne 161) { throw 'Expected 65 startup, 66 editor and 30 core measurements.' }
$full.guiRuns[0].layoutMs = $full.guiRuns[0].memorySampleMs + 1
Must-Fail { Get-PerformanceMeasurements $full }
