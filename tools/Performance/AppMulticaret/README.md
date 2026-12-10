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
git worktree add --detach ../rusttext-app-baseline 99cf1dd
git worktree add --detach ../rusttext-app-candidate 74aebff
tools/Performance/AppMulticaret/PrepareAppProbe.ps1
tools/Performance/AppMulticaret/PublishCommands.ps1 -BaselineRoot ../rusttext-app-baseline -CandidateRoot ../rusttext-app-candidate
dotnet publish tools/Performance/AppMulticaret/Probe/AppProbe.csproj -c Release -r win-x64 -o target/app-multicaret/native-probe
```

`PublishCommands.ps1` verifies each MSBuild `ProjectReference` and the compiled
`MultiCaretEditing.cs` blob against the pinned source. It saves the actual
revision, input paths, blob and executable hash in `source.json` next to each
binary. `RunAccepted.ps1` checks both records before measuring and copies them
into `environment.json`. Use `NUGET_PACKAGES` for an alternate NuGet cache.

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
