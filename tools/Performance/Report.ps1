$guiScenarios = @('empty-cold', 'empty', 'text', 'json', 'log')
$extendedScenarios = @('single-line', 'restore', 'editing')
$editorOperations = @('idle', 'type', 'select', 'paste', 'delete', 'find', 'regex', 'replace', 'scroll', 'minimap', 'save')
$coreScenarios = @('log-index', 'literal-miss', 'literal-late-hit', 'literal-dense-first32', 'regex-literal-miss',
    'regex-no-literal-miss', 'regex-no-literal-late-hit', 'json-format-string', 'editor-find-all', 'editor-replace-all-string')

function Get-PerformanceRange([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    $mid = [int][Math]::Floor($sorted.Count / 2)
    $median = if ($sorted.Count % 2) { $sorted[$mid] } else { ($sorted[$mid - 1] + $sorted[$mid]) / 2 }
    $culture = [Globalization.CultureInfo]::InvariantCulture
    @{
        median = $median
        text = '{0} [{1}–{2}]' -f $median.ToString('0.000', $culture), $sorted[0].ToString('0.000', $culture),
            $sorted[-1].ToString('0.000', $culture)
    }
}

function Test-PerformanceValue($Value) {
    return $Value -is [ValueType] -and $Value -isnot [bool] -and [double]::IsFinite($Value) -and $Value -ge 0
}

function Get-PerformancePairs($Rows, [string]$Metric, [int]$Iterations, [bool]$Smoke) {
    $unit = if ($Metric -like '*Bytes' -and $Metric -ne 'managedBytes') { 1MB } else { 1 }
    $floor = if ($Metric -eq 'managedBytes') { 64KB } else { $unit }
    $baseValues = [Collections.Generic.List[double]]::new()
    $candidateValues = [Collections.Generic.List[double]]::new()
    $ratios = [Collections.Generic.List[double]]::new()
    $deltas = [Collections.Generic.List[double]]::new()
    if ($Rows.Count -ne 2 * $Iterations) { throw "Incorrect number of samples for $Metric." }
    for ($i = 1; $i -le $Iterations; $i++) {
        $pair = @($Rows | Where-Object iteration -eq $i)
        $base = @($pair | Where-Object app -ceq 'baseline')
        $candidate = @($pair | Where-Object app -ceq 'candidate')
        $baseOrder = if ($i % 2) { 1 } else { 2 }
        if ($pair.Count -ne 2 -or $base.Count -ne 1 -or $candidate.Count -ne 1 -or
            $base[0].order -ne $baseOrder -or $candidate[0].order -ne (3 - $baseOrder) -or
            $base[0].status -ne 'ok' -or $candidate[0].status -ne 'ok') {
            throw "Invalid pair for $($Rows[0].scenario), iteration $i."
        }
        $b = $base[0].$Metric
        $c = $candidate[0].$Metric
        if (!(Test-PerformanceValue $b) -or !(Test-PerformanceValue $c)) {
            throw "Invalid or missing $Metric."
        }
        $baseValues.Add($b / $Unit)
        $candidateValues.Add($c / $Unit)
        $deltas.Add($c - $b)
        if ($b -gt 0) { $ratios.Add($c / $b) }
    }
    $signal = 0
    $ratio = $percent = '–'
    if ($ratios.Count -eq $Iterations) {
        $range = Get-PerformanceRange $ratios
        $ratio = $range.text
        $percent = (($range.median - 1) * 100).ToString('+0.00;-0.00;0.00', [cultureinfo]::InvariantCulture) + '%'
        if (-not $Smoke -and $Iterations -ge 6) {
            $delta = (Get-PerformanceRange $deltas).median
            if ($range.median -ge 1.10 -and $delta -ge $floor -and ($deltas -le 0).Count -eq 0) { $signal = 1 }
            if ($range.median -le 0.90 -and $delta -le -$floor -and ($deltas -ge 0).Count -eq 0) { $signal = -1 }
        }
    }
    $suffix = if ($unit -eq 1MB) { 'МиБ' } elseif ($Metric -eq 'managedBytes') { 'байт' } else { 'мс' }
    @{
        scenario = $Rows[0].scenario; metric = $Metric; signal = $signal
        text = "$Metric, $suffix | $((Get-PerformanceRange $baseValues).text) | $((Get-PerformanceRange $candidateValues).text) | $ratio | $percent"
    }
}

function Get-PerformanceMeasurements($Data) {
    $iterations = $Data.iterations
    $current = $Data.schema -ceq 'rusttext-performance-v2'
    if ((-not $current -and $Data.schema -cne 'rusttext-performance-v1') -or $Data.status -cne 'complete' -or
        $iterations -lt 2 -or $iterations -gt 100 -or $iterations % 2 -ne 0) {
        throw 'Unsupported or incomplete performance data.'
    }
    if ($current) {
        if ($Data.revisions.baseline -cnotmatch '^[a-f0-9]{40}$' -or $Data.revisions.candidate -cnotmatch '^[a-f0-9]{40}$' -or
            $Data.smoke -isnot [bool] -or $Data.coreOnly -isnot [bool] -or ($Data.coreOnly -and $Data.extended) -or
            (!$Data.coreOnly -and $Data.guiReadiness -cne 'isolated-recent-files-v1') -or
            ($Data.extended -and ($Data.tabs -lt 1 -or $Data.idleMs -lt 1))) {
            throw 'Missing revision or incompatible run mode.'
        }
        $fixtures = @('editor', 'json', 'log')
        if (!$Data.coreOnly) { $fixtures += 'editor.txt', 'records.json', 'events.log' }
        if ($Data.extended) { $fixtures += 'single.json', 'actions.txt' }
        $inputs = @($Data.guiFixtures) + @($Data.coreFixtures)
        if ((($inputs.name | Sort-Object) -join ',') -cne (($fixtures | Sort-Object) -join ',')) { throw 'Incorrect fixture set.' }
        foreach ($inputFile in $inputs) {
            if ($inputFile.bytes -le 0 -or $inputFile.sha256 -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid fixture identity.' }
        }
    }
    $cases = $guiScenarios
    if ($Data.extended) { $cases += $extendedScenarios }
    $expectedGui = if ($Data.coreOnly) { 0 } else { $cases.Count * $iterations * 2 }
    if ($Data.guiRuns.Count -ne $expectedGui -or $Data.coreRuns.Count -ne $coreScenarios.Count * $iterations * 2) {
        throw 'Incomplete or unexpected set of performance scenarios.'
    }
    if ($current -and !$Data.coreOnly) {
        foreach ($app in 'baseline', 'candidate') {
            if ($Data.binaries.$app.version -isnot [string] -or $Data.binaries.$app.version -cnotlike "*+$($Data.revisions.$app)") {
                throw "Unexpected $app EXE revision metadata."
            }
        }
        $target = $Data.memorySampleTargetMs
        if (!(Test-PerformanceValue $target) -or $target -lt 500 -or $target -gt 60000 -or $target % 1) {
            throw 'Invalid memory sample target.'
        }
        foreach ($sample in $Data.guiRuns) {
            $cache = if ($sample.scenario -ceq 'empty-cold') { 'cold' } else { 'warm' }
            if ($sample.killed -isnot [bool] -or $sample.killed -or
                !(Test-PerformanceValue $sample.exitCode) -or $sample.exitCode -ne 0 -or
                $sample.cache -isnot [string] -or $sample.cache -cne $cache) {
                throw "Invalid process exit or cache mode for $($sample.scenario), $($sample.app), iteration $($sample.iteration)."
            }
            if (!(Test-PerformanceValue $sample.memorySampleMs) -or !(Test-PerformanceValue $sample.readyMs) -or
                $sample.memorySampleMs -lt $target -or $sample.memorySampleMs -gt ($target + 100) -or
                $sample.windowMs -gt $sample.responsiveMs -or $sample.responsiveMs -gt $sample.readyMs -or
                ($sample.scenario -ceq 'log' -and $sample.logMarkerMs -gt $sample.readyMs)) {
                throw "Inconsistent GUI timing for $($sample.scenario), $($sample.app), iteration $($sample.iteration)."
            }
        }
        if ($Data.extended) {
            foreach ($action in $Data.editorRuns) {
                if ($action.ms -gt $action.responseMs) { throw "Response precedes completion of $($action.scenario)." }
            }
        }
    }
    if ($Data.guiReadiness -ceq 'isolated-recent-files-v1') {
        foreach ($sample in $Data.guiRuns) {
            $mode = switch -CaseSensitive ($sample.scenario) {
                'text' { 'editor' }
                'json' { 'editor' }
                'editing' { 'editor' }
                'single-line' { 'editor' }
                'log' { 'log' }
            }
            if ($null -eq $sample.readyMs -or $null -eq $sample.memorySampleMs -or
                $sample.readyMs -gt $sample.memorySampleMs -or $sample.openedMode -cne $mode -or
                ($Data.extended -and $sample.layoutMs -gt $sample.memorySampleMs) -or
                (($mode -eq 'log') -ne ($null -ne $sample.logMarkerMs))) {
                throw "Missing or inconsistent GUI readiness for $($sample.scenario), $($sample.app), iteration $($sample.iteration)."
            }
        }
    }

    if (-not $Data.coreOnly) {
        foreach ($scenario in $cases) {
            $rows = @($Data.guiRuns | Where-Object scenario -ceq $scenario)
            $metrics = @('windowMs', 'responsiveMs', 'cpuMs', 'workingSetBytes', 'privateBytes', 'peakWorkingSetBytes')
            if ($scenario -eq 'log' -and $Data.guiReadiness) { $metrics += 'logMarkerMs' }
            if ($Data.extended) { $metrics += 'layoutMs', 'managedBytes' }
            foreach ($metric in $metrics) { Get-PerformancePairs $rows $metric $iterations $Data.smoke }
        }
        if ($Data.extended) {
            if ($Data.editorRuns.Count -ne $editorOperations.Count * $iterations * 2) { throw 'Incomplete editor run.' }
            foreach ($scenario in $editorOperations) {
                $rows = @($Data.editorRuns | Where-Object scenario -ceq $scenario)
                foreach ($metric in 'ms', 'responseMs', 'cpuMs', 'workingSetBytes', 'peakWorkingSetBytes', 'managedBytes') {
                    Get-PerformancePairs $rows $metric $iterations $Data.smoke
                }
            }
        }
    }
    foreach ($scenario in $coreScenarios) {
        $rows = @($Data.coreRuns | Where-Object scenario -ceq $scenario)
        Get-PerformancePairs $rows 'ms' $iterations $Data.smoke
        Get-PerformancePairs $rows 'managedBytes' $iterations $Data.smoke
        if ($current) { Get-PerformancePairs $rows 'cpuMs' $iterations $Data.smoke }
    }
}

function Assert-IndependentRepeat($Data, $Repeat) {
    if ($Data.schema -cne 'rusttext-performance-v2' -or $Repeat.schema -cne $Data.schema -or
        !$Data.runId -or !$Repeat.runId -or $Data.runId -eq $Repeat.runId -or
        !$Data.startedUtc -or !$Repeat.startedUtc -or $Data.startedUtc -eq $Repeat.startedUtc -or
        !$Data.harness.Count -or !$Data.environment.dotnetSdk -or $Data.iterations -lt 6 -or $Repeat.iterations -lt 6 -or
        $Data.smoke -or $Repeat.smoke -or !$Data.environment.machine -or $Data.environment.machine -cne $Repeat.environment.machine -or
        $Data.environment.dotnetSdk -cne $Repeat.environment.dotnetSdk) {
        throw 'Confirmation requires two independent full runs on the same machine and SDK.'
    }
    foreach ($file in $Data.harness) {
        if (!$file.path -or $file.sha256 -cnotmatch '^[a-f0-9]{64}$') { throw 'Missing harness identity.' }
    }
    foreach ($key in 'revisions', 'harness', 'guiFixtures', 'coreFixtures', 'coreOnly', 'extended', 'releaseCheck', 'tabs', 'idleMs', 'memorySampleTargetMs') {
        $left = [System.Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $Data.$key -Depth 10 -Compress))
        $right = [System.Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $Repeat.$key -Depth 10 -Compress))
        if (![System.Text.Json.Nodes.JsonNode]::DeepEquals($left, $right)) {
            throw "Incompatible repeat: $key."
        }
    }
}

function Write-PerformanceReport($Data, [string]$Path, [string]$RawLink = 'raw.json', $Repeat, [string]$RepeatLink) {
    $measurements = @(Get-PerformanceMeasurements $Data)
    $repeated = @{}
    if ($Repeat) {
        Assert-IndependentRepeat $Data $Repeat
        foreach ($row in Get-PerformanceMeasurements $Repeat) { $repeated["$($row.scenario)/$($row.metric)"] = $row.signal }
    }
    $iterations = $Data.iterations
    $mode = if ($Data.smoke) { 'Проверочный прогон с малыми входами.' } else { 'Полные размеры входов.' }
    $lines = [Collections.Generic.List[string]]::new()
    $lines.AddRange([string[]]@(
        '# Парные замеры RustText',
        '',
        "$mode Windows x64, .NET SDK $($Data.environment.dotnetSdk). Зачётных пар на сценарий: $iterations.",
        '',
        "- База: ``$($Data.revisions.baseline)``. Кандидат: ``$($Data.revisions.candidate)``.",
        "- Сырые наблюдения, окружение и идентификаторы входов: [JSON]($RawLink).",
        '',
        'В ячейках медиана [минимум–максимум]. Отношение и изменение рассчитаны внутри пар. При нулевой базе отношение не определено.',
        ''
    ))
    if ($Repeat) { $lines.Add("Независимый [повтор]($RepeatLink): $($Repeat.iterations) пар. Числа в таблице относятся к первой серии.") }
    $skipped = @()
    if ($Data.coreOnly) { $skipped += $guiScenarios }
    if (!$Data.extended) { $skipped += $extendedScenarios + $editorOperations }
    $lines.Add("- Не проверено: $(if ($skipped) { $skipped -join ', ' } else { 'нет пропущенных сценариев стенда' }).")
    $lines.Add("- Ядро, байт: $(($Data.coreFixtures | ForEach-Object { "$($_.name)=$($_.bytes)" }) -join ', ').")
    if (-not $Data.coreOnly) {
        $lines.AddRange([string[]]@(
            "- Окно, байт: $(($Data.guiFixtures | ForEach-Object { "$($_.name)=$($_.bytes)" }) -join ', ').",
            '',
            "Размер EXE: $($Data.binaries.baseline.bytes) / $($Data.binaries.candidate.bytes) байт (база / кандидат); извлечённые DLL: $($Data.binaries.baseline.extractedDllBytes) / $($Data.binaries.candidate.extractedDllBytes) байт.",
            "Видимое окно и ответ на ``WM_NULL`` измерены снаружи; срез памяти — в возрасте около $($Data.memorySampleTargetMs) мс. Cold означает пустой кэш DLL приложения, а не кэш ОС."
        ))
        if ($Data.guiReadiness -ceq 'isolated-recent-files-v1') {
            $lines.Add('До среза памяти путь и режим файла подтверждены записью истории тестового профиля, для лога — также маркером первого кадра.')
        }
        if ($Data.extended) {
            $lines.Add("Расширенная сборка с пробой. Восстановление: $($Data.tabs) вкладок. Операции редактора на actions.txt; простой $($Data.idleMs) мс. Пик накоплен с запуска процесса. Управляемые выделения окна учитывают все потоки.")
        }
    }
    $lines.AddRange([string[]]@(
        'Ядро: результат проверен, включая прогрев. Управляемые выделения только на измеряемом потоке; общий процесс обеих версий.',
        '',
        '| Сценарий | Метрика | База | Кандидат | Кандидат / база | Изменение | Вывод |',
        '| --- | --- | ---: | ---: | ---: | ---: | --- |'
    ))
    $summary = [ordered]@{ 'Подтверждённые регрессии' = @(); 'Подтверждённые улучшения' = @(); 'Требуют повтора' = @() }
    foreach ($row in $measurements) {
        $key = "$($row.scenario)/$($row.metric)"
        $result = 'неопределённо'
        if ($row.signal -and !$Repeat) {
            $result = if ($row.signal -gt 0) { 'сигнал регрессии' } else { 'сигнал улучшения' }
            $summary['Требуют повтора'] += $key
        } elseif ($row.signal -and $row.signal -eq $repeated[$key]) {
            if ($row.signal -gt 0) {
                $result = 'регрессия подтверждена'
                $summary['Подтверждённые регрессии'] += $key
            } else {
                $result = 'улучшение подтверждено'
                $summary['Подтверждённые улучшения'] += $key
            }
        } elseif ($Repeat -and $repeated[$key] -and !$row.signal) {
            $result = 'сигнал только в повторе'
            $summary['Требуют повтора'] += $key
        } elseif ($row.signal) {
            $result = 'неопределённо: сигнал не повторился'
        }
        $lines.Add("| $($row.scenario) | $($row.text) | $result |")
    }
    $lines.Add('')
    foreach ($key in $summary.Keys) {
        $lines.Add("- ${key}: $(if ($summary[$key]) { $summary[$key] -join ', ' } else { 'нет' }).")
    }
    [IO.File]::WriteAllLines($Path, $lines)
}
