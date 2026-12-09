# Startup readiness diagnostic

The separate [historical WM_NULL/WS control](../../../docs/performance-runs/2026-11-30-historical-sublime-control.md)
uses archived Sublime observations and an ordinary audit-disabled EXE. It never
pairs new runs with old Sublime data. Publish once with `./PublishOrdinary.ps1`,
then run `historical_control.py` twice with separate output directories and an
initialized task-owned native-cache seed. An exclusive slot is required; all
historical fixture SHA identities must match before the first GUI launch.
`historical_report.py` checks that all series use the ordinary EXE named by
`--build` and rejects failed control observations before writing a report.

This is an isolated #164/#143 experiment against RustText 2.8.6. It changes no
production startup setting. `RustTextStartupAudit=true` enables conditional app
instrumentation and access to the pinned Avalonia private service locator. Ordinary
builds omit the diagnostic calls, probe, control and private-API opt-in.

Publish a Release Native AOT `win-x64` app explicitly:

```powershell
dotnet publish src/RustText/RustText.csproj -c Release -r win-x64 -p:RustTextStartupAudit=true -o target/startup-readiness/diagnostic
```

The ordinary, diagnostic-disabled CI/test command is:

```powershell
dotnet test RustText.slnx -c Release -p:RustTextStartupAudit=false
```

The latter command is documented here, not claimed as an additional local test
run of this diagnostic commit. It leaves the normal project check workflow in
place. The audit itself changes nine app source/project files through opt-in
hooks and helper files; their behavior is excluded from ordinary builds.

`run.py --exe <rusttext.exe> --scenario text40 --output <new-directory>` launches
it on a disposable inactive Win32 desktop, without switching the input desktop.
Preflight and all profile/cache/file copies belong to the task directory.

The app confirms BEGIN/END sentinels in the full model, routes a TextInput command
through the editor, verifies its contents, and keeps the inserted text visible.
A unique 16×16 marker is added only after that command. The runner uses PrintWindow
to confirm the marker in an actual window raster and saves the image for inspection.
The automated capture matches the solid marker; it does not independently match
the inserted glyphs. Label this signal **model + raster marker**, not input-to-paint
or an independently verified first editable text frame.
An external acknowledgement then triggers Undo; source SHA before/after must match.
For a paged read-only log the command is selection of the fixture sentinel, with
selection restored after capture. Editor and log commands are reported separately.

This is a diagnostic upper bound on input/model/raster readiness. It is not a
hardware-key latency measurement, a physical GPU present timestamp, or a complete
measurement of compositor latency. PrintWindow itself can trigger a repaint.
The polling interval, raster scan and instrumentation are included in that bound.
`ready-draw-submitted` means the CPU DrawingContext callback ran. The observed
IPlatformGraphics type confirms the initialized graphics backend, not display Hz.

The runner samples main-process working set/private bytes/CPU through Windows
APIs until four seconds after launch. OS-reported peak working set/peak commit
are separate from the sampled maximum private bytes. The UI 10ms timer's largest
gap covers Window.Opened to the input probe, not pre-window initialization or a
long p95/p99 input latency distribution. Requested/default fallback lists do not
prove the composition mode selected for the window.

`--native-seed <profile>` supplies a valid native cache copy. `--profile-seed`
supplies an initialized profile copy. `--corrupt-native` flips one byte only in
the copied libSkiaSharp.dll and leaves normal SHA verification/repair enabled.
No OS cache is flushed. The SHA read of the fixture warms its OS cache.

`matrix.py` runs alternating cache and profile pairs; a repeat uses a new output
directory. It requires an externally coordinated exclusive CPU slot. It compares
conditions of this same diagnostic build; marker timings must not be presented
as a final production-build optimization or a same-signal Sublime comparison.
`matrix.py` and `summarize.py` require a complete, unchanged DLL inventory for
warm-cache observations. `summarize.py` also requires one diagnostic EXE SHA-256
across all supplied observations.

For the empty profile pair, both steps also verify the launch condition and
the editor probe: `new` must reach Home and create its test tab, while
`initialized` must use a copied profile and reach the existing editor without
the `home-ready-before-test-command` fallback. A seed with DLLs but no saved tab
is valid for a DLL-cache comparison, not for the restored-profile condition.
The review probe on an inactive desktop accepted a new profile with warm DLLs
and a genuinely restored tab in a copied profile. A copy containing only
DLLs and settings loaded those DLLs, but was rejected for `initialized`.
All 120 archived observations pass the strengthened gate with their original labels.

The harness removes each synthetic source after shutdown, including failed probes.
Profiles, captured raster and raw results are retained for validation until task
cleanup. Remove only the verified task-owned output directory after preserving
the cleaned results. Never use a real user profile or a link/reparse-point seed.
