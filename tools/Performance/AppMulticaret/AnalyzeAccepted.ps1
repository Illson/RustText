param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture
function Stats($Values) {
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    $middle = [int][Math]::Floor($n / 2)
    $median = if ($n % 2) { $sorted[$middle] } else { ($sorted[$middle-1] + $sorted[$middle]) / 2 }
    [ordered]@{ N=$n; Median=$median; P95=$sorted[[Math]::Ceiling(0.95*$n)-1]; Min=$sorted[0]; Max=$sorted[$n-1] }
}
$rows = @(foreach ($line in [IO.File]::ReadLines((Join-Path $Directory 'commands.tsv'))) {
    $c = $line.Split("`t")
    if ($c.Count -lt 18 -or $c[3] -ne 'command' -or $c[4] -notmatch '^\d+$') { continue }
    [pscustomobject]@{ Variant=$c[0]; Series=[int]$c[1]; Process=[int]$c[2]; K=[int]$c[4]; Command=$c[5]; Repetition=[int]$c[6];
        InputCallMs=[double]::Parse($c[7],$culture); ManagedBytes=[long]$c[8]; HeadlessUpdateRenderMs=[double]::Parse($c[9],$culture);
        DocumentChanged=[int]$c[10]; TextChanged=[int]$c[11]; UpdateStarted=[int]$c[12]; UpdateFinished=[int]$c[13];
        VisualLinesChanged=[int]$c[14]; ColorizedLines=[int]$c[15]; SelectionChanged=[int]$c[16]; CaretChanged=[int]$c[17] }
})
$summaries = @(foreach ($k in 1,10,100,1000,10000) {
    foreach ($command in 'left','shift-right','insert','delete','backspace','paste-lines','undo','redo') {
        foreach ($variant in 'baseline','candidate') {
            $group = @($rows | Where-Object { $_.K -eq $k -and $_.Command -eq $command -and $_.Variant -eq $variant })
            if (!$group.Count) { throw "Missing $variant K=$k $command" }
            [ordered]@{ Variant=$variant; K=$k; Command=$command; InputCallMs=(Stats $group.InputCallMs);
                ManagedBytes=(Stats $group.ManagedBytes); HeadlessUpdateRenderMs=(Stats $group.HeadlessUpdateRenderMs);
                Series=@(foreach ($s in ($group.Series | Sort-Object -Unique)) {
                    $sg=@($group | Where-Object { $_.Series -eq $s }); [ordered]@{ Series=$s; InputCallMs=(Stats $sg.InputCallMs);
                        ManagedBytes=(Stats $sg.ManagedBytes); HeadlessUpdateRenderMs=(Stats $sg.HeadlessUpdateRenderMs) }
                }) }
        }
    }
})
$summaries | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Directory 'summary.json') -Encoding utf8
$table = [System.Collections.Generic.List[string]]::new()
$table.Add('| K | Command | Baseline input median/p95 ms | Candidate input median/p95 ms | Baseline/candidate managed KiB | Baseline/candidate following CPU update/render median ms |')
$table.Add('|---:|---|---:|---:|---:|---:|')
foreach ($k in 1,10,100,1000,10000) {
    foreach ($command in 'left','shift-right','insert','delete','backspace','paste-lines','undo','redo') {
        $b = $summaries | Where-Object { $_.K -eq $k -and $_.Command -eq $command -and $_.Variant -eq 'baseline' }
        $c = $summaries | Where-Object { $_.K -eq $k -and $_.Command -eq $command -and $_.Variant -eq 'candidate' }
        $table.Add([string]::Format($culture,'| {0} | {1} | {2:F3}/{3:F3} | {4:F3}/{5:F3} | {6:F1}/{7:F1} | {8:F3}/{9:F3} |',
            $k,$command,$b.InputCallMs.Median,$b.InputCallMs.P95,$c.InputCallMs.Median,$c.InputCallMs.P95,
            $b.ManagedBytes.Median/1024,$c.ManagedBytes.Median/1024,$b.HeadlessUpdateRenderMs.Median,$c.HeadlessUpdateRenderMs.Median))
    }
}
$table | Set-Content -LiteralPath (Join-Path $Directory 'summary.md') -Encoding utf8
Write-Output "Analyzed $($rows.Count) command observations; descriptive median, nearest-rank p95, no significance claim"
