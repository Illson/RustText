param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [int[]]$SizesMiB = @(1,8,40),
    [int]$Pairs = 6
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory.' }
if ($Pairs -lt 6) { throw 'At least six pairs are required.' }
if (@($SizesMiB | Where-Object { $_ -lt 1 -or $_ -gt 40 }).Count) { throw 'Sizes must be 1..40 MiB.' }
$exe = (Resolve-Path -LiteralPath $Executable).Path
$null = New-Item -ItemType Directory -Path $output
$work = Join-Path $output 'work'
$null = New-Item -ItemType Directory -Path $work
$results = [Collections.Generic.List[object]]::new()
$manifest = [ordered]@{
    status='running'; cleanupComplete=$false
    sourceCommit=(& git -c "safe.directory=$($root.Replace('\','/'))" -C $root rev-parse HEAD)
    executableSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    sourceSha256=(Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'FileExperiments.cs') -Algorithm SHA256).Hash
    os=[Runtime.InteropServices.RuntimeInformation]::OSDescription
    processor=$env:PROCESSOR_IDENTIFIER; logicalProcessors=[Environment]::ProcessorCount
    fixtures=@(); observations=@()
}
try {
    $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($exe))
    try {
        if ($reader.PEHeaders.CorHeader -or $reader.PEHeaders.CoffHeader.Machine -ne 'Amd64') { throw 'Native AOT Windows x64 EXE required.' }
    } finally { $reader.Dispose() }
    foreach ($size in $SizesMiB) {
        $path = Join-Path $work "fixture-$size.txt"
        $line = 'a id=123 status=INFO abcdefghijklmnopqrstuvwxyz 0123456789'.PadRight(127,'x') + "`n"
        $block = [Text.Encoding]::ASCII.GetBytes($line * 8192)
        $stream = [IO.File]::Open($path,[IO.FileMode]::CreateNew)
        try { for($i=0;$i -lt $size;$i++) { $stream.Write($block,0,$block.Length) } } finally { $stream.Dispose() }
        $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        $changed = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
        $input = [IO.File]::OpenRead($path)
        try {
            $input.Position=1; $changed.AppendData([byte[]]@(98))
            while(($read=$input.Read($block,0,$block.Length)) -gt 0) { $changed.AppendData($block,0,$read) }
            $saveHash=[Convert]::ToHexString($changed.GetHashAndReset())
        } finally { $input.Dispose(); $changed.Dispose() }
        $manifest.fixtures += [ordered]@{sizeMiB=$size;bytes=(Get-Item -LiteralPath $path).Length;sha256=$hash;saveSha256=$saveHash}
        foreach($operation in 'open','save') {
            for($pair=1;$pair -le $Pairs;$pair++) {
                $order = if($pair%2){@('baseline','candidate')}else{@('candidate','baseline')}
                for($position=0;$position -lt 2;$position++) {
                    $variant=$order[$position]
                    $label="$size-$operation-$pair-$variant"
                    $stdout=Join-Path $output "$label.stdout"
                    $stderr=Join-Path $output "$label.stderr"
                    $destination=Join-Path $work "$label.txt"
                    & $exe --io-one $path $destination $variant $operation > $stdout 2> $stderr
                    if($LASTEXITCODE) { throw "Child failed ($label): $LASTEXITCODE" }
                    $lines=@(Get-Content -LiteralPath $stdout | Where-Object { $_.StartsWith("io-result`t") })
                    if($lines.Count -ne 1) { throw "Missing result: $label" }
                    $fields=$lines[0].Split("`t")
                    $expected=if($operation -eq 'save'){$saveHash}else{$hash}
                    if($fields.Count -ne 9 -or $fields[8] -ne $expected -or [long]$fields[7] -ne $size*1024*1024) {
                        throw "Wrong bytes/length: $label"
                    }
                    $results.Add([ordered]@{
                        sizeMiB=$size;operation=$operation;variant=$variant;pair=$pair;order=$position+1
                        milliseconds=[double]::Parse($fields[3],[Globalization.CultureInfo]::InvariantCulture)
                        allocatedBytes=[long]$fields[4];privateBytes=[long]$fields[5];peakWorkingSet=[long]$fields[6]
                        length=[long]$fields[7];sha256=$fields[8]
                    })
                }
                Write-Output "Verified $size MiB $operation pair $pair"
            }
        }
    }
    $manifest.status='complete'
} catch {
    $manifest.status='failed';$manifest.error=$_.Exception.Message
    throw
} finally {
    $manifest.observations=$results.ToArray()
    $resolved=[IO.Path]::GetFullPath($work)
    if($resolved -cne (Join-Path $output 'work') -or -not $resolved.StartsWith($output+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing cleanup outside the run.'
    }
    if(Test-Path -LiteralPath $resolved) {
        if((Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse point at cleanup root.' }
        if(Get-ChildItem -LiteralPath $resolved -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1) { throw 'Nested cleanup reparse point.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
    $manifest.cleanupComplete=-not(Test-Path -LiteralPath $resolved)
    $manifest|ConvertTo-Json -Depth 8|Set-Content -LiteralPath (Join-Path $output 'raw.json') -Encoding utf8NoBOM
}
