param(
    [string]$OutputDirectory = 'target/validation/native-libs',
    [string]$TargetDirectory = 'target/validation/rust-build',
    [switch]$Offline
)
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$target = [IO.Path]::GetFullPath($TargetDirectory)
$null = New-Item -ItemType Directory -Path $output,$target -Force
$arguments = @('build','--release','--locked','--manifest-path',(Join-Path $PSScriptRoot 'RustNative/Cargo.toml'),'--target-dir',$target)
if ($Offline) { $arguments += '--offline' }
& cargo @arguments
if ($LASTEXITCODE) { throw "Rust reference shim build failed: $LASTEXITCODE" }
Copy-Item -LiteralPath (Join-Path $target 'release/rusttext_ideas_native.dll') -Destination $output
Get-FileHash -LiteralPath (Join-Path $output 'rusttext_ideas_native.dll') -Algorithm SHA256
