[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [ValidateRange(0, 64)]
    [int]$Shards = 0,
    [string]$Filter = '',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solution = 'RustText.slnx'
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
if ($Shards -eq 0) {
    $Shards = [Math]::Min(6, [Math]::Max(1, [Environment]::ProcessorCount))
}
$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$tempDir = Join-Path $tempRoot ('rusttext-parallel-tests-' + [guid]::NewGuid().ToString('N'))

function ConvertTo-ArgumentString([string[]]$Arguments) {
    $parts = foreach ($argument in $Arguments) {
        if ($argument -notmatch '[\s"]') { $argument; continue }
        $escaped = [regex]::Replace($argument, '(\\*)"', '$1$1\"')
        $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
        '"' + $escaped + '"'
    }
    return ($parts -join ' ')
}

function Stop-ProcessTree([System.Diagnostics.Process]$Process) {
    if ($null -eq $Process) { return }
    try {
        if ($Process.HasExited) { return }
    } catch {
        return
    }
    try {
        & taskkill.exe /PID $Process.Id /T /F 2>$null | Out-Null
    } catch {
    }
    try {
        if (-not $Process.WaitForExit(5000)) { $Process.Kill() }
    } catch {
    }
}

function Get-XmlChildText([System.Xml.XmlNode]$Node, [string]$LocalName) {
    if ($null -eq $Node) { return '' }
    $child = $Node.SelectSingleNode("*[local-name()='$LocalName']")
    if ($null -eq $child) { return '' }
    return [string]$child.InnerText
}

function Remove-TempDirectory([string]$Directory, [string]$Root) {
    $full = [System.IO.Path]::GetFullPath($Directory)
    if (-not $full.StartsWith($Root, [StringComparison]::OrdinalIgnoreCase) -or $full -eq $Root) {
        Write-Warning "Skipping cleanup outside the temporary directory root: $full"
        return
    }
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        try {
            if (Test-Path -LiteralPath $full) {
                $item = Get-Item -LiteralPath $full -Force
                if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                    Write-Warning "Skipping cleanup of a reparse-point directory: $full"
                    return
                }
                Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction Stop
            }
            return
        } catch {
            if ($attempt -eq 19) {
                Write-Warning "Could not remove temporary directory ${full}: $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds 100
        }
    }
}

$processes = @()
$exitCode = 0
$locationPushed = $false

try {
    Push-Location -LiteralPath $repoRoot
    $locationPushed = $true

    if (-not $NoBuild) {
        Write-Host "Building $solution ($Configuration)..."
        & $dotnet build $solution -c $Configuration --nologo
        if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
    }

    $listArguments = @('test', $solution, '-c', $Configuration, '--no-build', '--no-restore', '--nologo', '--list-tests')
    if ($Filter) { $listArguments += @('--filter', $Filter) }
    $listOutput = @(& $dotnet @listArguments 2>&1 | ForEach-Object { $_.ToString() })
    $listExit = $LASTEXITCODE
    if ($listExit -ne 0) {
        $listOutput | ForEach-Object { Write-Host $_ }
        throw "dotnet test --list-tests failed with exit code $listExit."
    }

    $expected = New-Object System.Collections.Generic.List[string]
    foreach ($line in $listOutput) {
        if ($line -match '^\s+(RustText\.Tests\..+)$') {
            [void]$expected.Add($Matches[1].TrimEnd())
        }
    }
    if ($expected.Count -eq 0) {
        throw 'No tests were discovered by dotnet test --list-tests.'
    }

    $classMethods = @{}
    foreach ($displayName in $expected) {
        $paren = $displayName.IndexOf('(')
        $methodFull = if ($paren -ge 0) { $displayName.Substring(0, $paren) } else { $displayName }
        $dot = $methodFull.LastIndexOf('.')
        if ($dot -le 0) { throw "Cannot parse test name: $displayName" }
        $class = $methodFull.Substring(0, $dot)
        $method = $methodFull.Substring($dot + 1)
        if (-not $classMethods.ContainsKey($class)) { $classMethods[$class] = [ordered]@{} }
        $methods = $classMethods[$class]
        if (-not $methods.Contains($method)) { $methods[$method] = 0 }
        $methods[$method]++
    }

    $shardCount = 0
    $shardFilters = @()
    if ($Shards -eq 1) {
        # With one shard every discovered test must run; no token filter is needed.
        $shardCount = 1
        $shardFilters = @($(if ($Filter) { $Filter } else { '' }))
    } else {
        # More sharding allows finer buckets because each filter stays shorter.
        # Keep every --filter argument safely below the Windows command-line limit.
        $maxFilterLength = 24000
        $candidateThresholds = if ($Shards -ge 5) { @(1, 20, 80, [int]::MaxValue) } else { @(80, [int]::MaxValue) }
        foreach ($splitThreshold in $candidateThresholds) {
            # Split classes by method so heavy UI tests can be distributed across shards.
            $buckets = New-Object System.Collections.Generic.List[object]
            foreach ($class in ($classMethods.Keys | Sort-Object)) {
                $methods = $classMethods[$class]
                $classCount = 0
                foreach ($count in $methods.Values) { $classCount += [int]$count }
                $methodNames = @($methods.Keys | Sort-Object)
                $hasPrefixCollision = $false
                for ($i = 0; $i -lt $methodNames.Count; $i++) {
                    for ($j = 0; $j -lt $methodNames.Count; $j++) {
                        if ($i -ne $j -and $methodNames[$j].StartsWith($methodNames[$i], [StringComparison]::Ordinal)) {
                            $hasPrefixCollision = $true
                        }
                    }
                }

                if ($classCount -lt $splitThreshold -or $hasPrefixCollision) {
                    $bucket = [pscustomobject]@{
                        Tokens = New-Object System.Collections.Generic.List[string]
                        Count = $classCount
                        Indices = New-Object 'System.Collections.Generic.HashSet[int]'
                    }
                    $classToken = $class + '.'
                    [void]$bucket.Tokens.Add($classToken)
                    for ($index = 0; $index -lt $expected.Count; $index++) {
                        if ($expected[$index].IndexOf($classToken, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                            [void]$bucket.Indices.Add($index)
                        }
                    }
                    [void]$buckets.Add($bucket)
                } else {
                    foreach ($method in $methodNames) {
                        $token = $class + '.' + $method
                        $bucket = [pscustomobject]@{
                            Tokens = New-Object System.Collections.Generic.List[string]
                            Count = [int]$methods[$method]
                            Indices = New-Object 'System.Collections.Generic.HashSet[int]'
                        }
                        [void]$bucket.Tokens.Add($token)
                        for ($index = 0; $index -lt $expected.Count; $index++) {
                            if ($expected[$index].IndexOf($token, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                                [void]$bucket.Indices.Add($index)
                            }
                        }
                        [void]$buckets.Add($bucket)
                    }
                }
            }

            # Merge buckets if filter tokens overlap by substring (for example, prefix-like names).
            $merged = $true
            while ($merged) {
                $merged = $false
                for ($i = 0; $i -lt $buckets.Count -and -not $merged; $i++) {
                    for ($j = $i + 1; $j -lt $buckets.Count; $j++) {
                        $overlap = $false
                        foreach ($item in $buckets[$i].Indices) {
                            if ($buckets[$j].Indices.Contains($item)) { $overlap = $true; break }
                        }
                        if (-not $overlap) { continue }
                        foreach ($token in $buckets[$j].Tokens) {
                            if (-not $buckets[$i].Tokens.Contains($token)) { [void]$buckets[$i].Tokens.Add($token) }
                        }
                        foreach ($item in $buckets[$j].Indices) { [void]$buckets[$i].Indices.Add($item) }
                        $buckets[$i].Count = $buckets[$i].Indices.Count
                        $buckets.RemoveAt($j)
                        $merged = $true
                        break
                    }
                }
            }

            $covered = New-Object 'System.Collections.Generic.HashSet[int]'
            foreach ($bucket in $buckets) {
                foreach ($item in $bucket.Indices) { [void]$covered.Add($item) }
            }
            if ($covered.Count -ne $expected.Count) {
                throw "Internal test partition error: expected $($expected.Count) tests, mapped $($covered.Count)."
            }

            # Greedy balance by test count gives new classes the same automatic placement.
            $shardCount = [Math]::Min($Shards, $buckets.Count)
            $shardBuckets = @()
            for ($index = 0; $index -lt $shardCount; $index++) { $shardBuckets += ,@() }
            $shardCounts = New-Object int[] $shardCount
            foreach ($bucket in ($buckets | Sort-Object @{ Expression = 'Count'; Descending = $true }, @{ Expression = { $_.Tokens[0] }; Descending = $false })) {
                $best = 0
                for ($index = 1; $index -lt $shardCount; $index++) {
                    if ($shardCounts[$index] -lt $shardCounts[$best]) { $best = $index }
                }
                $shardBuckets[$best] += $bucket
                $shardCounts[$best] += $bucket.Count
            }

            $shardFilters = @()
            if ($shardCount -eq 1) {
                $shardFilters = @($(if ($Filter) { $Filter } else { '' }))
                break
            }
            for ($index = 0; $index -lt $shardCount; $index++) {
                $tokens = @($shardBuckets[$index] | ForEach-Object { $_.Tokens } | Sort-Object -Unique)
                $tokenFilter = ($tokens | ForEach-Object { 'FullyQualifiedName~' + $_ }) -join '|'
                $shardFilter = if ($Filter) { '(' + $Filter + ')&(' + $tokenFilter + ')' } else { $tokenFilter }
                $shardFilters += $shardFilter
            }

            $longestFilter = 0
            foreach ($shardFilter in $shardFilters) {
                if ($shardFilter.Length -gt $longestFilter) { $longestFilter = $shardFilter.Length }
            }
            if ($longestFilter -le $maxFilterLength) { break }
        }
        foreach ($shardFilter in $shardFilters) {
            if ($shardFilter.Length -gt 30000) {
                throw "Shard filter is too long for the Windows command line ($($shardFilter.Length) characters)."
            }
        }
    }

    Write-Host "Discovered $($expected.Count) tests; starting $shardCount parallel shard(s)."
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    $wallWatch = [System.Diagnostics.Stopwatch]::StartNew()
    for ($index = 0; $index -lt $shardCount; $index++) {
        $shardDir = Join-Path $tempDir ('shard-' + ($index + 1))
        New-Item -ItemType Directory -Path $shardDir -Force | Out-Null
        $arguments = @('test', $solution, '-c', $Configuration, '--no-build', '--no-restore', '--nologo')
        if ($shardFilters[$index]) { $arguments += @('--filter', $shardFilters[$index]) }
        $arguments += @(
            '--results-directory', $shardDir,
            '--logger', 'trx;LogFileName=result.trx',
            '--logger', 'console;verbosity=minimal'
        )
        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
        $startInfo.FileName = $dotnet
        $startInfo.Arguments = ConvertTo-ArgumentString $arguments
        $startInfo.WorkingDirectory = $repoRoot
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.StandardOutputEncoding = [System.Text.Encoding]::UTF8
        $startInfo.StandardErrorEncoding = [System.Text.Encoding]::UTF8
        $process = New-Object System.Diagnostics.Process
        $process.StartInfo = $startInfo
        [void]$process.Start()
        $entry = [pscustomobject]@{
            Index = $index + 1
            Process = $process
            Dir = $shardDir
            OutLog = Join-Path $shardDir 'stdout.log'
            ErrLog = Join-Path $shardDir 'stderr.log'
            OutTask = $process.StandardOutput.ReadToEndAsync()
            ErrTask = $process.StandardError.ReadToEndAsync()
            Watch = [System.Diagnostics.Stopwatch]::StartNew()
            ExitCode = $null
            Passed = 0
            Failed = 0
            Skipped = 0
            Total = 0
            Failures = New-Object System.Collections.Generic.List[string]
        }
        $processes += $entry
    }

    while ($true) {
        $running = $false
        foreach ($entry in $processes) {
            if ($entry.Process.HasExited) {
                if ($entry.Watch.IsRunning) { $entry.Watch.Stop() }
            } else {
                $running = $true
            }
        }
        if (-not $running) { break }
        Start-Sleep -Milliseconds 100
    }
    $wallWatch.Stop()

    foreach ($entry in $processes) {
        $entry.Process.WaitForExit()
        if ($entry.Watch.IsRunning) { $entry.Watch.Stop() }
        $entry.ExitCode = $entry.Process.ExitCode
        [System.IO.File]::WriteAllText($entry.OutLog, $entry.OutTask.GetAwaiter().GetResult())
        [System.IO.File]::WriteAllText($entry.ErrLog, $entry.ErrTask.GetAwaiter().GetResult())
    }

    $allIds = New-Object 'System.Collections.Generic.HashSet[string]'
    $duplicateIds = New-Object System.Collections.Generic.List[string]
    $totalExecuted = 0
    $totalPassed = 0
    $totalFailed = 0
    $totalSkipped = 0
    $bad = $false

    foreach ($entry in $processes) {
        $trxPath = Join-Path $entry.Dir 'result.trx'
        if (Test-Path -LiteralPath $trxPath) {
            [xml]$trx = [System.IO.File]::ReadAllText($trxPath, [System.Text.Encoding]::UTF8)
            $results = @($trx.SelectNodes("/*[local-name()='TestRun']/*[local-name()='Results']/*[local-name()='UnitTestResult']"))
            foreach ($result in $results) {
                $entry.Total++
                $totalExecuted++
                $outcome = [string]$result.GetAttribute('outcome')
                $testName = [string]$result.GetAttribute('testName')
                if ($outcome -eq 'Passed') {
                    $entry.Passed++
                    $totalPassed++
                } elseif ($outcome -in @('NotExecuted', 'Skipped')) {
                    $entry.Skipped++
                    $totalSkipped++
                } else {
                    $entry.Failed++
                    $totalFailed++
                    $message = ''
                    $output = $result.SelectSingleNode("*[local-name()='Output']")
                    $errorInfo = if ($null -ne $output) { $output.SelectSingleNode("*[local-name()='ErrorInfo']") } else { $null }
                    if ($null -ne $errorInfo) {
                        $message = Get-XmlChildText $errorInfo 'Message'
                        $stack = Get-XmlChildText $errorInfo 'StackTrace'
                        if ($stack) { $message = (($message, $stack | Where-Object { $_ }) -join "`n") }
                    }
                    if (-not $message -and $null -ne $output) {
                        $stdout = Get-XmlChildText $output 'StdOut'
                        $stderr = Get-XmlChildText $output 'StdErr'
                        $message = (@($stdout, $stderr) | Where-Object { $_ }) -join "`n"
                    }
                    $detail = "FAIL [shard $($entry.Index)] $testName"
                    if ($message) {
                        $detail += "`n  " + ($message -replace "`r?`n", "`n  ")
                    }
                    [void]$entry.Failures.Add($detail)
                }
                $testId = [string]$result.GetAttribute('testId')
                if ($testId -and -not $allIds.Add($testId)) {
                    [void]$duplicateIds.Add("[$($entry.Index)] $testName ($testId)")
                }
            }
        }
        if ($entry.ExitCode -ne 0 -and $entry.Failures.Count -eq 0) {
            $detail = "FAIL [shard $($entry.Index)] dotnet test exited with code $($entry.ExitCode)"
            foreach ($logPath in @($entry.OutLog, $entry.ErrLog)) {
                if (Test-Path -LiteralPath $logPath) {
                    $tail = @(Get-Content -LiteralPath $logPath -Tail 30)
                    if ($tail.Count -gt 0) {
                        $detail += "`n  " + (($logPath | Split-Path -Leaf) + ':') + "`n  " + ($tail -join "`n  ")
                    }
                }
            }
            [void]$entry.Failures.Add($detail)
        }
        if ($entry.ExitCode -ne 0 -or $entry.Failed -gt 0) { $bad = $true }
    }

    if ($duplicateIds.Count -gt 0) { $bad = $true }
    if ($totalExecuted -ne $expected.Count) { $bad = $true }

    Write-Host ''
    foreach ($entry in $processes) {
        $seconds = [Math]::Round($entry.Watch.Elapsed.TotalSeconds, 1)
        Write-Host ("Shard {0}/{1}: {2}s | passed {3}, failed {4}, skipped {5}, total {6} | exit {7}" -f
            $entry.Index, $processes.Count, $seconds, $entry.Passed, $entry.Failed, $entry.Skipped, $entry.Total, $entry.ExitCode)
        foreach ($failure in $entry.Failures) { Write-Host $failure }
    }
    if ($duplicateIds.Count -gt 0) {
        Write-Host "Duplicate test ids across shards:"
        foreach ($duplicate in $duplicateIds) { Write-Host "  $duplicate" }
    }
    if ($totalExecuted -ne $expected.Count) {
        Write-Host "Test count mismatch: expected $($expected.Count) from --list-tests, executed $totalExecuted."
    }
    Write-Host ("Total: wall {0}s | passed {1}, failed {2}, skipped {3}, executed {4}/{5}" -f
        [Math]::Round($wallWatch.Elapsed.TotalSeconds, 1), $totalPassed, $totalFailed, $totalSkipped, $totalExecuted, $expected.Count)
    if ($bad) { $exitCode = 1 }
}
catch {
    Write-Host ("ERROR: " + $_.Exception.Message) -ForegroundColor Red
    $exitCode = 1
}
finally {
    foreach ($entry in $processes) {
        if ($null -ne $entry.Process) {
            try { Stop-ProcessTree $entry.Process }
            finally { $entry.Process.Dispose() }
        }
    }
    if ($locationPushed) {
        try { Pop-Location } catch { }
    }
    Remove-TempDirectory $tempDir $tempRoot
}
exit $exitCode
