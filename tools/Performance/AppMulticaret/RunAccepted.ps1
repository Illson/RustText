param([string]$OutputDirectory, [ValidateRange(1,4)][int]$SeriesCount = 2,
    [ValidateRange(1,10)][int]$ProcessRounds = 6, [ValidateRange(1,20)][int]$Repetitions = 1)
$ErrorActionPreference = 'Stop'
if (-not $OutputDirectory -or -not [IO.Path]::IsPathFullyQualified($OutputDirectory)) { throw 'Pass absolute output directory' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output directory must be new' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$baseline = Join-Path $repo 'target/app-multicaret/native/RustText.Tests.exe'
$candidate = Join-Path $repo 'target/app-multicaret/native-candidate/RustText.Tests.exe'
$probe = Join-Path $repo 'target/app-multicaret/native-probe/RustText.Tests.exe'
function Read-BuildSource([string]$Executable, [string]$ExpectedRevision) {
    $path = Join-Path (Split-Path -Parent $Executable) 'source.json'
    $source = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($source.revision -cne $ExpectedRevision -or
        $source.executableSha256 -cne (Get-FileHash -LiteralPath $Executable).Hash) {
        throw "$path does not match the pinned build; rerun PublishCommands.ps1"
    }
    $source
}
$baselineSource = Read-BuildSource $baseline '99cf1ddbdbfa47b7f17abed308733ca0f5de5c44'
$candidateSource = Read-BuildSource $candidate '74aebff58fc9357bc616de4c3b740fb684bed8bf'
$work = Join-Path $repo ('target/app-multicaret/accepted-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $OutputDirectory,$work -Force | Out-Null
$env:APPDATA = Join-Path $work 'appdata'
$env:TEMP = $env:TMP = Join-Path $work 'tmp'
New-Item -ItemType Directory -Path $env:APPDATA,$env:TEMP -Force | Out-Null
$metadata = [ordered]@{
    StartedUtc = [DateTime]::UtcNow.ToString('O'); Baseline = $baselineSource.revision;
    Candidate = $candidateSource.revision; OS = [Environment]::OSVersion.VersionString;
    BaselineSource = $baselineSource; CandidateSource = $candidateSource;
    LogicalProcessors = [Environment]::ProcessorCount; SeriesCount = $SeriesCount; ProcessRoundsPerSeries = $ProcessRounds;
    RepetitionsWithinProcess = $Repetitions; SessionHistoryBaselineRoundsPerSeries = 6; FunctionalRounds = 3;
    Mode = 'exclusive native AOT headless CPU command/update/render; no display presentation';
    BaselineSha256 = $baselineSource.executableSha256;
    CandidateSha256 = $candidateSource.executableSha256;
    ProbeSha256 = (Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash;
}
$metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory 'environment.json') -Encoding utf8
$commands = [System.Collections.Generic.List[string]]::new()
$observations = [System.Collections.Generic.List[string]]::new()
for ($series = 1; $series -le $SeriesCount; $series++) {
for ($round = 1; $round -le $ProcessRounds; $round++) {
    foreach ($carets in 1,10,100,1000,10000) {
        # Alternate first variant between process rounds to expose order/thermal effects.
        $variants = if ($round % 2 -eq 1) { @('baseline','candidate') } else { @('candidate','baseline') }
        foreach ($variant in $variants) {
            $exe = if ($variant -eq 'baseline') { $baseline } else { $candidate }
            $profile = Join-Path $work "$variant-$series-$round-$carets"
            $lines = @(& $exe $profile $carets $Repetitions 2>&1)
            if ($LASTEXITCODE -ne 0) { $lines | Out-String | Write-Output; throw "$variant K=$carets failed" }
            if (-not ($lines -match '^binary\s+Amd64\s+CLR=False')) { throw 'Not Native AOT Amd64' }
            foreach ($line in $lines) { $commands.Add("$variant`t$series`t$round`t$line") }
            Write-Output "$variant series=$series round=$round K=$carets verified"
        }
    }
}
}
$commands | Set-Content -LiteralPath (Join-Path $OutputDirectory 'commands.tsv') -Encoding utf8
foreach ($case in @(@('workers',1000),@('sessions',1),@('sessions',20),@('sessions',100),@('history',100),@('history',10000),@('caret',1))) {
    $baseline = $case[0] -in @('sessions','history')
    $appSeriesCount = if ($baseline) { $SeriesCount } else { 1 }
    $appRounds = if ($baseline) { 6 } else { 3 }
    for ($series = 1; $series -le $appSeriesCount; $series++) {
    for ($round = 1; $round -le $appRounds; $round++) {
        $mode = $case[0]; $size = $case[1]
        $lines = @(& $probe (Join-Path $work "$mode-$size-$series-$round") $mode $size 2>&1)
        if ($LASTEXITCODE -ne 0) { $lines | Out-String | Write-Output; throw "$mode count=$size failed" }
        foreach ($line in $lines) { $observations.Add("$mode`t$size`t$series`t$round`t$line") }
        Write-Output "$mode series=$series round=$round count=$size verified"
    }
    }
}
$observations | Set-Content -LiteralPath (Join-Path $OutputDirectory 'application.tsv') -Encoding utf8
Write-Output "Raw results saved in $OutputDirectory; task fixtures retained at $work for cleanup after review"
