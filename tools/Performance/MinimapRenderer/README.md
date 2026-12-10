# Minimap and text submit experiments

Laboratory only: references the unchanged RustText project. `RustText.Tests` is
the assembly name required for access to the application's existing internals.
The executable initializes Skia in Avalonia Headless; it does not measure GPU
presentation, VRAM, input latency, or monitor refresh rate.

Publish with the repository's pinned SDK on Windows x64:

```powershell
dotnet publish tools/Performance/MinimapRenderer/MinimapRenderer.csproj -c Release -r win-x64 -p:UsedAvaloniaProducts= -o target/minimap-renderer/aot
```

Pass one absolute or relative **test profile** directory to
`RustText.Tests.exe`. Keep profiles, APPDATA, LOCALAPPDATA, TEMP and TMP inside
the task directory. Set `RUSTTEXT_RENDERER_SMOKE=1` for pixel checks without
timings; unset it for six alternating pairs. `RUSTTEXT_RENDERER_ONLY_READONLY=1`
selects the text comparison during diagnostics. Use OS stdout/stderr redirection
(`Start-Process -WindowStyle Hidden -RedirectStandardOutput ...
-RedirectStandardError ... -Wait`) when automating the executable.

The harness prints TSV observations. `different` counts differing **BGRA bytes**;
`maxDelta` is the maximum channel delta. Position replay requires exact pixels.
The bitmap experiment permits one channel LSB and falls back to the original
draw loop for translucent brushes and expanded viewports. Coverage geometry is
deliberately retained as a rejected experiment: its deltas are recorded without
claiming equivalence. Read-only wrapped-text performance is skipped when its
pixel comparison fails. ASCII and Unicode comparisons share the actual
TextView's cached TextLine instances and validate exact pixels before timings.

`renderer-sample` columns:

```text
kind scenario variant pair order iterations ms_per_op managed_bytes_per_op cache_builds fallback_draws
```

Cold marker samples include candidate preparation inside the measured interval.
Warm samples include cache-key checks and bitmap/text raster submission. Garbage
collection is outside the interval. Allocation counters cover the calling
managed thread, not native resources or the whole process. Neither candidate
replaces production controls or changes editor/input behavior.
