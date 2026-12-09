param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Executable,
    [string]$AppSourceRoot,
    [string]$ConfigFile,
    [string]$PackagesRoot,
    [string]$InstructionSet,
    [switch]$Headless
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../ResolveAppSource.ps1')
$root = (git rev-parse --show-toplevel).Trim()
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory.' }
$null = New-Item -ItemType Directory -Path $output
$work = Join-Path $output 'work'
$null = New-Item -ItemType Directory -Path $work
$manifest = [ordered]@{
    status = 'running'; baseSha = $null; appSource = $null
    probeCommit = (git rev-parse HEAD).Trim(); instructionSet = $InstructionSet
    sdk = (& dotnet --version); os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
    processor = $env:PROCESSOR_IDENTIFIER; logicalProcessors = [Environment]::ProcessorCount
    sources = @(); executableSha256 = $null; executableBytes = $null
    coreExit = $null; headlessExit = $null; cleanupComplete = $false
}
foreach ($name in 'Ideas.csproj','Program.cs','Platform.cs','Run.ps1') {
    $manifest.sources += @{ path = "tools/Performance/Ideas/$name"; sha256 = (Get-FileHash (Join-Path $PSScriptRoot $name)).Hash }
}
try {
    if (-not $Executable) {
        if (-not $AppSourceRoot) { throw 'Pass -AppSourceRoot pointing to the pinned 99cf1dd worktree' }
        $AppSourceRoot = (Resolve-Path -LiteralPath $AppSourceRoot).Path
        $project = Join-Path $PSScriptRoot 'Ideas.csproj'
        $manifest.appSource = Get-AppSourceIdentity $project $AppSourceRoot '99cf1ddbdbfa47b7f17abed308733ca0f5de5c44'
        $manifest.baseSha = $manifest.appSource.revision
        $Executable = Join-Path $work 'publish/RustText.Tests.exe'
        $arguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64',
            "-p:AppSourceRoot=$AppSourceRoot", '-p:UsedAvaloniaProducts=', '-o', (Split-Path -Parent $Executable))
        if ($ConfigFile) { $arguments += @('--configfile', [IO.Path]::GetFullPath($ConfigFile)) }
        if ($PackagesRoot) { $arguments += "-p:RestorePackagesPath=$($PackagesRoot.TrimEnd('/','\'))/" }
        if ($InstructionSet) { $arguments += "-p:IlcInstructionSet=$InstructionSet" }
        & dotnet @arguments *> (Join-Path $output 'build.log')
        if ($LASTEXITCODE) { throw "Native AOT publish failed: $LASTEXITCODE" }
    }
    $Executable = [IO.Path]::GetFullPath($Executable)
    $manifest.executableSha256 = (Get-FileHash -LiteralPath $Executable).Hash
    $manifest.executableBytes = (Get-Item -LiteralPath $Executable).Length
    & $Executable > (Join-Path $output 'core.tsv') 2> (Join-Path $output 'core.stderr')
    $manifest.coreExit = $LASTEXITCODE
    if ($LASTEXITCODE) { throw "Core probe failed: $LASTEXITCODE" }
    if ($Headless) {
        & $Executable --headless (Join-Path $work 'profile') > (Join-Path $output 'headless.tsv') 2> (Join-Path $output 'headless.stderr')
        $manifest.headlessExit = $LASTEXITCODE
        if ($LASTEXITCODE) { throw "Headless probe failed: $LASTEXITCODE" }
    }
    $manifest.status = 'complete'
} catch {
    $manifest.status = 'failed'
    $manifest.error = $_.Exception.Message
    throw
} finally {
    $resolvedWork = [IO.Path]::GetFullPath($work)
    if ($resolvedWork -cne (Join-Path $output 'work') -or -not $resolvedWork.StartsWith($output + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing cleanup outside the task output.'
    }
    if (Test-Path -LiteralPath $resolvedWork) { Remove-Item -LiteralPath $resolvedWork -Recurse -Force }
    $manifest.cleanupComplete = -not (Test-Path -LiteralPath $resolvedWork)
    [IO.File]::WriteAllText((Join-Path $output 'manifest.json'), ($manifest | ConvertTo-Json -Depth 6))
}
