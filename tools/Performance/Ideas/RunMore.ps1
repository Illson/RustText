param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$HardwareExecutable,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory.' }
$null = New-Item -ItemType Directory -Path $output
$exe = (Resolve-Path -LiteralPath $Executable).Path
$hardware = (Resolve-Path -LiteralPath $HardwareExecutable).Path
foreach ($path in @($exe,$hardware)) {
    $reader = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($path))
    try {
        if ($reader.PEHeaders.CorHeader -or $reader.PEHeaders.CoffHeader.Machine -ne 'Amd64') {
            throw "Native AOT Windows x64 EXE required: $path"
        }
    } finally { $reader.Dispose() }
}
$manifest = [ordered]@{
    status='running'; startedUtc=[DateTime]::UtcNow.ToString('O')
    os=[Runtime.InteropServices.RuntimeInformation]::OSDescription
    processor=$env:PROCESSOR_IDENTIFIER; logicalProcessors=[Environment]::ProcessorCount
    portableExeSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    hardwareExeSha256=(Get-FileHash -LiteralPath $hardware -Algorithm SHA256).Hash
    nativeDllSha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path $exe) 'rusttext_ideas_native.dll') -Algorithm SHA256).Hash
    sources=@(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Extension -in '.cs','.ps1' | ForEach-Object {
        [ordered]@{file=$_.Name;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}
    })
    rustSources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'RustNative') -File | ForEach-Object {
        [ordered]@{file=$_.Name;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}
    })
    observations=@()
}
try {
    for ($series=1;$series -le 2;$series++) {
        foreach ($mode in 'snapshot-search','fuzzy','json-control','simd-boundaries') {
            $binary=if($mode -eq 'simd-boundaries'){$hardware}else{$exe}
            $stdout=Join-Path $output "$mode-$series.tsv"
            $stderr=Join-Path $output "$mode-$series.stderr"
            & $binary "--$mode" > $stdout 2> $stderr
            if ($LASTEXITCODE) { throw "$mode series $series failed: $LASTEXITCODE" }
            $manifest.observations += [ordered]@{mode=$mode;series=$series;sha256=(Get-FileHash -LiteralPath $stdout -Algorithm SHA256).Hash}
            Write-Output "Completed $mode series $series"
        }
        & (Join-Path $PSScriptRoot 'RunIo.ps1') -Executable $exe -OutputDirectory (Join-Path $output "io-$series")
        if (-not $?) { throw "I/O series $series failed." }
    }
    $manifest.status='complete'
} catch {
    $manifest.status='failed';$manifest.error=$_.Exception.Message
    throw
} finally {
    $manifest.finishedUtc=[DateTime]::UtcNow.ToString('O')
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'manifest.json') -Encoding utf8NoBOM
}
