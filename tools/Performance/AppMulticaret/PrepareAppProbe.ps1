param([string]$Revision = '99cf1ddbdbfa47b7f17abed308733ca0f5de5c44')
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$target = Join-Path $repo 'target/app-probe-source'
if (Test-Path -LiteralPath $target) { throw "Use a fresh target: $target" }
$archive = Join-Path $repo 'target/app-probe-source.zip'
git -C $repo archive --format=zip --output=$archive $Revision src/RustText assets
if ($LASTEXITCODE -ne 0) { throw 'git archive failed' }
Expand-Archive -LiteralPath $archive -DestinationPath $target
Remove-Item -LiteralPath $archive
$manifest = [System.Collections.Generic.List[string]]::new()
function Replace-One([string]$Relative, [string]$Before, [string]$After) {
    $path = Join-Path $target $Relative
    $content = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    $count = ([regex]::Matches($content, [regex]::Escape($Before))).Count
    if ($count -ne 1) { throw "$Relative replacement expected one match, got $count" }
    $manifest.Add("$Relative`t$((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)")
    [IO.File]::WriteAllText($path, $content.Replace($Before,$After))
}
function Hook([string]$Relative,[string]$Signature,[string]$Label) {
    $before = "$Signature`n    {"
    Replace-One $Relative $before "$before`n        RustText.Demo.AppProbeCounters.Hit(`"$Label`");"
}
Hook 'src/RustText/MainWindow.Documents.cs' '    private void ScheduleJsonValidation(WorkTab tab, Task<string?>? sharedTextTask = null)' 'json-schedule'
Hook 'src/RustText/MainWindow.Search.cs' '    private void ScheduleSearch()' 'search-schedule'
Hook 'src/RustText/Editor/JsonFolding.cs' '    public Task<string?>? Schedule(string? path)' 'folding-schedule'
Replace-One 'src/RustText/Editor/JsonFolding.cs' '        await Task.Delay(200, token);' "        await Task.Delay(200, token);`n        RustText.Demo.AppProbeCounters.Hit(`"folding-read`");"
Replace-One 'src/RustText/Editor/JsonFolding.cs' '    private CancellationTokenSource? _pending;' "    private CancellationTokenSource? _pending;`n    internal bool LabPending => _pending is not null;"
Hook 'src/RustText/Editor/JsonFoldRanges.cs' '    public static List<NewFolding> Create(string text, CancellationToken cancellationToken)' 'folding-core'
Hook 'src/RustText/Editor/TextOperations.cs' '    public static JsonProblem? ValidateJson(string text, string? path, CancellationToken cancellationToken = default)' 'json-core'
Hook 'src/RustText/Editor/TextOperations.cs' "    public static SearchSummary Find(string text, TextMatcher matcher, int resultLimit, CancellationToken cancellationToken,`n        int caretLimit = 0, int minimapLineCount = 0)" 'search-core'
Hook 'src/RustText/Editor/JsonColorizer.cs' '    protected override void ColorizeLine(DocumentLine line)' 'colorize-line'
Hook 'src/RustText/Editor/EditorDecorations.cs' '    private void OnTextChanged(object? sender, EventArgs e)' 'minimap-text'
Hook 'src/RustText/Editor/EditorCaret.cs' '    private void Schedule(double wait)' 'caret-schedule'
Replace-One 'src/RustText/Editor/EditorCaret.cs' "            _timer.Tick += (_, _) =>`n            {" "            _timer.Tick += (_, _) =>`n            {`n                RustText.Demo.AppProbeCounters.Hit(`"caret-tick`");"
Hook 'src/RustText/MainWindow.Home.cs' "    private static Control HistoryRow(string name, string? path, TextBlock meta, Task<long?> size,`n        Action open, string removeLabel, Action remove)" 'history-row'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ProbeHooks.cs.txt') -Destination (Join-Path $target 'src/RustText/AppProbeHooks.cs')
[IO.File]::WriteAllLines((Join-Path $target 'instrumented-files.tsv'), $manifest)
Write-Output "Probe source $Revision prepared in $target"
