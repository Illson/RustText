param([string]$Revision = '74aebff58fc9357bc616de4c3b740fb684bed8bf')
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$target = Join-Path $repo 'target/multicaret-candidate-source'
if (Test-Path -LiteralPath $target) { throw "Use a fresh target: $target" }
$archive = Join-Path $repo 'target/multicaret-candidate-source.zip'
git -C $repo archive --format=zip --output=$archive $Revision src/RustText assets
if ($LASTEXITCODE -ne 0) { throw 'git archive failed' }
Expand-Archive -LiteralPath $archive -DestinationPath $target
Remove-Item -LiteralPath $archive
Write-Output "Normalization candidate $Revision prepared in $target"
