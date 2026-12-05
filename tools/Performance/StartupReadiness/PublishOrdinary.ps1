param(
    [string]$Output = 'target/startup-readiness/ordinary-historical-control',
    [string]$NuGetConfig
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$publish = [IO.Path]::GetFullPath((Join-Path $repo $Output))
if (Test-Path -LiteralPath $publish) { throw "Use a new ordinary publish output: $publish" }
$diagnostic = Join-Path $repo 'target/startup-readiness/diagnostic/rusttext.exe'
$diagnosticHash = if (Test-Path -LiteralPath $diagnostic) { (Get-FileHash -LiteralPath $diagnostic -Algorithm SHA256).Hash }
$appData = Join-Path $repo 'target/startup-readiness/ordinary-build-appdata'
$null = New-Item -ItemType Directory -Force -Path $publish, $appData
$previousAppData = $env:APPDATA
try {
    $env:APPDATA = $appData
    $arguments = @('publish', (Join-Path $repo 'src/RustText/RustText.csproj'), '-c', 'Release', '-r', 'win-x64',
        '-p:RustTextStartupAudit=false', '-p:UsedAvaloniaProducts=',
        '-p:RestorePackagesPath=C:/Users/Invok/.nuget/packages/', '--nologo', '-v:minimal', '-o', $publish)
    if ($NuGetConfig) { $arguments += @('--configfile', $NuGetConfig) } else { $arguments += '--no-restore' }
    & dotnet @arguments 2>&1 | Tee-Object -FilePath (Join-Path $publish 'publish.log')
    if ($LASTEXITCODE -ne 0) { throw "Ordinary Native AOT publish failed: $LASTEXITCODE" }
    if ($diagnosticHash -and (Get-FileHash -LiteralPath $diagnostic -Algorithm SHA256).Hash -cne $diagnosticHash) {
        throw 'Existing diagnostic EXE changed'
    }
    $exe = Join-Path $publish 'rusttext.exe'
    [ordered]@{
        revision = (& git -C $repo rev-parse HEAD); diagnosticEnabled = $false
        publishAot = $true; bytes = (Get-Item -LiteralPath $exe).Length
        sha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
        diagnosticExePreservedSha256 = if ($diagnosticHash) { $diagnosticHash.ToLowerInvariant() } else { $null }
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $publish 'build.json') -Encoding utf8
} finally {
    $env:APPDATA = $previousAppData
}
