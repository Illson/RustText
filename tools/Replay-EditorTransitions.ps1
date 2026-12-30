[CmdletBinding()]
param([switch]$Compare)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$project = 'tests/RustText.Tests'
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$versions = @(
    @{ Commit = '243a7c0bce007e112e1677d4ca8840548f4a00bf'; WrongFile = $true;  WrongDecoder = $true  }
    @{ Commit = '8d756931638eab828cf6a7422b3c7292578fafcc'; WrongFile = $false; WrongDecoder = $true  }
    @{ Commit = 'bcc41a9a97a4b3b04ef728171a44b5d8cfea2b1a'; WrongFile = $false; WrongDecoder = $false }
)

function Build-Tests {
    # As in CoreBench, avoid leaving MSBuild workers or Avalonia telemetry in the temporary tree.
    & $dotnet build RustText.slnx -c Debug --nologo -v:q --disable-build-servers '-p:UsedAvaloniaProducts='
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
}

function Test-Report([xml]$Report, [int]$ExitCode, [hashtable]$Cases) {
    $run = $Report.TestRun
    $rows = @($run.Results.UnitTestResult)
    $counts = $run.ResultSummary.Counters
    $start = [DateTimeOffset]::Parse($run.Times.start)
    $elapsed = ([DateTimeOffset]::Parse($run.Times.finish) - $start).TotalSeconds
    if ($null -ne $Cases) { $Cases = $Cases.Clone() }
    $expected = if ($null -ne $Cases) { $Cases.Count } else { 2799 } # Original suite at 243a7c0b, before copying any probes.
    $failures = if ($null -ne $Cases) { @($Cases.Values | Where-Object { $_ }).Count } else { 0 }
    $status = if ($failures) { 'Failed' } else { 'Completed' }
    if ($ExitCode -ne [int]($failures -gt 0) -or $run.ResultSummary.outcome -cne $status -or
        $rows.Count -ne $expected -or $expected -ne $counts.total -or $expected -ne $counts.executed -or
        $failures -ne $counts.failed -or ($expected - $failures) -ne $counts.passed) {
        throw "Unexpected run: exit=$ExitCode, $($counts.OuterXml)"
    }
    $prefix = 'RustText.Tests.EditorTransitions.'
    # Display names may be truncated: two original theory rows have the same visible name.
    $seen = [Collections.Generic.HashSet[string]]::new()
    foreach ($row in $rows) {
        if (!$seen.Add($row.testId)) { throw "Duplicate test ID: $($row.testId)" }
        $name = $row.testName
        if ($null -eq $Cases) {
            if ($row.outcome -cne 'Passed' -or $name.StartsWith($prefix)) { throw "Not the original passing suite: $name" }
            continue
        }
        if (!$name.StartsWith($prefix)) { throw "Unexpected test: $name" }
        $key = $name.Substring($prefix.Length)
        if ($Cases.Keys -cnotcontains $key) { throw "Extra or duplicate case: $name" }
        $message = $Cases[$key]
        $Cases.Remove($key)
        if ($message) {
            if ($row.outcome -cne 'Failed' -or $row.Output.ErrorInfo.Message -cne $message) {
                throw "Did not reproduce the expected failure: $name"
            }
            $seconds = ([DateTimeOffset]::Parse($row.endTime) - $start).TotalSeconds
            Write-Host ('  {0:N2}s {1}: {2}' -f $seconds, $key, $message)
        } elseif ($row.outcome -cne 'Passed') { throw "Control did not pass: $name" }
    }
    if ($null -ne $Cases -and $Cases.Count) { throw "Missing cases: $($Cases.Keys)" }
    Write-Host ('  {0} passed, {1} expected failures, {2:N2}s (TRX)' -f $counts.passed, $counts.failed, $elapsed)
}

function Invoke-Suite([string]$Name, [hashtable]$Cases = $null) {
    $arguments = @('test', $project, '--no-build', '--disable-build-servers', '--nologo', '--logger', "trx;LogFileName=$Name.trx", '--results-directory', '.')
    if ($Cases) {
        $filters = $Cases.Keys | ForEach-Object { 'FullyQualifiedName=RustText.Tests.EditorTransitions.' + $_.Split('(')[0] }
        $arguments += @('--filter', (($filters | Sort-Object -Unique) -join '|'))
    }
    Write-Host $Name
    $process = Start-Process $dotnet -ArgumentList $arguments -PassThru -Wait -NoNewWindow `
        -RedirectStandardOutput "$Name.out" -RedirectStandardError "$Name.err"
    try {
        $report = [xml]::new()
        $report.Load((Join-Path $PWD "$Name.trx"))
        Test-Report $report $process.ExitCode $Cases
    } catch {
        Get-Content -LiteralPath "$Name.out", "$Name.err" -Encoding UTF8 | Write-Host
        throw
    }
}

function Assert-NoRedirect([IO.FileSystemInfo]$Item) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to delete link: $($Item.FullName)" }
    if ($Item -is [IO.DirectoryInfo]) {
        foreach ($child in $Item.EnumerateFileSystemInfos()) { Assert-NoRedirect $child }
    }
}

function Remove-Export([string]$work, [string]$temp) {
    $directory = [IO.DirectoryInfo]::new($work)
    if ($directory.Parent.FullName -ne [IO.DirectoryInfo]::new($temp).FullName.TrimEnd('\') -or $directory.Name -notmatch '^rt-[0-9a-f]{32}$') {
        throw "Unexpected cleanup path: $work"
    }
    # Windows can briefly retain a child's working directory after dotnet returns.
    for ($attempt = 1; ; $attempt++) {
        $directory.Refresh()
        Assert-NoRedirect $directory
        try { $directory.Delete($true); return }
        catch [IO.IOException] {
            if ($attempt -ge 20 -or ($_.Exception.GetBaseException().HResult -band 0xffff) -ne 32) { throw }
            Start-Sleep -Milliseconds 100
        }
    }
}

$reason = 'wrong-decoder: UTF-8 read as Windows-1251; search hits: 0 -> 0'
foreach ($version in $versions) {
    $sha = $version.Commit
    Write-Host $sha
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $work = Join-Path $temp ('rt-' + [guid]::NewGuid().ToString('N'))
    $archive = Join-Path $work 'source.zip'
    $source = Join-Path $work 'src'
    New-Item -ItemType Directory -Path $work | Out-Null
    try {
        git --no-replace-objects -C $repo archive --format=zip --output=$archive $sha
        if ($LASTEXITCODE -ne 0) { throw "Cannot export $sha. Use a clone with full history." }
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $source)
        Push-Location -LiteralPath $source
        try {
            if ($Compare -and $version.WrongFile) { Build-Tests; Invoke-Suite 'original' }
            foreach ($part in '', '.Focus', '.History', '.Sequences') {
                Copy-Item -LiteralPath (Join-Path $repo "$project/EditorTransitions$part.cs") -Destination $project
            }
            Build-Tests
            $pairs = @{ ReloadBeforeHandoff = ''; HandoffBeforeReload = ''; ReplaceAfterReopen = ''; ReplaceWithoutReopen = '' }
            $seeds = @{}
            foreach ($seed in 277, 268, 273, 266) { $seeds["HistorySequence(seed: $seed)"] = '' }
            if ($version.WrongFile) {
                $pairs.ReloadBeforeHandoff = 'wrong-file: Ctrl+S wrote Z to the right log and left the selected file unchanged'
            }
            if ($version.WrongDecoder) {
                $pairs.ReplaceAfterReopen = "RustText.Tests.EditorTransitions+HistoryFailure : $reason"
                $seeds['HistorySequence(seed: 277)'] = "$reason; seed=277; trace=ReopenAndClose,Append,Rewrite,Checkpoint; minimal=ReopenAndClose,Rewrite"
                $seeds['HistorySequence(seed: 268)'] = "$reason; seed=268; trace=Checkpoint,ReopenAndClose,Rotate,Append; minimal=ReopenAndClose,Rotate"
            }
            Invoke-Suite 'pairs' $pairs
            Invoke-Suite 'seeds' $seeds
        } finally { Pop-Location }
    } finally { Remove-Export $work $temp }
}
Write-Host 'PASS: both controls, failure signatures and minimal traces match the three revisions.'
