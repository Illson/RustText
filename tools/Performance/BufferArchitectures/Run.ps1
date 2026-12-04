param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('core','process','arena','retention')][string]$Mode = 'core',
    [string]$Sizes = '1,40',
    [int]$Pairs = 6,
    [int]$Repeats = 2
)
$ErrorActionPreference = 'Stop'
$exe = [IO.Path]::GetFullPath($Executable)
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory.' }
$reader = [IO.BinaryReader]::new([IO.File]::OpenRead($exe))
try {
    $reader.BaseStream.Position=0x3c; $pe=$reader.ReadInt32()
    $reader.BaseStream.Position=$pe+4; $machine=$reader.ReadUInt16()
    $reader.BaseStream.Position=$pe+24; $magic=$reader.ReadUInt16()
    $reader.BaseStream.Position=$pe+24+112+14*8; $clr=$reader.ReadUInt32()
    if ($machine -ne 0x8664 -or $magic -ne 0x20b -or $clr -ne 0) { throw 'Expected genuine Native AOT PE32+ x64 with no CLR directory.' }
} finally { $reader.Dispose() }
$null = New-Item -ItemType Directory -Path $output
$manifest = [ordered]@{
    status='running'; mode=$Mode; sizesMiB=$Sizes; pairs=$Pairs; repeats=$Repeats
    baseSha='99cf1ddbdbfa47b7f17abed308733ca0f5de5c44'; dependencySha='6c304f3a10b5ee5bd6f157b92b97f970a57030b9'
    probeCommit=(git rev-parse HEAD).Trim(); executableSha256=(Get-FileHash -LiteralPath $exe).Hash
    executableBytes=(Get-Item -LiteralPath $exe).Length; nativeAotPeVerified=$true
    os=[Runtime.InteropServices.RuntimeInformation]::OSDescription; processor=$env:PROCESSOR_IDENTIFIER
    logicalProcessors=[Environment]::ProcessorCount; sdk=(& dotnet --version); sources=@()
    startedUtc=[DateTime]::UtcNow.ToString('o'); endedUtc=$null
}
foreach ($source in Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Extension -In '.cs','.csproj','.ps1') {
    $manifest.sources += @{path="tools/Performance/BufferArchitectures/$($source.Name)";sha256=(Get-FileHash -LiteralPath $source.FullName).Hash}
}
try {
    for ($repeat=1;$repeat -le $Repeats;$repeat++) {
        $log=Join-Path $output "$Mode-$repeat.tsv"
        $errors=Join-Path $output "$Mode-$repeat.stderr"
        if ($Mode -eq 'core' -or $Mode -eq 'arena') {
            $command=if($Mode -eq 'core'){'run'}else{'arena'}
            & $exe $command $Sizes $Pairs > $log 2> $errors
            if($LASTEXITCODE){throw "$Mode failed: $LASTEXITCODE"}
        } elseif ($Mode -eq 'process') {
            "process-pair`trepeat`tpair`tcandidate`torder`tsample" | Set-Content -LiteralPath $log -Encoding utf8NoBOM
            foreach ($size in $Sizes.Split(',')) { foreach($distribution in 'lines','single') { foreach($adapt in 'plain','adapt') { foreach($candidate in 'sum','piece','utf8') {
                for($pair=1;$pair -le $Pairs;$pair++) {
                    $order=if($pair%2){@('rope',$candidate)}else{@($candidate,'rope')}
                    for($position=0;$position -lt 2;$position++) {
                        $arguments=@('one-open',$order[$position],$size,$distribution)
                        if($adapt -eq 'adapt'){$arguments+='adapt'}
                        $rows=& $exe @arguments 2>> $errors
                        if($LASTEXITCODE){throw "isolated process failed: $LASTEXITCODE"}
                        foreach($row in $rows){"process-pair`t$repeat`t$pair`t$candidate`t$($position+1)`t$row" | Add-Content -LiteralPath $log -Encoding utf8NoBOM}
                    }
                }
            } } } }
        } else {
            foreach($size in $Sizes.Split(',')){foreach($variant in 'rope','sum','piece','utf8'){foreach($kind in 'repeated','unique'){
                & $exe retention $variant $size $kind >> $log 2>> $errors
                if($LASTEXITCODE){throw "retention failed: $LASTEXITCODE"}
            }}}
        }
    }
    $manifest.status='complete'
} catch { $manifest.status='failed';$manifest.error=$_.Exception.Message;throw }
finally {
    $manifest.endedUtc=[DateTime]::UtcNow.ToString('o')
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'manifest.json') -Encoding utf8NoBOM
}
