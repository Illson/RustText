# Shaping/wrap laboratory

Isolated component and actual AvaloniaEdit baseline; no application behavior changes.
`Measure.ps1` only runs prepared binaries. Do not run it concurrently with builds,
tests or other measurements. An ordinary Native AOT build supplies timing evidence;
the separate instrumented build supplies diagnostic counts only.

From the repository root (PowerShell), with the installed .NET 11 SDK and packages:

```powershell
$packages = Join-Path $env:USERPROFILE '.nuget/packages'
$probe = 'tools/Performance/ShapingWrapProbe/ShapingWrapProbe.csproj'
dotnet restore $probe -r win-x64 -p:Configuration=Release -p:PublishAot=true -p:SelfContained=true
dotnet publish $probe -c Release -r win-x64 --no-restore -p:SelfContained=true `
    "-p:NuGetPackageRoot=$packages/" -o target/shaping/plain-aot
$env:RUSTTEXT_SHAPING_VERIFY_ONLY = '1'
& ./target/shaping/plain-aot/RustText.Tests.exe ./target/shaping/verify-profile
Remove-Item Env:RUSTTEXT_SHAPING_VERIFY_ONLY
./tools/Performance/ShapingWrapProbe/Measure.ps1 -Series a
./tools/Performance/ShapingWrapProbe/Measure.ps1 -Series b
```

Restoration must use Release and AOT properties; Debug assets do not import the
Native AOT compiler. The measurement script validates an AMD64 PE with no CLR header.
For an offline run pass a NuGet config with cleared sources and the existing package
cache as `NuGetPackageRoot` with a trailing slash, as recorded in the report.

`ITextShaperImpl` is marked `NotClientImplementable`. Therefore the diagnostic build
instruments a **new local copy** of Avalonia.Base.dll, immediately before the real
`TextShaper.ShapeText(ReadOnlyMemory<char>, ...)` implementation is called. It never
modifies the global package cache. The injected counter is single-threaded and is
only valid for these UI-thread scenarios. It counts actual calls and UTF-16 input
length, not glyph count, source reads, frames or GPU work.

```powershell
$instrument = 'tools/Performance/ShapingWrapProbe/Instrument/Instrument.csproj'
$cecil = Join-Path $packages 'microsoft.net.illink.tasks/10.0.11/tools/net/Mono.Cecil.dll'
dotnet build $instrument -c Release "-p:CecilPath=$cecil"
$scratchBase = [IO.Path]::GetFullPath('target/shaping/instrumented/Avalonia.Base.dll')
dotnet tools/Performance/ShapingWrapProbe/Instrument/bin/Release/net11.0/Instrument.dll `
    (Join-Path $packages 'avalonia/12.1.6/lib/net10.0/Avalonia.Base.dll') $scratchBase
dotnet publish $probe -c Release -r win-x64 --no-restore -p:SelfContained=true `
    "-p:NuGetPackageRoot=$packages/" "-p:InstrumentedAvaloniaBase=$scratchBase" -o target/shaping/trace-aot
./tools/Performance/ShapingWrapProbe/Measure.ps1 -Series trace -Trace
```

The instrumenter refuses to replace an existing output. Publish sequentially because
the plain and diagnostic builds share project intermediates. The generated type is
referenced only when `InstrumentedAvaloniaBase` is set; the shared Ideas source
otherwise reports counter values as `-1` (unavailable).

Output records (tab separated):

- `shaping-result`: fixture, variant, pair, order, width, milliseconds, current-thread
  managed allocation bytes, shaper calls, shaped UTF-16 units, source reads, line count.
- `editor-baseline`: fixture, operation, milliseconds, current-thread managed allocation
  bytes, shaper calls, shaped UTF-16 units, VisualLinesChanged events, visible logical
  VisualLine count, sampled private bytes, cumulative process peak working set.
- `incremental-prototype`: complete boundary equality at three edit positions; ASCII
  metadata only. Unused shaped suffix is drained for deterministic ownership cleanup,
  so these records do not claim incremental editor performance.

The six-pair component comparison alternates order and wrap width after warming both
paths; each pair checks line lengths, metrics and four caret/hit positions per line
outside the timed interval. Pixel comparisons cover a 260×240 viewport in 36 separate
functional cases. TextRunCache has one owner per source/layout domain and is disposed.
The real editor baseline also checks exact text after local edit, Undo and Redo.
