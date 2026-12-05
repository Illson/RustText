param(
    [string]$SourceRoot = 'target/validation/native-src',
    [string]$OutputDirectory = 'target/validation/native-libs',
    [switch]$Fetch
)
$ErrorActionPreference = 'Stop'
$source = [IO.Path]::GetFullPath($SourceRoot)
$output = [IO.Path]::GetFullPath($OutputDirectory)
$null = New-Item -ItemType Directory -Path $source,$output -Force
$inputs = Get-Content (Join-Path $PSScriptRoot 'NativeSources.json') -Raw | ConvertFrom-Json
foreach ($inputFile in $inputs) {
    $target = [IO.Path]::GetFullPath((Join-Path $source $inputFile.local))
    if (-not $target.StartsWith($source + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Native input escaped source directory.'
    }
    if (-not (Test-Path -LiteralPath $target)) {
        if (-not $Fetch) { throw "Missing pinned source: $target. Use -Fetch on a network-enabled machine." }
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
        Invoke-WebRequest -Uri "https://raw.githubusercontent.com/$($inputFile.repo)/$($inputFile.ref)/$($inputFile.path)" -OutFile $target
    }
    $bytes = [IO.File]::ReadAllBytes($target)
    $prefix = [Text.Encoding]::UTF8.GetBytes("blob $($bytes.Length)`0")
    $actual = [Convert]::ToHexString([Security.Cryptography.SHA1]::HashData([byte[]]($prefix + $bytes))).ToLowerInvariant()
    if ($actual -ne $inputFile.gitBlob) { throw "Pinned source differs: $target ($actual)" }
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $installation) { throw 'Visual C++ x64 toolchain is required.' }
$vcvars = Join-Path $installation 'VC/Auxiliary/Build/vcvars64.bat'
$exports = [IO.File]::ReadAllText((Join-Path $source 'tree-sitter/lib/src/tree_sitter.def'))
$exports += "`ntree_sitter_json`nlab_allocator_init`nlab_live_bytes`nlab_peak_bytes`nlab_allocations`nlab_peak_reset`nlab_release`nlab_tree_digest`n"
$def = Join-Path $output 'rusttext-lab-native.def'
[IO.File]::WriteAllText($def, $exports, [Text.UTF8Encoding]::new($false))
$core = Join-Path $source 'tree-sitter/lib/src/lib.c'
$grammar = Join-Path $source 'tree-sitter-json/src/parser.c'
$shim = Join-Path $PSScriptRoot 'TreeSitterLab.c'
$include = Join-Path $source 'tree-sitter/lib/include'
$grammarInclude = Join-Path $source 'tree-sitter-json/src'
$dll = Join-Path $output 'rusttext-lab-native.dll'
Push-Location $output
try {
    & cmd.exe /d /s /c "`"$vcvars`" >nul && cl /nologo /O2 /std:c11 /LD /I`"$include`" /I`"$grammarInclude`" `"$core`" `"$grammar`" `"$shim`" /link /DEF:`"$def`" /OUT:`"$dll`" /MACHINE:X64"
    if ($LASTEXITCODE) { throw "Native build failed: $LASTEXITCODE" }
} finally { Pop-Location }
Get-FileHash -LiteralPath $dll -Algorithm SHA256
