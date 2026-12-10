param(
    [Parameter(Mandatory)][string]$BaselineRoot,
    [Parameter(Mandatory)][string]$CandidateRoot
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../ResolveAppSource.ps1')
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$project = Join-Path $PSScriptRoot 'AppMulticaret.csproj'
$revisions = [ordered]@{
    native = '99cf1ddbdbfa47b7f17abed308733ca0f5de5c44'
    'native-candidate' = '74aebff58fc9357bc616de4c3b740fb684bed8bf'
}
$roots = @{ native = (Resolve-Path -LiteralPath $BaselineRoot).Path
    'native-candidate' = (Resolve-Path -LiteralPath $CandidateRoot).Path }

foreach ($name in $revisions.Keys) {
    $output = Join-Path $repo "target/app-multicaret/$name"
    if (Test-Path -LiteralPath $output) { throw "Use a new publish directory: $output" }
    $root = $roots[$name]
    $source = Get-AppSourceIdentity $project $root $revisions[$name]
    Write-Output "$name $($source.revision) $($source.multiCaretBlob) $($source.projectReference)"
    & dotnet publish $project -c Release -r win-x64 "-p:AppSourceRoot=$root" '-p:UsedAvaloniaProducts=' -o $output
    if ($LASTEXITCODE -ne 0) { throw "$name Native AOT publish failed: $LASTEXITCODE" }
    $source.executableSha256 = (Get-FileHash -LiteralPath (Join-Path $output 'RustText.Tests.exe')).Hash
    [IO.File]::WriteAllText((Join-Path $output 'source.json'), ($source | ConvertTo-Json))
}
