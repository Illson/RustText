param(
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9-]+$')][string]$Series,
    [string]$Executable,
    [switch]$Trace
)
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
if (!$Executable) {
    $folder = if ($Trace) { 'trace-aot' } else { 'plain-aot' }
    $Executable = Join-Path $taskRoot "target/shaping/$folder/RustText.Tests.exe"
}
$Executable = (Resolve-Path -LiteralPath $Executable).Path
$file = [IO.File]::OpenRead($Executable)
$reader = [IO.BinaryReader]::new($file)
try {
    $file.Position = 0x3c; $peOffset = $reader.ReadInt32()
    $file.Position = $peOffset
    if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw 'Expected AMD64 PE.' }
    $file.Position = $peOffset + 24
    if ($reader.ReadUInt16() -ne 0x20b) { throw 'Expected PE32+.' }
    $file.Position = $peOffset + 24 + 112 + 14 * 8
    if ($reader.ReadUInt32() -ne 0 -or $reader.ReadUInt32() -ne 0) { throw 'Managed PE: Native AOT required.' }
} finally { $reader.Dispose(); $file.Dispose() }
$output = Join-Path $taskRoot "docs/performance-runs/data/shaping-wrap-$Series.tsv"
if (Test-Path -LiteralPath $output) { throw "Series already exists: $output" }
[IO.Directory]::CreateDirectory((Split-Path -Parent $output)) | Out-Null
$runRoot = Join-Path $taskRoot "target/shaping/run-$Series"
[IO.Directory]::CreateDirectory($runRoot) | Out-Null
$saved = @{}
foreach ($name in 'APPDATA','LOCALAPPDATA','TEMP','TMP','RUSTTEXT_SHAPING_VERIFY_ONLY','RUSTTEXT_SHAPING_SMOKE') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    foreach ($name in 'APPDATA','LOCALAPPDATA','TEMP','TMP') {
        $directory = Join-Path $runRoot $name
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        [Environment]::SetEnvironmentVariable($name, $directory)
    }
    [Environment]::SetEnvironmentVariable('RUSTTEXT_SHAPING_VERIFY_ONLY', $null)
    [Environment]::SetEnvironmentVariable('RUSTTEXT_SHAPING_SMOKE', $null)
    "manifest`tseries=$Series`tutc=$([DateTime]::UtcNow.ToString('O'))`tsha256=$((Get-FileHash -LiteralPath $Executable).Hash)`tpe=AMD64-native`ttrace=$Trace" | Set-Content -LiteralPath $output -Encoding utf8
    & $Executable (Join-Path $runRoot 'profile') >> $output 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Probe failed with exit $LASTEXITCODE; partial observations preserved: $output" }
    $expectedMode = if ($Trace) { 'enabled=True' } else { 'enabled=False' }
    if (!(Select-String -LiteralPath $output -SimpleMatch $expectedMode -Quiet)) { throw 'Wrong instrumentation mode.' }
    Write-Output "Saved $output"
} finally {
    foreach ($entry in $saved.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
}
