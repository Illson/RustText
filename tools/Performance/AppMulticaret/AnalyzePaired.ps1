param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture
$source = Join-Path $Directory 'commands.tsv'
$baseline = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$candidate = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($line in [IO.File]::ReadLines($source)) {
    $c = $line.Split("`t")
    if ($c.Count -lt 18 -or $c[3] -ne 'command' -or $c[4] -notmatch '^\d+$') { continue }
    if ($c[6] -ne '1') { throw 'Paired analysis requires one measured observation per process/key; aggregate extra repetitions within each process first.' }
    $key = "$($c[1])/$($c[2])/$($c[4])/$($c[5])"
    $row = [pscustomobject]@{ Series=[int]$c[1]; Process=[int]$c[2]; K=[int]$c[4]; Command=$c[5];
        InputMs=[double]::Parse($c[7],$culture); RenderMs=[double]::Parse($c[9],$culture) }
    if ($row.InputMs -le 0 -or $row.RenderMs -le 0 -or -not [double]::IsFinite($row.InputMs) -or -not [double]::IsFinite($row.RenderMs)) {
        throw "Nonpositive/nonfinite duration: $key"
    }
    $index = $baseline
    if ($c[0] -eq 'candidate') { $index = $candidate }
    elseif ($c[0] -ne 'baseline') { throw "Unknown variant $($c[0])" }
    if (!$index.TryAdd($key,$row)) { throw "Duplicate variant observation: $($c[0])/$key" }
}
if (!$baseline.Count -or $baseline.Count -ne $candidate.Count) { throw 'Missing observations/variant count mismatch' }
$pairs = [Collections.Generic.List[object]]::new()
$groups = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($entry in $baseline.GetEnumerator()) {
    $b = $entry.Value; $c = $null
    if (!$candidate.TryGetValue($entry.Key,[ref]$c)) { throw "Unpaired observation $($entry.Key)" }
    $pair = [pscustomobject]@{ Series=$b.Series; Process=$b.Process; K=$b.K; Command=$b.Command;
        BaselineInputMs=$b.InputMs; CandidateInputMs=$c.InputMs; InputRatio=$c.InputMs/$b.InputMs;
        BaselineRenderMs=$b.RenderMs; CandidateRenderMs=$c.RenderMs; RenderRatio=$c.RenderMs/$b.RenderMs }
    $pairs.Add($pair)
    $groupKey = "$($b.Series)/$($b.K)/$($b.Command)"
    if (!$groups.ContainsKey($groupKey)) { $groups.Add($groupKey,[Collections.Generic.List[object]]::new()) }
    $groups[$groupKey].Add($pair)
}
function RatioStats([double[]]$Values) {
    [Array]::Sort($Values)
    $n=$Values.Length; $middle=[int][Math]::Floor($n/2)
    $median=if($n%2){$Values[$middle]}else{($Values[$middle-1]+$Values[$middle])/2}
    [ordered]@{N=$n;Median=$median;Min=$Values[0];Max=$Values[$n-1]}
}
$summaries = @(foreach ($group in $groups.Values) {
    [pscustomobject]@{ Series=$group[0].Series; K=$group[0].K; Command=$group[0].Command;
        InputCandidateOverBaseline=(RatioStats $group.InputRatio);
        FollowingCpuUpdateRenderCandidateOverBaseline=(RatioStats $group.RenderRatio) }
}) | Sort-Object Series,K,Command
[ordered]@{ Source='commands.tsv'; SourceSha256=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash;
    Key=@('Series','Process','K','Command'); PairCount=$pairs.Count; Ratio='candidate / baseline; below 1 means shorter duration';
    IndependentUnit='one measured observation per EXE process; no pooled in-process repetitions';
    Summaries=$summaries } | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath (Join-Path $Directory 'paired-summary.json') -Encoding utf8
$raw=[Collections.Generic.List[string]]::new()
$raw.Add("Series`tProcess`tK`tCommand`tBaselineInputMs`tCandidateInputMs`tInputRatio`tBaselineRenderMs`tCandidateRenderMs`tRenderRatio")
foreach ($p in ($pairs | Sort-Object Series,Process,K,Command)) {
    $raw.Add([string]::Join("`t",@($p.Series,$p.Process,$p.K,$p.Command,
        $p.BaselineInputMs.ToString('R',$culture),$p.CandidateInputMs.ToString('R',$culture),$p.InputRatio.ToString('R',$culture),
        $p.BaselineRenderMs.ToString('R',$culture),$p.CandidateRenderMs.ToString('R',$culture),$p.RenderRatio.ToString('R',$culture))))
}
$raw | Set-Content -LiteralPath (Join-Path $Directory 'paired-ratios.tsv') -Encoding utf8
$table=[Collections.Generic.List[string]]::new()
$table.Add('| Series | K | Command | Pairs | Input candidate/baseline median [min,max] | Following CPU update/render candidate/baseline median [min,max] |')
$table.Add('|---:|---:|---|---:|---:|---:|')
foreach ($s in $summaries) {
    $i=$s.InputCandidateOverBaseline; $r=$s.FollowingCpuUpdateRenderCandidateOverBaseline
    $table.Add([string]::Format($culture,'| {0} | {1} | {2} | {3} | {4:F4} [{5:F4},{6:F4}] | {7:F4} [{8:F4},{9:F4}] |',
        $s.Series,$s.K,$s.Command,$i.N,$i.Median,$i.Min,$i.Max,$r.Median,$r.Min,$r.Max))
}
$table | Set-Content -LiteralPath (Join-Path $Directory 'paired-summary.md') -Encoding utf8
Write-Output "Paired $($pairs.Count) observations by Series/Process/K/Command; $($summaries.Count) series groups; median/min/max only, no significance claim"
