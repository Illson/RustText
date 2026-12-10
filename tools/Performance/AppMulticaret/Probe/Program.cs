using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

[assembly: SupportedOSPlatform("windows")]

if (args is not [var profile, var mode, var countText] || !Path.IsPathFullyQualified(profile)
    || !int.TryParse(countText, out var count) || count is < 1 or > 10000)
    throw new ArgumentException("AppProbe <absolute new profile> <workers|sessions|history|caret> <count>");
Directory.CreateDirectory(profile);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile);
NativePayloadBootstrap.EnsureLoaded();
using (var stream = File.OpenRead(Environment.ProcessPath!))
using (var pe = new PEReader(stream))
    Console.WriteLine($"binary\t{pe.PEHeaders.CoffHeader.Machine}\tCLR={pe.PEHeaders.CorHeader is not null}\t.NET={Environment.Version}");
var storage = StorageService.OpenDefault();
await storage.SaveSettingsAsync(new UserSettings(UntitledTabLimit: 100, RecentFileLimit: 10000)
{ AutoCheckUpdates = false, AutoCheckUpdatesChoiceMade = true, WordWrap = true });
var counters = new ConcurrentDictionary<string, int>();
AppProbeCounters.Observer = name => counters.AddOrUpdate(name, 1, (_, n) => n + 1);
var session = HeadlessUnitTestSession.StartNew(typeof(ProbeBuilder));
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    await session.Dispatch(async () =>
    {
        switch (mode)
        {
            case "workers": await Workers(); break;
            case "sessions": await Sessions(); break;
            case "history": await History(); break;
            case "caret": await Caret(); break;
            default: throw new ArgumentException("Unknown mode");
        }
        Console.WriteLine($"verified\t{mode}\t{count}");
        return true;
    }, timeout.Token);
}
finally { AppProbeCounters.Observer = null; await Task.Run(session.Dispose); }

async Task<MainWindow> Open(params string[] paths)
{
    var window = new MainWindow(paths);
    window.Show();
    await Wait(() => window.LabRestoreFinished && window.LabState.Busy == 0);
    window.LabStopTimers();
    window.UpdateLayout();
    return window;
}
async Task Close(MainWindow window)
{
    window.Close();
    await Wait(() => !window.IsVisible);
}
void Dump(string label)
{
    Console.WriteLine($"counters\t{label}\t" + string.Join('\t', counters.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}")));
}
int Hits(string label) => counters.GetValueOrDefault(label);
void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
async Task Wait(Func<bool> condition)
{
    var started = Stopwatch.GetTimestamp();
    while (!condition())
    {
        if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(90)) throw new TimeoutException("Probe condition timed out");
        await Task.Delay(10);
    }
}
void Render(MainWindow window)
{
    window.UpdateLayout();
    window.LabEditor.TextArea.TextView.EnsureVisualLines();
    using var bitmap = new RenderTargetBitmap(new PixelSize(1100, 760));
    bitmap.Render(window);
}
async Task Workers()
{
    var rows = Enumerable.Range(0, count).Select(i => $"  \"🙂z{i}\"" + (i == count - 1 ? "\n" : ",\n")).ToArray();
    var original = "[\n" + string.Concat(rows) + "]\n";
    var path = Path.Combine(profile, "worker.json");
    await File.WriteAllTextAsync(path, original);
    var window = await Open(path);
    try
    {
        var editor = window.LabEditor;
        window.LabOpenSearch("z");
        await Wait(() => !window.LabPending);
        Check(window.LabSearchRows == Math.Min(count, 100), "Real search preview cap");
        editor.TextArea.Focus();
        var ranges = new List<CaretRange>();
        for (int i = 0, offset = 2; i < count; i++) { ranges.Add(new(offset + 3, offset + 3)); offset += rows[i].Length; }
        editor.CaretOffset = ranges[count / 2].End;
        window.LabMulti.SelectMatches(ranges);
        Render(window);
        counters.Clear();
        var changed = 0; var textChanged = 0; var revision = window.LabRevision;
        editor.Document.Changed += (_, _) => changed++;
        editor.TextChanged += (_, _) => textChanged++;
        window.KeyTextInput("Ж");
        Render(window);
        Check(changed == count && textChanged == 1 && window.LabRevision == revision + 1, "Command notification/revision grouping");
        Check(Hits("json-schedule") == 1 && Hits("folding-schedule") == 1 && Hits("search-schedule") == 1 && Hits("minimap-text") == 1,
            "One actual app schedule/invalidation per grouped command");
        await Wait(() => !window.LabPending);
        Check(Hits("json-core") == 1 && Hits("folding-core") == 1 && Hits("search-core") == 1, "One actual worker per debounced command");
        Check(!window.LabJsonError, "Multicaret preserves valid JSON");
        Dump("multicaret");
        Console.WriteLine($"notifications\tK={count}\tdocument={changed}\ttext={textChanged}\trevision={window.LabRevision - revision}\tsearch_rows={window.LabSearchRows}");

        // A burst with UI yields remains below each 200/250/270 ms debounce interval.
        editor.SelectionLength = 0; editor.CaretOffset = 5;
        counters.Clear(); changed = textChanged = 0; revision = window.LabRevision;
        for (var i = 0; i < 500; i++)
        {
            window.KeyTextInput("x");
            if (i % 10 == 0) { Render(window); await Task.Delay(2); }
        }
        await Wait(() => !window.LabPending);
        Check(textChanged == 500 && window.LabRevision == revision + 500, "500 real text input events");
        Check(!window.LabJsonError, "Burst preserves latest valid JSON");
        Check(Hits("json-core") is >= 1 and <= 3 && Hits("folding-core") is >= 1 and <= 3 && Hits("search-core") is >= 1 and <= 3,
            "Burst coalesces actual workers");
        Dump("500-inputs");

        // Explicitly supersede a pending invalid revision and require the final valid revision to win.
        editor.Document.Insert(editor.Document.TextLength, "?");
        await Wait(() => !window.LabPending);
        Check(window.LabJsonError, "Latest invalid revision publishes JSON banner");
        editor.Document.Remove(editor.Document.TextLength - 1, 1);
        editor.Document.Insert(editor.Document.TextLength, "?");
        editor.Document.Remove(editor.Document.TextLength - 1, 1);
        await Wait(() => !window.LabPending);
        Check(!window.LabJsonError, "Superseded invalid revision cannot publish stale banner");
        var originalId = window.LabActiveId;
        editor.Document.Insert(editor.Document.TextLength, "?");
        window.LabNewTab("{\n  \"other\": \"valid\"\n}\n");
        await Wait(() => !window.LabPending);
        Check(!window.LabJsonError && window.LabJsonErrorFor(originalId), "Background tab result stays with its own tab");
        window.LabSelect(originalId);
        editor.Document.Remove(editor.Document.TextLength - 1, 1);
        await Wait(() => !window.LabPending);
        Check(!window.LabJsonError, "Reactivated latest revision remains valid");
        editor.Undo();
        await Wait(() => !window.LabPending);
        Check(window.LabJsonError, "Undo validates restored invalid revision");
        editor.Redo();
        await Wait(() => !window.LabPending);
        Check(!window.LabJsonError, "Redo validates latest valid revision");
        Console.WriteLine("freshness\tsuperseded-invalid/tab-switch/undo/redo=True");
        editor.TextArea.Focus();
        editor.CaretOffset = 5;
        editor.SelectionLength = 0;
        Render(window);
        counters.Clear();
        window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        Check(editor.CaretOffset == 4, "Actual left command moved caret");
        window.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, null);
        window.KeyRelease(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, null);
        Check(editor.CaretOffset == 5 && editor.SelectionLength == 1, "Actual shift-right selects one character");
        Render(window);
        await Task.Delay(320);
        Check(Hits("json-schedule") == 0 && Hits("folding-schedule") == 0 && Hits("search-core") == 0 && Hits("minimap-text") == 0,
            "Selection/movement does not invalidate document workers");
        Dump("movement-only");
        counters.Clear();
        editor.Document.Insert(editor.Document.TextLength, "?");
        await Close(window);
        await Task.Delay(350);
        Check(Hits("json-core") == 0 && Hits("folding-core") == 0 && Hits("search-core") == 0, "Window close cancels pending document workers");
        Dump("closed-before-debounce");
    }
    finally { if (window.IsVisible) await Close(window); }
}
async Task Sessions()
{
    var tabs = new List<SessionTab>();
    for (var i = 0; i < count; i++)
    {
        var path = Path.Combine(profile, $"tab-{i:D3}.txt");
        await File.WriteAllTextAsync(path, $"file {i}\n" + new string('x', 200));
        tabs.Add(new(i + 1, path, TextEncodingKind.Utf8));
    }
    await storage.SaveSessionAsync(new(tabs));
    counters.Clear();
    var before = GC.GetTotalAllocatedBytes(precise: true);
    var started = Stopwatch.GetTimestamp();
    var window = await Open();
    var restoreMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    var restoreAllocated = GC.GetTotalAllocatedBytes(precise: true) - before;
    try
    {
        var restored = window.LabState;
        Check(restored.Tabs == count && restored.Editors >= 1 && restored.Editors + restored.Deferred == count, "Real restored tabs/views");
        Console.WriteLine($"session\t{count}\trestore_ms={restoreMs:F6}\tprocess_allocated={restoreAllocated}\ttabs={restored.Tabs}\teditors={restored.Editors}\tdeferred={restored.Deferred}");
        await window.LabMaterializeAllAsync();
        await Wait(() => window.LabState.Busy == 0 && !window.LabPending);
        var loaded = window.LabState;
        Check(loaded.Editors == count && loaded.Deferred == 0, "All real app editors materialized");
        window.LabEditor.TextArea.Focus();
        counters.Clear();
        await Task.Delay(1500);
        Dump("all-editors-idle");
        await window.LabUnloadAsync();
        var unloaded = window.LabState;
        Check(unloaded.Editors == 1 && unloaded.Deferred == count - 1, "Inactive aged editors unloaded; active retained");
        await window.LabSaveAsync();
        var saved = await StorageService.OpenDefault().LoadSessionAsync();
        Check(saved?.Tabs.Count == count, "Source-generated saved session retains all tabs");
        Console.WriteLine($"session_state\t{count}\tloaded={loaded.Editors}\tafter_idle_unload={unloaded.Editors}\tdeferred={unloaded.Deferred}\tsaved={saved!.Tabs.Count}");
    }
    finally { await Close(window); }
}
async Task History()
{
    // Use the product's source-generated storage contract, then actual MainWindow history surface.
    var entries = Enumerable.Range(0, count).Select(i => new RecentFileEntry(Path.Combine(profile, $"history-{i:D5}.txt"), TextEncodingKind.Utf8)).ToList();
    await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "recent-files.json"), JsonSerializer.Serialize(entries, StorageJsonContext.Default.ListRecentFileEntry));
    Check((await storage.GetRecentFilesAsync()).Count == count, "Source-generated history restores all entries");
    counters.Clear();
    var started = Stopwatch.GetTimestamp();
    var window = await Open();
    try
    {
        var rows = Hits("history-row");
        Check(rows == Math.Min(count, 8), "Actual history materializes only page of eight rows");
        Console.WriteLine($"history\tentries={count}\tactual_rows={rows}\topen_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F6}\tpage_size=8");
    }
    finally { await Close(window); }
}
async Task Caret()
{
    var path = Path.Combine(profile, "caret.json");
    await File.WriteAllTextAsync(path, "{\n  \"key\": \"value\"\n}\n");
    var window = await Open(path);
    EditorCaret? caret = null;
    try
    {
        var editor = window.LabEditor;
        foreach (var theme in new[] { "neon", "vice_city", "focus" })
        {
            await window.LabThemeAsync(theme);
            Render(window);
            Check((await storage.LoadSettingsAsync()).Theme == theme, "Theme source-generated persistence and actual style update");
        }
        Console.WriteLine("theme\tneon/vice_city/focus=True");
        editor.TextArea.Focus();
        Render(window);
        caret = editor.TextArea.GetVisualDescendants().OfType<EditorCaret>().Single();
        await Wait(() => !window.LabPending);
        counters.Clear();
        await Task.Delay(2200);
        Dump("smooth-idle-2200ms");
        Check(Hits("caret-tick") < 50 && Hits("json-core") == 0 && Hits("search-core") == 0 && Hits("colorize-line") == 0,
            "Idle does not run a 60Hz timer or invalidate text work");
        Console.WriteLine($"caret_state\tactive={window.IsActive}\tfocus={editor.TextArea.IsKeyboardFocusWithin}\tmotion={caret.MotionEnabled}\ttimer={caret.LabTimerEnabled}\tcomposition_cursor={caret.LabHasCursor}");
        window.SetValue(EditorCaret.SmoothProperty, false);
        Render(window);
        Check(!caret.MotionEnabled, "Attached smooth setting is honored");
        counters.Clear();
        await Task.Delay(2200);
        Dump("discrete-idle-2200ms");
        Check(Hits("caret-tick") < 20, "Discrete idle timer count");
        window.LabOpenSearch("key");
        await Task.Delay(30);
        Check(!caret.LabTimerEnabled, "Focus loss stops caret timer");
        counters.Clear();
        await Task.Delay(650);
        Check(Hits("caret-tick") == 0, "Unfocused caret remains idle");
        Dump("unfocused-650ms");
    }
    finally { await Close(window); }
    Check(caret is not null && !caret.LabTimerEnabled && !caret.LabHasCursor, "Detach releases timer and composition cursor");
}

public sealed class ProbeBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RustText.Demo.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
