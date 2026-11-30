param(
    [ValidateSet('Prepare', 'Run', 'Cleanup')][string]$Phase = 'Run',
    [int]$Repetitions = 3,
    [string]$ReferencePath = 'C:/Users/Invok/.cache/opencode/bin/rg.exe'
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$task = Join-Path $repo 'target/directory-search'
$exe = Join-Path $task 'native-aot-final/RustText.Tests.exe'
$rg = Join-Path $task 'reference/rg.exe'
$corpora = @('corpus-1000', 'corpus-100000', 'corpus-large')
function Remove-Corpus([string]$name) {
    if ($name -notin $corpora) { throw 'Unexpected corpus name' }
    $path = [IO.Path]::GetFullPath((Join-Path $task $name))
    if (-not $path.StartsWith($task + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Cleanup escaped task directory' }
    if (-not (Test-Path -LiteralPath $path)) { return }
    function Check-Tree([string]$directory) {
        $entry = Get-Item -LiteralPath $directory -Force
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Cleanup found a reparse point' }
        foreach ($child in Get-ChildItem -LiteralPath $directory -Force) {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Cleanup found a reparse point' }
            if ($child.PSIsContainer) { Check-Tree $child.FullName }
        }
    }
    Check-Tree $path
    Remove-Item -LiteralPath $path -Recurse -Force
}
function Invoke-Lab([string[]]$arguments) {
    $output = @(& $exe @arguments)
    if ($LASTEXITCODE -ne 0) { throw "Laboratory failed ($LASTEXITCODE): $arguments" }
    return $output
}
if ($Phase -eq 'Cleanup') { foreach ($name in $corpora) { Remove-Corpus $name }; exit }
if ($Phase -eq 'Prepare') {
    New-Item -ItemType Directory -Force -Path (Join-Path $task 'reference') | Out-Null
    Copy-Item -LiteralPath $ReferencePath -Destination $rg -Force
    if ((Get-FileHash -LiteralPath $rg).Hash -ne 'DECDD4992F3F1B9A5EF9898F1B40AB16886D579D6516B4EFD3D5EAA19364E408') { throw 'Unexpected pinned rg hash' }
    foreach ($name in $corpora) { if (Test-Path -LiteralPath (Join-Path $task $name)) { throw "Corpus exists: $name" } }
    Invoke-Lab @('--make-corpus', (Join-Path $task 'corpus-1000'), '1000')
    Invoke-Lab @('--make-corpus', (Join-Path $task 'corpus-100000'), '100000')
    Invoke-Lab @('--make-large', (Join-Path $task 'corpus-large'))
    exit
}
if ($Repetitions -lt 3) { throw 'At least three serial pairs required' }
if ((Get-FileHash -LiteralPath $rg).Hash -ne 'DECDD4992F3F1B9A5EF9898F1B40AB16886D579D6516B4EFD3D5EAA19364E408') { throw 'Unexpected pinned rg hash' }
$resultDir = Join-Path $PSScriptRoot 'results'
New-Item -ItemType Directory -Force -Path $resultDir | Out-Null
$stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
$raw = Join-Path $resultDir "$stamp.jsonl"
$metadata = [ordered]@{ Type = 'metadata'; Utc = [DateTime]::UtcNow.ToString('o'); Repetitions = $Repetitions; Cpu = $env:PROCESSOR_IDENTIFIER;
    LogicalProcessors = [Environment]::ProcessorCount; Os = [Environment]::OSVersion.VersionString;
    ExecutableSha256 = (Get-FileHash -LiteralPath $exe).Hash; RipgrepSha256 = (Get-FileHash -LiteralPath $rg).Hash;
    RipgrepVersion = @(& $rg --version); Baseline = '6c304f3a10b5ee5bd6f157b92b97f970a57030b9';
    Method = 'Native AOT; one new process per sample; own exe startup excluded, rg spawn included; 5ms resource samples; OS cache not flushed; serial alternating pairs; no concurrent build/tests';
    SourceSha256 = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' | ForEach-Object { @{ File = $_.Name; Hash = (Get-FileHash -LiteralPath $_.FullName).Hash } }) }
$metadata | ConvertTo-Json -Depth 6 -Compress | Set-Content -LiteralPath $raw -Encoding utf8
try {
    # Warmup validates the runner and pays neither managed JIT nor an unrecorded large-corpus traversal.
    foreach ($variant in @('pipeline', 'rg')) { $null = Invoke-Lab @('--measure', (Join-Path $task 'corpus-1000'), $rg, $variant, 'needle', 'false') }
    $case = 0
    foreach ($corpus in $corpora) {
        foreach ($regex in @($false, $true)) {
            $pattern = if ($regex) { 'needle[0-9]{6}' } else { 'needle' }
            for ($repeat = 0; $repeat -lt $Repetitions; $repeat++) {
                $order = if (($repeat + $case) % 2 -eq 0) { @('pipeline', 'rg') } else { @('rg', 'pipeline') }
                $pair = @{}
                foreach ($variant in $order) {
                    $output = Invoke-Lab @('--measure', (Join-Path $task $corpus), $rg, $variant, $pattern, $regex.ToString())
                    $line = $output | Where-Object { $_.StartsWith("directory-result`t") }; $cells = $line -split "`t"
                    $record = [ordered]@{ Type = 'measurement'; Corpus = $corpus; Regex = $regex; Repeat = $repeat; Variant = $variant; Cells = $cells;
                        Resources = (($output | Where-Object { $_.StartsWith("resources`t") }) -split "`t", 2)[1] | ConvertFrom-Json }
                    $record | ConvertTo-Json -Depth 6 -Compress | Add-Content -LiteralPath $raw -Encoding utf8
                    $pair[$variant] = $cells
                    Write-Output "$corpus regex=$regex repeat=$repeat $variant fullMs=$($cells[3])"
                }
                foreach ($index in @(8, 9, 10)) { if ($pair.pipeline[$index] -ne $pair.rg[$index]) { throw "Result mismatch column $index" } }
                $expected = switch ($corpus) { 'corpus-1000' { '1000' }; 'corpus-100000' { '100000' }; 'corpus-large' { '3' } }
                if ($pair.pipeline[8] -ne $expected) { throw 'Incorrect complete result count' }
            }
            $case++
        }
    }
    for ($repeat = 0; $repeat -lt $Repetitions; $repeat++) {
        foreach ($variant in $(if ($repeat % 2 -eq 0) { @('pipeline', 'rg') } else { @('rg', 'pipeline') })) {
            $output = Invoke-Lab @('--cancel', (Join-Path $task 'corpus-100000'), $rg, $variant)
            @{ Type = 'cancellation'; Repeat = $repeat; Variant = $variant; Output = $output } | ConvertTo-Json -Depth 6 -Compress | Add-Content -LiteralPath $raw -Encoding utf8
        }
    }
} finally { foreach ($name in $corpora) { Remove-Corpus $name } }
Write-Output "Raw records: $raw"
