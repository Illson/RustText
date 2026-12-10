function Get-AppSourceIdentity([string]$Project, [string]$SourceRoot, [string]$ExpectedRevision) {
    $root = (Resolve-Path -LiteralPath $SourceRoot).Path
    $head = git -C $root rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cne $ExpectedRevision) {
        throw "Expected $ExpectedRevision at $root, found $head"
    }
    $top = git -C $root rev-parse --show-toplevel
    if ($LASTEXITCODE -ne 0 -or [IO.Path]::GetFullPath($top) -ne $root) { throw "Use a Git worktree root: $root" }
    $changes = git -C $root status --porcelain --untracked-files=all -- src/RustText assets
    if ($LASTEXITCODE -ne 0 -or $changes) { throw "Application source is not clean: $root" }

    $references = & dotnet msbuild $Project -nologo -getItem:ProjectReference -p:Configuration=Release `
        -p:RuntimeIdentifier=win-x64 "-p:AppSourceRoot=$root"
    if ($LASTEXITCODE -ne 0) { throw "Cannot evaluate ProjectReference for $Project" }
    $reference = @((($references | Out-String | ConvertFrom-Json).Items.ProjectReference).FullPath)
    if ($reference.Count -ne 1 -or $reference[0] -ne (Join-Path $root 'src\RustText\RustText.csproj')) {
        throw "Unexpected MSBuild ProjectReference for ${Project}: $reference"
    }

    $items = & dotnet msbuild $reference[0] -nologo -getItem:Compile -p:Configuration=Release -p:RuntimeIdentifier=win-x64
    if ($LASTEXITCODE -ne 0) { throw "Cannot evaluate Compile items for $($reference[0])" }
    $relative = 'src/RustText/Editor/MultiCaretEditing.cs'
    $file = Join-Path $root ($relative.Replace('/', '\'))
    $compiled = ($items | Out-String | ConvertFrom-Json).Items.Compile | Where-Object FullPath -EQ $file
    if (!$compiled) { throw "MSBuild does not compile $file" }
    $blob = git -C $root hash-object --path=$relative -- $file
    if ($LASTEXITCODE -ne 0) { throw "Cannot hash $file" }
    $expectedBlob = git -C $root rev-parse "${head}:$relative"
    if ($LASTEXITCODE -ne 0 -or $blob -cne $expectedBlob) { throw "Source blob differs from $head`: $file" }
    [ordered]@{ revision = $head; projectReference = $reference[0]; compileItem = $file; multiCaretBlob = $blob }
}
