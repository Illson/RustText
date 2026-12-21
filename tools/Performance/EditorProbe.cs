// Compiled only in the two exported benchmark trees.
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RustText.Demo.Editor;

namespace RustText.Demo;

public partial class MainWindow
{
    private async Task RunPerformanceProbeAsync()
    {
        try
        {
            var scenario = Environment.GetEnvironmentVariable("RUSTTEXT_CASE");
            var count = int.Parse(Environment.GetEnvironmentVariable("RUSTTEXT_TABS")!);
            if (scenario == "warmup")
            {
                var store = StorageService.OpenForTesting(Path.Combine(_storage.ProfileBaseDirectory, "seed"));
                var tabs = Enumerable.Range(1, count).Select(i => new SessionTab(i, null, TextEncodingKind.Utf8)).ToList();
                await store.SaveSessionAsync(new SessionState(tabs), tabs.ToDictionary(t => t.Id, t => $"draft-{t.Id}"));
            }
            if (scenario == "log")
                await (ActiveTab?.Log ?? throw new InvalidDataException("Missing log.")).InitialPageLoad;
            await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Background);
            if (scenario is "text" or "json" or "single-line" or "restore" or "editing")
            {
                var editor = ActiveTab?.Editor ?? throw new InvalidDataException("Missing editor.");
                var view = editor.TextArea.TextView;
                view.EnsureVisualLines();
                if (view.VisualLines.Count == 0 || editor.Document.TextLength == 0 ||
                    scenario == "single-line" && editor.Document.LineCount != 1 ||
                    scenario == "restore" && (_tabs.Count != count || editor.Text != "draft-1" ||
                        _tabs.Values.Any(tab => tab.CheckingSession || tab.Id < 1 || tab.Id > count)))
                    throw new InvalidDataException("Incomplete document or session.");
            }
            Console.WriteLine($"RUSTTEXT layout_bytes={GC.GetTotalAllocatedBytes(true)}");
            if (scenario is not ("text" or "json" or "single-line" or "editing" or "log" or "restore")) return;
            // Read the fixture only after the parent has sampled startup memory.
            if (await Task.Run(Console.ReadLine) != "start") throw new IOException("Missing start signal.");
            if (scenario == "editing") await MeasureEditorAsync(ActiveTab!);
            else if (scenario == "log")
                ProbeChecks.FirstPage(ActiveTab!.Log!.VisibleLogText.Text, Environment.GetCommandLineArgs()[1]);
            else if (scenario == "restore")
            {
                for (var id = 1; id <= count; id++)
                {
                    var tab = _tabs[id];
                    await ProbeChecks.DraftAsync(id, tab.Editor?.Text, tab.Deferred, SessionStorage, _lifetime.Token);
                }
            }
            else ProbeChecks.Document(ActiveTab!.Editor!.Document, Environment.GetCommandLineArgs()[1]);
            Console.WriteLine("RUSTTEXT editor_done");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Console.WriteLine("RUSTTEXT probe_failed");
        }
    }

    private async Task MeasureEditorAsync(WorkTab tab)
    {
        using var process = Process.GetCurrentProcess();
        var editor = tab.Editor!;
        var original = File.ReadAllText(tab.Path!);
        var idle = int.Parse(Environment.GetEnvironmentVariable("RUSTTEXT_IDLE_MS")!);
        var pasted = string.Concat(Enumerable.Repeat("paste\r\n", 8192));
        var typed = new string('ж', 64);
        Require(editor.Text == original && original.EndsWith("NEEDLE_42", StringComparison.Ordinal));
        editor.TextArea.Focus();
        editor.CaretOffset = 0;
        await Measure("idle", () => Task.Delay(idle));
        await Measure("type", () =>
        {
            for (var i = 0; i < typed.Length; i++) editor.TextArea.PerformTextInput("ж");
            return Task.CompletedTask;
        });
        Require(editor.CaretOffset == typed.Length && editor.Document.GetText(0, typed.Length) == typed);
        await Measure("select", () => { editor.Select(0, typed.Length); return Task.CompletedTask; });
        Require(editor.SelectedText == typed);
        await Measure("paste", () =>
        {
            EditorClipboard.PasteText(editor, NormalizePaste(editor, pasted));
            return Task.CompletedTask;
        });
        var normalized = pasted.ReplaceLineEndings("\n");
        Require(editor.Document.GetText(0, normalized.Length) == normalized);
        editor.Select(0, normalized.Length);
        await Measure("delete", () => { editor.SelectedText = ""; return Task.CompletedTask; });
        Require(editor.Text == original);

        OpenSearchPanel(replace: true);
        _searchInput.Text = "NEEDLE_42";
        await Measure("find", FindAsync);
        Require(FoundAtEnd());
        _regexOption.IsChecked = true;
        _searchInput.Text = @"NEEDLE_\d{2}";
        await Measure("regex", FindAsync);
        Require(FoundAtEnd());
        _replacement.Text = "FOUND";
        await Measure("replace", () => ReplaceAsync(all: true));
        CloseSearchPanel();
        var expected = original[..^9] + "FOUND";
        Require(editor.Text == expected && tab.Dirty);

        var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().Single();
        scroll.Offset = default;
        UpdateLayout();
        await Measure("scroll", () =>
        {
            for (var i = 1; i <= 12; i++)
            {
                scroll.Offset = new Vector(0, 100 * i);
                UpdateLayout();
            }
            return Task.CompletedTask;
        });
        Require(editor.TextArea.TextView.ScrollOffset.Y >= 1000);
        var map = tab.Minimap!;
        Require(map.IsEffectivelyVisible && map.Bounds.Height > 0);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)map.Bounds.Width, (int)map.Bounds.Height));
        await Measure("minimap", () =>
        {
            for (var i = 0; i < 32; i++) bitmap.Render(map);
            return Task.CompletedTask;
        });
        await Measure("save", () => SaveAsync());
        Require(!tab.Dirty && !tab.Saving && File.ReadAllBytes(tab.Path!).AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(expected)));
        ProbeChecks.Minimap(bitmap);

        bool FoundAtEnd() => _searchResults.Items.Count == 1 &&
            _searchResults.Items[0] is ListBoxItem { Tag: EditorSearchResult result } &&
            result.Hit.Offset == original.Length - 9 && result.Hit.Length == 9;

        static void Require(bool valid, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(valid))] string? check = null)
        {
            if (!valid) throw new InvalidDataException(check);
        }

        async Task Measure(string name, Func<Task> action)
        {
            var cpu = process.TotalProcessorTime;
            var before = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            await action();
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Background);
            var response = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(true) - before;
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            process.Refresh();
            Console.WriteLine(FormattableString.Invariant(
                $"editor\t{name}\t{ms:F6}\t{response:F6}\t{cpuMs:F6}\t{process.WorkingSet64}\t{process.PeakWorkingSet64}\t{allocated}"));
        }
    }
}
