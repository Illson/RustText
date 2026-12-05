# Full commands and actual application work

Related to #143, #153(4/6/7/8), #157. This stand does not change application code.
`AppMulticaret.csproj` uses the actual application `MultiCaretEditing` and editor.
The normalization candidate is built separately from commit `74aebff`; the baseline
is `99cf1dd`. Native binaries are retained independently before running A/B series.

The `Probe` project uses an archived baseline source copy with exact, checked
instrumentation substitutions. `PrepareAppProbe.ps1` records original file hashes
and copies typed hooks into the scratch app. Hooks avoid reflective private-member
access and its additional AOT roots. Counters observe actual scheduling, work and
the actual MainWindow widgets. Probe timings are diagnostic instrumented timings.

Preparation in an isolated APPDATA/TEMP and profile (PowerShell from repo root):

```powershell
tools/Performance/AppMulticaret/PrepareAppProbe.ps1
tools/Performance/AppMulticaret/PrepareNormalization.ps1
dotnet publish tools/Performance/AppMulticaret/AppMulticaret.csproj -c Release -r win-x64 -o target/app-multicaret/native
dotnet publish tools/Performance/AppMulticaret/AppMulticaret.csproj -c Release -r win-x64 -p:AppSourceRoot=$((Get-Location).Path)/target/multicaret-candidate-source -o target/app-multicaret/native-candidate
dotnet publish tools/Performance/AppMulticaret/Probe/AppProbe.csproj -c Release -r win-x64 -o target/app-multicaret/native-probe
```

Offline sandbox builds additionally use a task `NuGet.Config` with no sources,
`--configfile <path> -p:RestorePackagesPath=C:/Users/Invok/.nuget/packages/`
and `-p:UsedAvaloniaProducts=`. No production HKCU file association tests run.

After all preparation/builds stop and an exclusive measurement slot starts:

```powershell
tools/Performance/AppMulticaret/RunAccepted.ps1 -OutputDirectory <new absolute raw-artifact-directory>
```

Each command validates full text, all caret ranges, primary range, Unicode, grouping
and readonly. Paste calls the actual application multi-paste handler; OS clipboard
transport is outside this measurement. Command CPU duration/managed thread bytes
and the following headless CPU update/render are separate columns. Rendering is
not an input-to-present latency or a 60/120/240 Hz display measurement.

Probe modes are workers(K), sessions(tab count), history(entry count), caret(1).
Workers sends 500 routed text inputs with 50 headless update/renders and dispatcher
yields; checks debounce/cancellation, tab ownership, Undo/Redo and close. Sessions
use real file tabs and actual source-generated checkpoint persistence; history
uses actual source-generated recent entries and actual paginated UI.
