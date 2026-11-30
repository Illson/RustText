[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$IncludeChecksum
)

$ErrorActionPreference = 'Stop'
$exe = Get-Item -LiteralPath $Executable -Force
if ($exe.PSIsContainer -or $exe.Name -ine 'rusttext.exe' -or $exe.Length -le 0 -or $exe.Length -gt 256MB -or
    ($exe.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Provide a regular rusttext.exe no larger than 256 MiB.'
}
$reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($exe.FullName))
try {
    if ($reader.PEHeaders.CoffHeader.Machine -ne 'Amd64' -or $reader.PEHeaders.PEHeader.Magic -ne 'PE32Plus' -or
        $reader.PEHeaders.CorHeader) {
        throw 'The package requires a native Windows x64 rusttext.exe.'
    }
} finally {
    $reader.Dispose()
}

$output = [IO.Path]::TrimEndingDirectorySeparator(
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
)
if (Test-Path -LiteralPath $output) {
    throw "Use a new output directory: $output"
}
$parent = [IO.Path]::GetDirectoryName($output)
[void][IO.Directory]::CreateDirectory($parent)
$stage = Join-Path $parent ('.rusttext-package-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $stage
$archiveName = 'RustText.NET-win-x64.zip'

try {
    $primary = Join-Path $stage $archiveName
    $archive = [IO.Compression.ZipFile]::Open($primary, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $entry = $archive.CreateEntry('rusttext.exe', [IO.Compression.CompressionLevel]::SmallestSize)
        $entry.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $source = [IO.File]::OpenRead($exe.FullName)
        try {
            $destination = $entry.Open()
            try { $source.CopyTo($destination) } finally { $destination.Dispose() }
        } finally {
            $source.Dispose()
        }
    } finally {
        $archive.Dispose()
    }
    if ((Get-Item -LiteralPath $primary).Length -gt 128MB) {
        throw 'The ZIP exceeds the 128 MiB update limit.'
    }

    if ($IncludeChecksum) {
        $hash = (Get-FileHash -LiteralPath $primary -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $archiveName" | Set-Content -LiteralPath (Join-Path $stage "$archiveName.sha256") -Encoding ascii
    }
    [IO.Directory]::Move($stage, $output)
} finally {
    if (Test-Path -LiteralPath $stage) {
        if ((Get-Item -LiteralPath $stage -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "The staging directory is a reparse point: $stage"
        }
        foreach ($file in $archiveName, "$archiveName.sha256") {
            $path = Join-Path $stage $file
            if (Test-Path -LiteralPath $path -PathType Leaf) {
                Remove-Item -LiteralPath $path -Force
            }
        }
        [IO.Directory]::Delete($stage)
    }
}

Get-ChildItem -LiteralPath $output -File | Select-Object FullName, Length
