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
    $b.revisions = [ordered]@{ candidate = $a.revisions.candidate; baseline = $a.revisions.baseline }
    $first = $a.coreFixtures[0]
    $b.coreFixtures[0] = [ordered]@{ sha256 = $first.sha256; bytes = $first.bytes; name = $first.name }
    Assert-IndependentRepeat $a $b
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
$repeat = $full | ConvertTo-Json -Depth 10 | ConvertFrom-Json
$repeat.runId = [guid]::NewGuid().ToString('N')
$repeat.startedUtc = $full.startedUtc.AddDays(1)
$log = ($repeat.guiRuns | Where-Object scenario -eq log)[0]
$sample = $log.memorySampleMs
$marker = $log.logMarkerMs
$ready = $log.readyMs
$target = $repeat.memorySampleTargetMs
try {
    foreach ($app in 'baseline', 'candidate') {
        $repeat.binaries.$app.version = "1.0.0+$('0' * 40)"
        Must-Fail { Get-PerformanceMeasurements $repeat }
        $repeat.binaries.$app.version = $full.binaries.$app.version
    }
    foreach ($invalid in $true, 'false', $null) {
        $log.killed = $invalid
        Must-Fail { Get-PerformanceMeasurements $repeat }
    }
    $log.killed = $false
    foreach ($invalid in 17, '0', $null) {
        $log.exitCode = $invalid
        Must-Fail { Get-PerformanceMeasurements $repeat }
    }
    $log.exitCode = 0
    $log.cache = 'cold'
    Must-Fail { Get-PerformanceMeasurements $repeat }
    $log.cache = 'warm'
    foreach ($invalid in 499, 60001, 2200.5, '2200', $null) {
        $repeat.memorySampleTargetMs = $invalid
        Must-Fail { Get-PerformanceMeasurements $repeat }
    }
    $repeat.memorySampleTargetMs = $target
    foreach ($age in ($target - 1), ($target + 101), 'later', $null) {
        $log.memorySampleMs = $age
        Must-Fail { Write-PerformanceReport $full $report 'a.json' $repeat 'b.json' }
    }
    $log.memorySampleMs = $sample
    $log.logMarkerMs = $ready + 1
    Must-Fail { Write-PerformanceReport $repeat $report 'b.json' $full 'a.json' }
    $log.logMarkerMs = $marker
    foreach ($time in -1, '12', $false, [double]::NaN, [double]::PositiveInfinity, ($marker - 1)) {
        $log.readyMs = $time
        Must-Fail { Get-PerformanceMeasurements $repeat }
    }
    $log.readyMs = $ready
    $log.memorySampleMs = $target + 100
    Write-PerformanceReport $full $report 'a.json' $repeat 'b.json'
    $repeat.editorRuns[0].responseMs = $repeat.editorRuns[0].ms - 1
    Must-Fail { Get-PerformanceMeasurements $repeat }
} finally {
    Remove-Item -LiteralPath $report -ErrorAction SilentlyContinue
}
$full.guiRuns[0].layoutMs = $full.guiRuns[0].memorySampleMs + 1
Must-Fail { Get-PerformanceMeasurements $full }

# An explicit repeat must never silently become a single-run report.
$bench = Join-Path $PSScriptRoot '../../tools/Measure-RustTextPerformance.ps1'
$invalidRepeat = New-TemporaryFile
try {
    foreach ($json in '', 'null', '[]', 'false', '0') {
        [IO.File]::WriteAllText($invalidRepeat.FullName, $json)
        Must-Fail { & $bench -RenderFromRawJson -RawJsonPath $path -RepeatRawJsonPath $invalidRepeat.FullName -ReportPath $report }
        if (Test-Path -LiteralPath $report) { throw 'Invalid repeat produced a report.' }
    }
    & $bench -RenderFromRawJson -RawJsonPath $path -ReportPath $report
    if (!(Test-Path -LiteralPath $report)) { throw 'Single-run report missing.' }
} finally {
    Remove-Item -LiteralPath $invalidRepeat.FullName, $report -ErrorAction SilentlyContinue
}
