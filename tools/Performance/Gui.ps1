Add-Type -Path (Join-Path $PSScriptRoot 'WindowsProbe.cs')

function New-PerformanceFixture([string]$Path, [long]$TargetBytes, [string]$Prefix, [string]$Record, [string]$Suffix) {
    $encoding = [Text.UTF8Encoding]::new($false)
    $start = $encoding.GetBytes($Prefix)
    $end = $encoding.GetBytes($Suffix)
    $unit = $encoding.GetByteCount($Record)
    $unitsPerBlock = [int][Math]::Floor(1MB / $unit)
    $block = $encoding.GetBytes($Record * $unitsPerBlock)
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew)
    try {
        $stream.Write($start)
        $remaining = [long][Math]::Floor(($TargetBytes - $start.Length - $end.Length) / $unit)
        while ($remaining -gt 0) {
            $units = [int][Math]::Min($unitsPerBlock, $remaining)
            $stream.Write($block, 0, $units * $unit)
            $remaining -= $units
        }
        $stream.Write($end)
        $stream.Flush($true)
    } finally {
        $stream.Dispose()
    }
    Get-PerformanceFileIdentity $Path
}

function Get-PerformanceOpenedMode([string]$RecentPath, [string]$ExpectedPath) {
    if (-not [IO.File]::Exists($RecentPath)) { return }
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    try {
        $stream = [IO.File]::Open($RecentPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
        try {
            $reader = [IO.StreamReader]::new($stream)
            try { $content = $reader.ReadToEnd() } finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
    } catch [IO.IOException] {
        # The profile writes this file by atomic replacement. Recheck on the next poll.
        return
    }
    $entries = ConvertFrom-Json -InputObject $content -AsHashtable -NoEnumerate
    foreach ($entry in $entries) {
        if (-not [string]::Equals($entry.path, $ExpectedPath, [StringComparison]::OrdinalIgnoreCase)) { continue }
        if ($entry.log -is [Collections.IDictionary]) {
            if ($entry.log.edit_pages -isnot [bool]) { return }
            if ($entry.log.edit_pages) { return 'paged-editor' }
            if ($entry.view_as_log -ceq $true) { return 'log' }
        } elseif ($entry.view_as_log -ceq $false -and $entry.line_count -gt 0) {
            # RecordRecentAsync takes the line count from the attached editor, after loading.
            return 'editor'
        }
        return
    }
}

function Assert-PerformanceSave([string]$Fixture, [string]$WorkingCopy) {
    $original = [IO.File]::ReadAllText($Fixture)
    if (!$original.EndsWith('NEEDLE_42', [StringComparison]::Ordinal)) { throw 'Missing editing marker.' }
    $expected = [Text.Encoding]::UTF8.GetBytes($original.Substring(0, $original.Length - 'NEEDLE_42'.Length) + 'FOUND')
    if (![Linq.Enumerable]::SequenceEqual[byte]($expected, [IO.File]::ReadAllBytes($WorkingCopy))) {
        throw 'Saved working copy differs from the expected edit.'
    }
}

function Invoke-PerformanceGuiSample($Case, [string]$App, [string]$Exe, [int]$Iteration, [int]$Order,
                                    [int]$SampleMs, [string]$WarmNative) {
    $id = "$($Case.Name)-$Iteration-$App"
    $profile = Join-Path $workRoot "profiles/$id"
    $settings = Join-Path $profile 'dotnet-demo'
    $null = New-Item -ItemType Directory -Path $settings
    $openAsLog = if ($Case.LargeFileAsPagedEditor) { 'false' } else { 'true' }
    [IO.File]::WriteAllText((Join-Path $settings 'settings.json'),
        "{`"open_large_files_as_log`":$openAsLog,`"auto_check_updates`":false,`"auto_check_updates_choice_made`":true}")
    $recentPath = Join-Path $settings 'recent-files.json'
    if ($Case.Cache -eq 'warm') {
        Copy-Item -LiteralPath $WarmNative -Destination (Join-Path $profile 'native') -Recurse
    }
    if ($Case.Name -eq 'restore') {
        $seed = Join-Path (Split-Path -Parent $WarmNative) 'seed/dotnet-demo'
        foreach ($folder in 'session', 'drafts') {
            Copy-Item -LiteralPath (Join-Path $seed $folder) -Destination $settings -Recurse
        }
    }

    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = Split-Path -Parent $Exe
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -like 'RUSTTEXT_*') { $null = $start.Environment.Remove($key) }
    }
    $start.Environment['RUSTTEXT_PROFILE_DIR'] = $profile
    $start.Environment['RUSTTEXT_MEASURE'] = '1'
    if ($Extended) {
        $start.RedirectStandardInput = $Case.Name -in 'text', 'json', 'single-line', 'editing', 'log', 'restore'
        $start.Environment['RUSTTEXT_CASE'] = $Case.Name
        $start.Environment['RUSTTEXT_TABS'] = "$($data.tabs)"
        $start.Environment['RUSTTEXT_IDLE_MS'] = "$($data.idleMs)"
    }
    $expectedTitle = if ($Case.Name -eq 'restore') { 'draft-1 — RustText' } else { 'RustText' }
    $expectedMode = $null
    $inputPath = $Case.Path
    if ($Case.Name -eq 'editing') {
        $inputPath = (Copy-Item -LiteralPath $Case.Path -Destination $profile -PassThru).FullName
    }
    if ($inputPath) {
        $start.ArgumentList.Add($inputPath)
        $expectedTitle = "$([IO.Path]::GetFileName($inputPath)) — RustText"
        $expectedMode = if ($Case.Name -eq 'log') { 'log' } else { 'editor' }
    }

    $sample = [ordered]@{
        scenario = $Case.Name; app = $App; iteration = $Iteration; order = $Order; cache = $Case.Cache
        startedUtc = [datetime]::UtcNow.ToString('o'); status = 'failed'; windowMs = $null; responsiveMs = $null
        readyMs = $null; openedMode = $null; logMarkerMs = $null; memorySampleMs = $null; workingSetBytes = $null
        peakWorkingSetBytes = $null; privateBytes = $null; cpuMs = $null; title = ''; exitCode = $null
        killed = $false; stdout = ''; stderr = ''; error = $null
    }
    $process = $stdout = $stderr = $null
    $window = [IntPtr]::Zero
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = [Diagnostics.Process]::Start($start)
        $stdout = [RustTextPerformanceOutput]::new($process.StandardOutput, $clock)
        $stderr = [RustTextPerformanceOutput]::new($process.StandardError, $clock)
        while (-not $process.HasExited -and $clock.ElapsedMilliseconds -lt [Math]::Max(15000, $SampleMs + 5000)) {
            if ($Extended -and $stdout.Text.Contains('RUSTTEXT probe_failed')) { throw 'Window probe failed.' }
            if ($null -eq $sample.memorySampleMs -and $clock.ElapsedMilliseconds -ge $SampleMs) {
                $process.Refresh()
                $sample.memorySampleMs = $clock.Elapsed.TotalMilliseconds
                $sample.workingSetBytes = $process.WorkingSet64
                $sample.peakWorkingSetBytes = $process.PeakWorkingSet64
                $sample.privateBytes = $process.PrivateMemorySize64
                $sample.cpuMs = $process.TotalProcessorTime.TotalMilliseconds
            }
            if ($window -eq [IntPtr]::Zero) {
                $window = [RustTextPerformanceWindows]::VisibleWindow($process.Id)
                if ($window -ne [IntPtr]::Zero) { $sample.windowMs = $clock.Elapsed.TotalMilliseconds }
            }
            if ($window -ne [IntPtr]::Zero) {
                if ($null -eq $sample.responsiveMs -and [RustTextPerformanceWindows]::Responds($window)) {
                    $sample.responsiveMs = $clock.Elapsed.TotalMilliseconds
                }
                $sample.title = [RustTextPerformanceWindows]::Title($window)
                if ($null -eq $sample.readyMs -and $null -ne $sample.responsiveMs -and $sample.title -ceq $expectedTitle) {
                    if ($expectedMode -and -not $sample.openedMode) {
                        $sample.openedMode = Get-PerformanceOpenedMode $recentPath $inputPath
                    }
                    if (-not $expectedMode -or ($sample.openedMode -ceq $expectedMode -and
                        ($expectedMode -ne 'log' -or $null -ne $stdout.MarkerMs))) {
                        $sample.readyMs = $clock.Elapsed.TotalMilliseconds
                    }
                }
            }
            if ($null -ne $sample.memorySampleMs -and $null -ne $sample.responsiveMs) { break }
            Start-Sleep -Milliseconds 5
        }
        if ($process.HasExited -or $null -eq $sample.memorySampleMs -or $null -eq $sample.responsiveMs) {
            throw 'Process exited early or window/memory observations timed out.'
        }
        if ($sample.memorySampleMs - $SampleMs -gt 100) { throw 'Memory sample missed its 100 ms sampling window.' }
        if ($null -eq $sample.readyMs -or $sample.readyMs -gt $sample.memorySampleMs) {
            throw "Expected '$expectedTitle' with confirmed mode '$expectedMode' before the memory sample; observed '$($sample.openedMode)'."
        }
        if ($Extended) {
            $sample.layoutMs = $stdout.LayoutMs
            $sample.managedBytes = $stdout.ManagedBytes
            if (!$sample.layoutMs -or $sample.layoutMs -gt $sample.memorySampleMs) { throw 'Layout not ready at memory sample.' }
        }
        if ($start.RedirectStandardInput) {
            $process.StandardInput.WriteLine('start')
            while (!$stdout.Text.Contains('RUSTTEXT editor_done')) {
                if ($process.HasExited -or $stdout.Text.Contains('RUSTTEXT probe_failed') -or $clock.ElapsedMilliseconds -gt $SampleMs + 60000) {
                    throw 'Editor verification failed or timed out.'
                }
                Start-Sleep -Milliseconds 20
            }
        }
        if ($Case.Name -eq 'editing') {
            $lines = @($stdout.Text -split '\r?\n' | Where-Object { $_.StartsWith("editor`t") })
            if ($lines.Count -ne $editorOperations.Count) { throw 'Incomplete editor actions.' }
            for ($i = 0; $i -lt $lines.Count; $i++) {
                $fields = $lines[$i].Split("`t")
                if ($fields.Count -ne 8 -or $fields[1] -cne $editorOperations[$i]) { throw "Invalid editor observation: $($lines[$i])" }
                $row = [ordered]@{
                    scenario = $fields[1]; app = $App; iteration = $Iteration; order = $Order; status = 'ok'
                    ms = [double]$fields[2]; responseMs = [double]$fields[3]; cpuMs = [double]$fields[4]
                    workingSetBytes = [long]$fields[5]; peakWorkingSetBytes = [long]$fields[6]; managedBytes = [long]$fields[7]
                }
                if ($Iteration) { $data.editorRuns.Add($row) }
            }
        }
        $sample.status = 'ok'
    } catch {
        $sample.error = $_.Exception.Message
    } finally {
        try {
            if ($process) {
                if (-not $process.HasExited) {
                    if ($window -ne [IntPtr]::Zero) { [RustTextPerformanceWindows]::Close($window, $process.Id) }
                    if ($window -eq [IntPtr]::Zero -or -not $process.WaitForExit(5000)) {
                        $sample.killed = $true
                        try { $process.Kill($true) } catch { if (-not $process.HasExited) { throw } }
                        if (-not $process.WaitForExit(3000)) { throw 'Process did not exit after termination.' }
                    }
                }
                $sample.exitCode = $process.ExitCode
                if ($stdout) {
                    if (-not $stdout.Finish(3000)) { throw 'Timed out draining standard output.' }
                    $sample.stdout = $stdout.Text
                    $sample.logMarkerMs = $stdout.MarkerMs
                }
                if ($stderr) {
                    if (-not $stderr.Finish(3000)) { throw 'Timed out draining standard error.' }
                    $sample.stderr = $stderr.Text
                }
                if ($sample.killed -or $sample.exitCode -ne 0) { throw 'Process failed to shut down normally.' }
                if ($Case.Name -ne 'log' -and $null -ne $sample.logMarkerMs) { throw 'Unexpected log view.' }
                if ($Case.Name -eq 'editing') { Assert-PerformanceSave $Case.Path $inputPath }
            }
        } catch {
            $sample.status = 'failed'
            if (-not $sample.error) { $sample.error = $_.Exception.Message }
        } finally {
            if ($process) { $process.Dispose() }
            Save-PerformanceJson $sample (Join-Path $runRoot "gui/$id.json")
        }
    }
    if ($sample.status -ne 'ok') { throw "${id}: $($sample.error) See gui/$id.json." }
    if ($Case.Name -ne 'warmup') { Remove-PerformanceDirectory $profile }
    return $sample
}
