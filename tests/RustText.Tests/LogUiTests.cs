using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;
using Xunit.Abstractions;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LogUiTests
{
    private readonly ITestOutputHelper _output;

    public LogUiTests(ITestOutputHelper output) => _output = output;

    private static TextEditor PageEditor(LogView log) => (TextEditor)Field(log, "_pageEditor");

    [Fact]
    public void PageErrorsTranslateOnlyApplicationMessagesAtDisplayTime()
    {
        var original = Ui.Language;
        try
        {
            Ui.Initialize("ru");
            const string reason = "Файл изменился на диске. Обновите страницу перед сохранением.";
            var error = new IOException(Ui.Text(reason));
            var literal = new IOException(reason);

            Ui.Initialize("en");
            const string translated = "The file changed on disk. Refresh the page before saving.";
            Assert.Equal("Could not open the page for editing. " + translated, LogView.FormatPageEditOpenError(error));
            Assert.Equal("Could not load the page. " + translated, LogView.FormatPageLoadError(error));
            Assert.Equal("Could not open the page for editing. " + reason, LogView.FormatPageEditOpenError(literal));
            Assert.Equal("Could not load the page. " + reason, LogView.FormatPageLoadError(literal));
        }
        finally { Ui.Initialize(original); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LogWhitespaceMarkersTrackReverseSelectionWithoutChangingText(bool draft) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "whitespace.log");
        var text = draft ? "[ERR] b\tc d" : "a b\tc d";
        await File.WriteAllTextAsync(path, text);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, EditPages: false), draft ? "draft.txt" : null);
        try
        {
            var box = (TextBox)Field(log, "_logText");
            var overlay = (LogLevelBands)Field(log, "_levelBands");
            Assert.Equal(!draft, log.CanFilterLevels);
            int Marks()
            {
                window.UpdateLayout();
                if (!overlay.IsEffectivelyVisible) return 0;
                var drawing = new DrawingGroup();
                using (var context = drawing.Open()) overlay.Render(context);
                return drawing.Children.Count;
            }
            Assert.Equal(0, Marks()); // No level tint for the draft, even with an error prefix.
            window.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.All);
            Assert.Equal(5, Marks()); // Two dots and the three strokes of the tab arrow.
            window.SetValue(WhitespaceMarkers.ModeProperty, WhitespaceMode.Selection);
            Assert.Equal(0, Marks());
            box.SelectionStart = text.IndexOf('c');
            box.SelectionEnd = text.IndexOf(' ');
            Assert.Equal(4, Marks());
            Assert.Equal(text, box.Text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task ClearingTheLastLevelUpdatesTheDisplayedLineNumber() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "levels.log");
        await File.WriteAllLinesAsync(path, Enumerable.Repeat("[INF] info", 9).Append("[ERR] ten"));
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<LogView>().Any());
            var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            await InvokeTask(log, "ShowLevelFilterAsync");
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter");
            var status = window.FindControl<TextBlock>("FormatText")!;
            panel.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => log.TextPosition?.Line == 10 && status.Text!.Contains("Строка 10"));
            panel.SetLevels(0);
            Assert.Empty(log.VisibleLogText.Text!);
            Assert.DoesNotContain("Строка 10", status.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task FilteredSelectionCountsOnlyVisibleRowsAndRestoresSourcePosition() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "selection.log");
        await File.WriteAllLinesAsync(path, ["[ERR] one", "[INF] skip", "[ERR] two"]);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "ShowLevelFilterAsync");
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter");
            panel.SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("[ERR] two") == true);
            filtered.SelectAll();
            Assert.Equal(2, log.TextPosition!.Value.SelectedLines);
            panel.SetLevels(LogLevel.All);
            Assert.Equal(0, log.TextPosition!.Value.SelectedLines);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task NewPageEditorUsesTheWindowsCaretPreference() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "caret.log");
        await File.WriteAllTextAsync(path, "abc\nabc");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            window.SetValue(EditorCaret.SmoothProperty, false);
            await InvokeTask(log, "TogglePageEditAsync");
            var area = PageEditor(log).TextArea;
            Assert.True(area.Focus());
            Assert.False(Assert.Single(area.TextView.Layers.OfType<EditorCaret>()).MotionEnabled);
        }
        finally { await CloseLogAsync(window, log); }
    });

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    public Task TimeJumpSkipsTimestampsInLongLineContinuations(TextEncodingKind encoding) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "timestamps.log");
        var continuedLine = "entry " + new string('x', 20 * 1024) + " 2026-11-20 11:45:00.000 [INFO] continuation";
        const string matchingLine = "2026-11-20 12:00:00 [INFO] matching entry";
        var text = continuedLine + "\n" + matchingLine + "\n";
        Encoding codec = encoding switch
        {
            TextEncodingKind.Utf16LittleEndian => new UnicodeEncoding(false, true),
            TextEncodingKind.Utf16BigEndian => new UnicodeEncoding(true, true),
            _ => new UTF8Encoding(true)
        };
        var bytes = codec.GetPreamble().Concat(codec.GetBytes(text)).ToArray();
        await File.WriteAllBytesAsync(path, bytes);
        var matchingOffset = codec.GetPreamble().Length + codec.GetByteCount(continuedLine + "\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(encoding, AutoRefresh: false));
        try
        {
            var findTimeOffset = typeof(LogView).GetMethod("FindTimeOffset", BindingFlags.Static | BindingFlags.NonPublic)!;
            var result = (long?)findTimeOffset.Invoke(null,
                [log.CaptureSearchSnapshot(), new DateTime(2026, 11, 20, 11, 30, 0), CancellationToken.None]);

            Assert.Equal(matchingOffset, result);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task TimeJumpDiscardsTheResultAfterRotation() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "time-rotation.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("2026-11-20 10:00:00 old\n", 2000))
            + "2026-11-20 12:30:00 match\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await log.InitialPageLoad;
            ((TextBox)Field(log, "_searchBox")).Text = "2026-11-20 12:00:00";
            var searching = InvokeTask(log, "JumpToTimeAsync");
            File.Move(path, path + ".old");
            File.WriteAllText(path, "rotated");
            typeof(LogView).GetMethod("ResetFileHandle", Private)!.Invoke(log, null);
            await searching;
            Assert.Equal(0L, log.CurrentOffset);
            Assert.DoesNotContain("Подходящая запись", log.StatusText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public void TryReadTimestampSkipsExcessFractionAndAcceptsSupportedForms()
    {
        var parser = typeof(LogView).GetMethod("TryReadTimestamp", BindingFlags.Static | BindingFlags.NonPublic)!;
        DateTime? Parse(string value)
        {
            object?[] arguments = [value, null];
            var parsed = (bool)parser.Invoke(null, arguments)!;
            return parsed ? (DateTime)arguments[1]! : null;
        }

        Assert.Null(Parse("2026-11-20T12:00:00.123456789 [INFO] too precise"));
        Assert.Equal(new DateTime(2026, 11, 20, 12, 0, 0, 250), Parse("2026-11-20T12:00:00.250 [INFO] T separator")!.Value);
        Assert.Equal(new DateTime(2026, 11, 20, 12, 0, 0, 250), Parse("2026-11-20 12:00:00.250 [INFO] space separator")!.Value);
        Assert.Equal(TimeSpan.FromHours(12) + TimeSpan.FromMilliseconds(250), Parse("12:00:00.250 [INFO] clock only")?.TimeOfDay);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task MouseSelectionSurvivesScrollingAcrossLogBlocks(bool filtered, bool backward) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "scroll-selection.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 320).Select(n => $"[ERR] row-{n:D4} payload\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            window.Height = 420;
            if (filtered)
            {
                await InvokeTask(log, "ShowLevelFilterAsync");
                ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            }
            var text = (TextBox)Field(log, filtered ? "_filteredLogText" : "_logText");
            var viewerField = filtered ? "_filteredLogScrollViewer" : "_logScrollViewer";
            var firstBlock = filtered ? 100 : 80;
            var boundary = $"row-{(backward ? firstBlock : firstBlock + 1):D4}";
            Point At(double x, double y) => text.TranslatePoint(new Point(x, y), window)!.Value;
            await HeadlessTests.WaitForAsync(() => text.Text?.StartsWith("[ERR] row-0001", StringComparison.Ordinal) == true
                && Field(log, viewerField) is ScrollViewer { ScrollBarMaximum.Y: > 200 });
            if (backward)
            {
                var next = (Button)Field(log, "_nextButton");
                await HeadlessTests.WaitForAsync(() => next.IsEnabled);
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) == firstBlock + 1);
            }
            window.MouseMove(At(9, 22));
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(At(9, 22)) is Visual hit && text.IsVisualAncestorOf(hit));
            var scroll = (ScrollViewer)Field(log, viewerField);
            scroll.Offset = new Vector(0, backward ? 150 : scroll.ScrollBarMaximum.Y - 150);
            window.UpdateLayout();
            var start = At(9, backward ? 112 : 22);
            var end = At(130, backward ? 43 : 89);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            var original = text.SelectedText;
            Assert.NotEmpty(original);
            var anchor = text.Text![text.SelectionStart..].Split(Environment.NewLine)[0];
            Assert.Contains("row-", anchor);

            window.MouseWheel(end, new Vector(0, backward ? 1 : -1), RawInputModifiers.LeftMouseButton);
            await HeadlessTests.WaitForAsync(() => text.SelectedText.Length > original.Length);

            for (var i = 0; i < 30 && !text.Text!.Contains(boundary, StringComparison.Ordinal); i++)
            {
                window.MouseWheel(end, new Vector(0, backward ? 1 : -1), RawInputModifiers.LeftMouseButton);
                await Task.Delay(16);
            }
            await HeadlessTests.WaitForAsync(() => text.Text?.Contains(boundary, StringComparison.Ordinal) == true
                && text.SelectedText.Length > original.Length);
            end = At(130, backward ? 30 : 115);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.True(text.SelectedText.Length > original.Length);
            Assert.StartsWith(anchor, text.Text![text.SelectionStart..]);
            window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
            window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
            var clipboard = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(text.SelectedText, await clipboard!.TryGetTextAsync());
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public Task StationaryPointerKeepsSelectingAcrossLogBlocks(bool filtered, bool upward) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "selection-scroll.log");
        await File.WriteAllLinesAsync(path, Enumerable.Range(1, 320).Select(n => $"[ERR] row-{n:D4} payload"));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            window.Height = 420;
            if (filtered)
            {
                await InvokeTask(log, "ShowLevelFilterAsync");
                ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            }
            var text = (TextBox)Field(log, filtered ? "_filteredLogText" : "_logText");
            var viewerField = filtered ? "_filteredLogScrollViewer" : "_logScrollViewer";
            var firstBlock = filtered ? 100 : 80;
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) == 1
                && Field(log, viewerField) is ScrollViewer { ScrollBarMaximum.Y: > 200 });
            if (upward)
            {
                var next = (Button)Field(log, "_nextButton");
                await HeadlessTests.WaitForAsync(() => next.IsEnabled);
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) == firstBlock + 1);
            }

            var scroll = (ScrollViewer)Field(log, viewerField);
            scroll.Offset = new Vector(0, upward ? 80 : scroll.ScrollBarMaximum.Y - 80);
            window.UpdateLayout();
            var viewport = scroll.Presenter!;
            Point At(double y) => viewport.TranslatePoint(new Point(55, y), window)!.Value;
            var inside = At(viewport.Bounds.Height / 2);
            var outside = new Point(inside.X, upward ? -8 : window.ClientSize.Height + 8);
            window.MouseDown(inside, MouseButton.Left);
            var anchor = text.Text![text.SelectionStart..].Split(Environment.NewLine)[0];
            var fartherRow = $"row-{firstBlock + (upward ? -8 : 8):D4}";
            try
            {
                window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                await HeadlessTests.WaitForAsync(() => text.SelectedText.Contains(fartherRow, StringComparison.Ordinal));
            }
            finally { window.MouseUp(outside, MouseButton.Left); }
            Assert.StartsWith(anchor, text.Text![text.SelectionStart..]);
            Assert.Contains(fartherRow, text.SelectedText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task LeavingFilterEdgeCancelsPendingSelectionRead(bool release, bool restart) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "cancel-selection.log");
        const string lastMatch = "[ERR] last match";
        await File.WriteAllLinesAsync(path, Enumerable.Repeat("[ERR] match", 100).Append(lastMatch));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            window.Height = 420;
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var next = (Button)Field(log, "_nextButton");
            await HeadlessTests.WaitForAsync(() => next.IsEnabled &&
                Field(log, "_filteredLogScrollViewer") is ScrollViewer { ScrollBarMaximum.Y: > 200 });
            var scroll = (ScrollViewer)Field(log, "_filteredLogScrollViewer");
            scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y - 80);
            window.UpdateLayout();
            var viewport = scroll.Presenter!;
            Point At(double y) => viewport.TranslatePoint(new Point(55, y), window)!.Value;
            var inside = At(viewport.Bounds.Height / 2);
            var outside = At(viewport.Bounds.Height + 100);
            window.MouseDown(inside, MouseButton.Left);
            try
            {
                window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
                // An unknown source line makes the worker wait for the index while the pointer event is delivered.
                var cursor = (FilterCursor)Field(log, "_filterNext");
                typeof(LogView).GetField("_filterNext", Private)!.SetValue(log, cursor with { SourceLine = null });
                lock (Field(log, "_lineIndexGate"))
                {
                    var selection = (SelectionAutoScroll)Field(log, "_filteredSelection");
                    void Tick() => typeof(SelectionAutoScroll).GetMethod("Scroll", Private)!.Invoke(selection, [null, EventArgs.Empty]);
                    Tick();
                    var token = Assert.IsType<CancellationTokenSource>(Field(log, "_filterReading")).Token;
                    if (release) window.MouseUp(outside, MouseButton.Left);
                    else window.MouseMove(inside, RawInputModifiers.LeftMouseButton);
                    Assert.True(token.IsCancellationRequested);
                    if (restart)
                    {
                        window.MouseDown(inside, MouseButton.Left);
                        window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                        scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
                        Tick();
                    }
                }
                if (restart)
                    await HeadlessTests.WaitForAsync(() => ((TextBox)Field(log, "_filteredLogText")).Text!.Contains(lastMatch));
                else
                {
                    await HeadlessTests.WaitForAsync(() => next.IsEnabled);
                    Assert.Equal(100, ((FilterPage)Field(log, "_filteredPage")).Rows.Count);
                }
            }
            finally { if (!release || restart) window.MouseUp(inside, MouseButton.Left); }
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LiveAppendWaitsForMouseSelectionToFinish(bool filtered) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "live-selection.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 10).Select(n => $"[ERR] row-{n:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true, FollowEnd: true));
        try
        {
            if (filtered)
            {
                await InvokeTask(log, "ShowLevelFilterAsync");
                ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            }
            var text = (TextBox)Field(log, filtered ? "_filteredLogText" : "_logText");
            await HeadlessTests.WaitForAsync(() => text.Text?.EndsWith("row-0010", StringComparison.Ordinal) == true);
            Point At(double y) => text.TranslatePoint(new Point(55, y), window)!.Value;
            window.MouseMove(At(20));
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(At(20)) is Visual hit && text.IsVisualAncestorOf(hit));
            window.MouseDown(At(20), MouseButton.Left);
            window.MouseMove(At(72), RawInputModifiers.LeftMouseButton);
            var selected = text.SelectedText;
            Assert.NotEmpty(selected);

            var length = log.FileLength;
            await File.AppendAllTextAsync(path, "[ERR] row-0011\n");
            typeof(LogView).GetMethod("OnRefreshTimerTick", Private)!.Invoke(log, [null, EventArgs.Empty]);
            Assert.Equal(length, log.FileLength);
            Assert.Equal(selected, text.SelectedText);
            Assert.DoesNotContain("row-0011", text.Text);

            window.MouseUp(At(72), MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => text.Text?.EndsWith("row-0011", StringComparison.Ordinal) == true);
            Assert.Equal(selected, text.SelectedText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ScrollingDoesNotSpliceARewrittenFile(bool backward) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "rewrite.log");
        static string Rows(string prefix) => string.Concat(Enumerable.Range(1, 320).Select(n => $"{prefix}-{n:D4}\n"));
        await File.WriteAllTextAsync(path, Rows("old"));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            if (backward)
            {
                ((Button)Field(log, "_nextButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset > 0);
            }
            var old = Page(log)!;
            await File.WriteAllTextAsync(path, Rows("new"));
            await InvokeTask(log, "ContinueScrollingAsync", old, !backward, 1d);
            var text = ((TextBox)Field(log, "_logText")).Text!;
            Assert.Contains("new-", text);
            Assert.DoesNotContain("old-", text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task OverlappingWindowsKeepTheSeverityOfALongRecord() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-error.log");
        await File.WriteAllTextAsync(path, "[ERR] " + new string('z', 400_000) + "\n[INFO] next\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, WordWrap: false));
        try
        {
            while (Page(log) is { HasMore: true } page)
            {
                await InvokeTask(log, "ContinueScrollingAsync", page, true, 1d);
                Assert.True(Page(log)!.NextOffset > page.NextOffset);
                Assert.Equal(LogLevel.Error, ((List<LogLevel>)Field(Field(log, "_levelBands"), "_levels"))[0]);
            }
            Assert.True(Page(log)!.Rows[0].StartsWithinLine);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelKeepsVisibleRowsWhenLoadingAnAdjacentLogPage(bool wrap) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "smooth-scroll.log");
        var suffix = wrap ? new string('x', 160) : "";
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 320).Select(row => $"row-{row:D4}{suffix}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, WordWrap: wrap));
        try
        {
            log.WordWrap = wrap;
            var text = (TextBox)Field(log, "_logText");
            var viewer = (ScrollViewer)Field(log, "_logScrollViewer");
            await HeadlessTests.WaitForAsync(() => viewer.ScrollBarMaximum.Y > 100);
            Point WheelPoint() => text.TranslatePoint(new Point(100, 80), window)!.Value;
            window.MouseMove(WheelPoint());
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(WheelPoint()) is Visual hit && text.IsVisualAncestorOf(hit));

            viewer.Offset = new Vector(0, viewer.ScrollBarMaximum.Y);
            window.UpdateLayout();
            var before = FirstVisibleRowNumber(text, viewer);
            window.MouseWheel(WheelPoint(), new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => text.Text?.Contains("row-0081", StringComparison.Ordinal) == true
                && viewer.ScrollBarMaximum.Y - viewer.Offset.Y > 32);
            Assert.InRange(FirstVisibleRowNumber(text, viewer) - before, 0, 4);

            viewer.Offset = default;
            window.UpdateLayout();
            before = FirstVisibleRowNumber(text, viewer);
            Assert.True(before > 1);
            window.MouseWheel(WheelPoint(), new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset == 0 && viewer.Offset.Y > 0);
            Assert.InRange(before - FirstVisibleRowNumber(text, viewer), 0, 4);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task WheelLoadsAdjacentRowsBeforeTheEdge(bool editing, bool wrap) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "scroll-lookahead.log");
        var suffix = wrap ? new string('x', 160) : "";
        var lines = Enumerable.Range(1, 320).Select(row => $"row-{row:D4} {suffix}строка").ToArray();
        var original = string.Concat(lines.Select((line, i) => line + (i % 2 == 0 ? "\r\n" : "\n")));
        await File.WriteAllTextAsync(path, original, Encoding.Unicode);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, WordWrap: wrap, EditPages: editing));
        try
        {
            var readOnly = (TextBox)Field(log, "_logText");
            var editor = editing ? PageEditor(log) : null;
            var surface = (Control?)editor ?? readOnly;
            await HeadlessTests.WaitForAsync(() => Field(log, "_logScrollViewer") is ScrollViewer scroll
                && scroll.Viewport.Height > 0 && scroll.ScrollBarMaximum.Y > scroll.Viewport.Height / 2);
            var viewer = (ScrollViewer)Field(log, "_logScrollViewer");
            var point = surface.TranslatePoint(new Point(120, 80), window)!.Value;
            window.MouseMove(point);
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(point) is Visual hit && surface.IsVisualAncestorOf(hit));
            int FirstVisible()
            {
                if (editor is null) return FirstVisibleRowNumber(readOnly, viewer);
                var view = editor.TextArea.TextView;
                var line = view.GetDocumentLineByVisualTop(view.VerticalOffset);
                return FirstRowNumber(editor.Document.GetText(line.Offset, line.Length));
            }

            var initial = Page(log)!;
            await HeadlessTests.WaitForAsync(() =>
            {
                viewer.Offset = new Vector(0, viewer.ScrollBarMaximum.Y - viewer.Viewport.Height / 4);
                window.UpdateLayout();
                return viewer.ScrollBarMaximum.Y - viewer.Offset.Y <= viewer.Viewport.Height / 2;
            });
            var before = FirstVisible();
            var selected = lines[Math.Min(before, 79)][..8];
            if (editor is not null) editor.Select(editor.Text.IndexOf(selected, StringComparison.Ordinal), selected.Length);
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => Page(log)!.NextOffset > initial.NextOffset && viewer.ScrollBarMaximum.Y - viewer.Offset.Y > 1);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            Assert.InRange(FirstVisible() - before, 0, 4);
            Assert.Contains(lines[80], editor?.Text ?? readOnly.Text);
            if (editor is not null) Assert.Equal(selected, editor.SelectedText);

            if (editor is not null && !wrap)
            {
                const string change = "\nновая строка\nправка 🙂";
                var lastLine = editor.Document.GetLineByNumber(editor.Document.LineCount - 1);
                var lineText = editor.Document.GetText(lastLine.Offset, lastLine.Length);
                var offset = lastLine.EndOffset;
                Assert.True(lastLine.LineNumber > LogDataReader.DefaultPageSize);
                editor.Document.Insert(offset, change);
                editor.CaretOffset = offset + change.Length;
                var editedPage = Page(log)!;
                viewer.Offset = new Vector(0, viewer.ScrollBarMaximum.Y);
                window.UpdateLayout();
                window.MouseWheel(point, new Vector(0, -1));
                Assert.True(log.HasPendingEdit);
                Assert.Same(editedPage, Page(log));
                Assert.False((bool)Field(log, "_busy"));

                await log.SavePageEditAsync();
                Assert.False(log.HasPendingEdit);
                Assert.Equal(offset + change.Length, editor.CaretOffset);
                Assert.Equal(change, editor.Document.GetText(offset, change.Length));
                Assert.Equal(original.Replace(lineText, lineText + change, StringComparison.Ordinal), await File.ReadAllTextAsync(path));
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            }

            var current = Page(log)!;
            Assert.True(current.StartOffset > initial.StartOffset);
            viewer.Offset = new Vector(0, viewer.Viewport.Height / 4);
            window.UpdateLayout();
            before = FirstVisible();
            window.MouseWheel(point, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => Page(log)!.StartOffset < current.StartOffset && viewer.Offset.Y > 1);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            Assert.InRange(before - FirstVisible(), 0, 4);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelKeepsSelectionWhenTheLastRowExtendsPastTheOldWindow(bool editing) =>
        CheckPartialRowScroll(editing, backward: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelKeepsSelectionWhenTheFirstRowStartsBeforeTheOldWindow(bool editing) =>
        CheckPartialRowScroll(editing, backward: true);

    [Theory]
    [InlineData(TextEncodingKind.Utf8, "\r\n", false)]
    [InlineData(TextEncodingKind.Utf8, "\r", true)]
    [InlineData(TextEncodingKind.Utf16LittleEndian, "\n", true)]
    [InlineData(TextEncodingKind.Utf16BigEndian, "\r\n", true)]
    public Task BackwardScrollKeepsUnicodeSelectionAcrossLineEndings(TextEncodingKind encoding, string ending, bool editing) =>
        CheckPartialRowScroll(editing, backward: true, encoding, ending);

    [Fact]
    public Task BackwardScrollDropsSelectionWhenThePartialRowWasRewritten() =>
        CheckPartialRowScroll(editing: false, backward: true, rewrite: true);

    private static Task CheckPartialRowScroll(bool editing, bool backward, TextEncodingKind encoding = TextEncodingKind.Utf8,
        string ending = "\n", bool rewrite = false) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "partially-loaded-row.log");
        var payload = new string('x', encoding is TextEncodingKind.Utf16LittleEndian or TextEncodingKind.Utf16BigEndian ? 990 : 1_990);
        var unicode = encoding != TextEncodingKind.Utf8 || ending != "\n" ? "🙂я" : "";
        var content = string.Concat(Enumerable.Range(1, 320).Select(row => $"row-{row:D4}{unicode} {payload}{ending}"));
        await File.WriteAllTextAsync(path, content, DocumentFiles.GetEncoding(encoding));
        var (window, log) = await ShowLogAsync(path, new LogTabState(encoding, WordWrap: false, AutoRefresh: false, EditPages: editing));
        try
        {
            if (backward)
            {
                var firstPage = Page(log)!;
                ((Button)Field(log, "_nextButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => Page(log)!.StartOffset >= firstPage.NextOffset && !(bool)Field(log, "_busy"));
                Assert.True(Page(log)!.Rows[0].StartsWithinLine);
            }
            var oldPage = Page(log)!;
            Assert.True(oldPage.Rows[^1].IsTruncated);
            var text = (TextBox)Field(log, "_logText");
            var editor = editing ? PageEditor(log) : null;
            var surface = (Control?)editor ?? text;
            await HeadlessTests.WaitForAsync(() => Field(log, "_logScrollViewer") is ScrollViewer { ScrollBarMaximum.Y: > 150 });
            var viewer = (ScrollViewer)Field(log, "_logScrollViewer");
            var point = surface.TranslatePoint(new Point(120, 80), window)!.Value;
            window.MouseMove(point);
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(point) is Visual hit && surface.IsVisualAncestorOf(hit));
            var selected = backward ? oldPage.Rows[14].Text[..(8 + unicode.Length)] : "row-0045";
            var index = (editor?.Text ?? text.Text)!.IndexOf(selected, StringComparison.Ordinal);
            Assert.True(index >= 0);
            if (editor is not null) editor.Select(index, selected.Length);
            else
            {
                text.CaretIndex = index + selected.Length;
                text.SelectionStart = index;
                text.SelectionEnd = index + selected.Length;
            }

            int FirstVisible()
            {
                if (editor is null) return FirstVisibleRowNumber(text, viewer);
                var view = editor.TextArea.TextView;
                var line = view.GetDocumentLineByVisualTop(view.VerticalOffset);
                return FirstRowNumber(editor.Document.GetText(line.Offset, line.Length));
            }

            viewer.Offset = new Vector(0, backward ? viewer.Viewport.Height / 4 : viewer.ScrollBarMaximum.Y - viewer.Viewport.Height / 4);
            window.UpdateLayout();
            var before = FirstVisible();
            if (rewrite)
            {
                using var changed = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                changed.Position = oldPage.Rows[0].StartOffset;
                changed.WriteByte((byte)'!');
            }
            window.MouseWheel(point, new Vector(0, backward ? 1 : -1));
            await HeadlessTests.WaitForAsync(() => backward ? Page(log)!.StartOffset < oldPage.StartOffset : Page(log)!.NextOffset > oldPage.NextOffset);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            Assert.Equal(rewrite ? "" : selected, editor?.SelectedText ?? text.SelectedText);
            if (!rewrite) Assert.InRange(backward ? before - FirstVisible() : FirstVisible() - before, 0, 4);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task WheelStillScrollsTheLoadedPageWhenLookaheadRejectsAnAppend() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paused-edit.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 240).Select(row => $"row-{row:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, EditPages: true));
        try
        {
            var editor = PageEditor(log);
            var page = Page(log);
            await HeadlessTests.WaitForAsync(() => Field(log, "_logScrollViewer") is ScrollViewer { ScrollBarMaximum.Y: > 200 });
            var viewer = (ScrollViewer)Field(log, "_logScrollViewer");
            var point = editor.TranslatePoint(new Point(120, 80), window)!.Value;
            window.MouseMove(point);
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(point) is Visual hit && editor.IsVisualAncestorOf(hit));
            await File.AppendAllTextAsync(path, "external\n");
            await HeadlessTests.WaitForAsync(() =>
            {
                viewer.Offset = new Vector(0, viewer.ScrollBarMaximum.Y - viewer.Viewport.Height / 4);
                window.UpdateLayout();
                return viewer.ScrollBarMaximum.Y - viewer.Offset.Y <= viewer.Viewport.Height / 2;
            });
            var before = viewer.Offset.Y;
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy"));

            Assert.Same(page, Page(log));
            Assert.StartsWith("Не удалось загрузить страницу.", ((TextBlock)Field(log, "_statusLabel")).Text);
            Assert.True(viewer.Offset.Y > before, $"The viewport stayed at {before}.");
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PageSaveMovesTheWindowWhenTheEditedCaretExceedsItsLimit(bool byteLimit) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "oversized-edit.txt");
        var original = string.Concat(Enumerable.Range(1, 240).Select(row => $"row-{row:D4}\r\n"));
        await File.WriteAllTextAsync(path, original, Encoding.Unicode);
        var (window, log) = await ShowLogAsync(path, new LogTabState(WordWrap: false, AutoRefresh: false, EditPages: true));
        try
        {
            var editor = PageEditor(log);
            var oldLength = editor.Document.TextLength;
            var oldStart = Page(log)!.StartOffset;
            var extra = byteLimit
                ? string.Concat(Enumerable.Repeat(new string('я', 4_096) + "\n", LogDataReader.MaximumPageBytes / 8_192 + 1))
                : string.Concat(Enumerable.Repeat("extra\n", LogDataReader.MaximumPageSize));
            const string marker = "курсор🙂";
            var insertAt = editor.Document.GetLineByNumber(editor.Document.LineCount - 1).EndOffset;
            var addition = "\n" + extra + marker;
            editor.Document.Insert(insertAt, addition);
            editor.CaretOffset = insertAt + addition.Length;
            var expected = editor.Text + original[oldLength..];

            await log.SavePageEditAsync();

            Assert.False(log.HasPendingEdit);
            Assert.True(Page(log)!.StartOffset > oldStart);
            Assert.Equal(marker, editor.Document.GetText(editor.CaretOffset - marker.Length, marker.Length));
            Assert.Equal(expected, await File.ReadAllTextAsync(path));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PageSaveKeepsEditingWhenTheNewWindowStartsInsideAUtf16Pair(bool bigEndian) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "utf16-window.txt");
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true, throwOnInvalidBytes: true);
        const string original = "original\nsuffix\n";
        await File.WriteAllTextAsync(path, original, encoding);
        var (window, log) = await ShowLogAsync(path, new LogTabState(WordWrap: false, AutoRefresh: false, EditPages: true));
        try
        {
            var editor = PageEditor(log);
            var addition = string.Concat(Enumerable.Repeat("extra\n", LogDataReader.MaximumPageSize + 2))
                + "🙂" + new string('x', 65_535);
            editor.Document.Insert(0, addition);
            editor.CaretOffset = addition.Length;

            await log.SavePageEditAsync();

            Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(addition + original)), await File.ReadAllBytesAsync(path));
            Assert.True(editor.IsVisible);
            Assert.False(editor.IsReadOnly);
            Assert.False(log.HasPendingEdit);
            Assert.EndsWith(new string('x', 20), editor.Document.GetText(0, editor.CaretOffset));
            editor.TextArea.PerformTextInput("continued");
            await log.SavePageEditAsync();
            Assert.Equal(addition + "continued" + original, await File.ReadAllTextAsync(path, encoding));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task JumpToStartClearsSelectionFromTheOldLocation(bool editing) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "jump-selection.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 240).Select(row => $"row-{row:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, EditPages: editing));
        try
        {
            await InvokeTask(log, "GoToEndAsync");
            Assert.True(log.CurrentOffset > 0);
            var readOnly = (TextBox)Field(log, "_logText");
            var editor = editing ? PageEditor(log) : null;
            var startButton = (Button)Field(log, "_startButton");
            for (var jump = 0; jump < 2; jump++)
            {
                if (editor is not null) editor.Select(18, 8);
                else
                {
                    readOnly.CaretIndex = 28;
                    readOnly.SelectionStart = 20;
                    readOnly.SelectionEnd = 28;
                }
                Assert.NotEmpty(editor?.SelectedText ?? readOnly.SelectedText);

                startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 0 && !(bool)Field(log, "_busy"));
                Assert.StartsWith("row-0001", editor?.Text ?? readOnly.Text);
                Assert.Empty(editor?.SelectedText ?? readOnly.SelectedText);
                Assert.Equal(0, editor?.CaretOffset ?? readOnly.CaretIndex);
            }
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task RegularScrollContinuesAtTheNextChunk(bool dragThumb, bool wheelOnScrollbar) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "continuous.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 240).Select(row => $"row-{row:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            window.Width = 760;
            window.Height = 470;
            window.UpdateLayout();
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => Field(log, "_logScrollViewer") is ScrollViewer scroll
                && scroll.Viewport.Height > 0 && scroll.Extent.Height > scroll.Viewport.Height);
            var bar = (ScrollBar)Field(log, "_verticalLogScrollbar");
            await HeadlessTests.WaitForAsync(() => bar.Bounds.Width > 0 && bar.Bounds.Height > 0);
            Point WheelPosition() => wheelOnScrollbar
                ? bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2), window)!.Value
                : text.TranslatePoint(new Point(100, 80), window)!.Value;
            if (dragThumb)
            {
                var thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                await HeadlessTests.WaitForAsync(() => thumb.Bounds.Width > 0 && thumb.Bounds.Height > 0);
                Point ThumbCenter() => thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
                window.MouseMove(ThumbCenter());
                await HeadlessTests.WaitForAsync(() => window.InputHitTest(ThumbCenter()) is Visual hit
                    && (ReferenceEquals(hit, thumb) || thumb.IsVisualAncestorOf(hit)));
                var start = ThumbCenter();
                var bottom = bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height + 50), window)!.Value;
                window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
                window.MouseMove(bottom, RawInputModifiers.LeftMouseButton);
                window.MouseUp(bottom, MouseButton.Left, RawInputModifiers.None);
            }
            else
            {
                for (var i = 0; i < 60 && Page(log)?.NextOffset == 80 * 9; i++)
                {
                    window.MouseWheel(WheelPosition(), new Vector(0, -1));
                    await Task.Delay(12);
                }
            }
            await HeadlessTests.WaitForAsync(() => Page(log)?.NextOffset == 160 * 9);
            Assert.Contains("row-0080\r\nrow-0081", text.Text);
            Assert.EndsWith("row-0160", text.Text);
            var viewer = (ScrollViewer)Field(log, "_logScrollViewer");
            viewer.Offset = default;
            window.UpdateLayout();
            window.MouseWheel(WheelPosition(), new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset == 0 && viewer.Offset.Y > 1);
            Assert.StartsWith("row-0001", text.Text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task AppendingAtTheEndDoesNotShrinkTheScrolledLogWindow() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "smooth-live-scroll.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 140).Select(row => $"row-{row:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true));
        try
        {
            var text = (TextBox)Field(log, "_logText");
            var viewer = (ScrollViewer)Field(log, "_logScrollViewer");
            Point WheelPoint() => text.TranslatePoint(new Point(100, 80), window)!.Value;
            window.MouseMove(WheelPoint());
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(WheelPoint()) is Visual hit
                && text.IsVisualAncestorOf(hit) && viewer.ScrollBarMaximum.Y > 100);
            viewer.Offset = new Vector(0, viewer.ScrollBarMaximum.Y);
            window.UpdateLayout();
            window.MouseWheel(WheelPoint(), new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => Page(log) is { HasMore: false, Rows.Count: > 80 });

            var displayed = text.Text;
            var offset = viewer.Offset.Y;
            await File.AppendAllTextAsync(path, "row-0141\n");
            await HeadlessTests.WaitForAsync(() => Page(log)?.HasMore == true && log.FileLength == 141 * 9
                && !(bool)Field(log, "_busy"));
            Assert.Equal(displayed, text.Text);
            Assert.InRange(Math.Abs(viewer.Offset.Y - offset), 0, 1);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(44, false)]
    [InlineData(245, false)]
    [InlineData(245, true)]
    public Task EndPinsTheViewportAcrossAppendsUntilManualScrolling(int rows, bool dragThumb) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "tail.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, rows).Select(row => $"row-{row}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true));
        var refreshTimer = Assert.IsType<Avalonia.Threading.DispatcherTimer>(Field(log, "_refreshTimer"));
        refreshTimer.Stop();
        refreshTimer.Interval = TimeSpan.FromMilliseconds(50);
        refreshTimer.Start();
        try
        {
            var end = (ToggleButton)Field(log, "_endButton");
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => Field(log, "_logScrollViewer") is ScrollViewer viewer
                && viewer.ScrollBarMaximum.Y > 0 && end.IsEnabled && end.Bounds.Width > 0);
            var scroll = (ScrollViewer)Field(log, "_logScrollViewer");
            bool AtBottom() => scroll.ScrollBarMaximum.Y > 0 && Math.Abs(scroll.Offset.Y - scroll.ScrollBarMaximum.Y) <= 1;
            async Task ClickEndAsync()
            {
                Point Center() => end.TranslatePoint(new Point(end.Bounds.Width / 2, end.Bounds.Height / 2), window)!.Value;
                await HeadlessTests.WaitForAsync(() =>
                {
                    window.UpdateLayout();
                    window.MouseMove(Center());
                    return end.IsPointerOver;
                });
                var point = Center();
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }

            await ClickEndAsync();
            await HeadlessTests.WaitForAsync(() => log.CaptureState().FollowEnd && text.Text!.EndsWith($"row-{rows}") && AtBottom());
            await File.AppendAllTextAsync(path, "first append\n");
            await HeadlessTests.WaitForAsync(() => text.Text!.EndsWith("first append") && AtBottom());
            Assert.True(end.IsChecked);
            await File.AppendAllTextAsync(path, "second append\n");
            await HeadlessTests.WaitForAsync(() => text.Text!.EndsWith("second append") && AtBottom());

            if (dragThumb)
            {
                var scrollbar = (ScrollBar)Field(log, "_verticalLogScrollbar");
                var thumb = scrollbar.GetVisualDescendants().OfType<Thumb>().Single();
                Point Center() => thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
                await HeadlessTests.WaitForAsync(() => { window.MouseMove(Center()); return thumb.IsPointerOver; });
                var start = Center();
                var up = start - new Vector(0, 45);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(up, RawInputModifiers.LeftMouseButton);
                window.MouseUp(up, MouseButton.Left);
            }
            else
            {
                var pointer = text.TranslatePoint(new Point(90, 70), window)!.Value;
                window.MouseWheel(pointer, new Vector(0, 2));
            }
            await HeadlessTests.WaitForAsync(() => end.IsChecked == false && !AtBottom());
            var offset = log.CurrentOffset;
            var y = scroll.Offset.Y;
            await File.AppendAllTextAsync(path, "third append\n");
            var length = new FileInfo(path).Length;
            await HeadlessTests.WaitForAsync(() => log.FileLength == length && !(bool)Field(log, "_busy"));
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => window.UpdateLayout(), Avalonia.Threading.DispatcherPriority.Background);
            Assert.Equal(offset, log.CurrentOffset);
            Assert.InRange(Math.Abs(scroll.Offset.Y - y), 0, 1);
            Assert.False(log.CaptureState().FollowEnd);

            text.Focus();
            window.KeyPress(Key.End, RawInputModifiers.Control, PhysicalKey.End, "");
            window.KeyRelease(Key.End, RawInputModifiers.Control, PhysicalKey.End, "");
            await HeadlessTests.WaitForAsync(() => end.IsChecked == true && text.Text!.EndsWith("third append") && AtBottom() && end.IsEnabled);
            await ClickEndAsync();
            await HeadlessTests.WaitForAsync(() => end.IsChecked == false);
            Assert.True(AtBottom());
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task PageEditPreservesTheBomAndSurroundingPagesAndRejectsExternalChanges() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "edit.log");
        const string row = "old\r\n";
        var old = string.Concat(Enumerable.Repeat(row, 200));
        await File.WriteAllTextAsync(path, old, new UTF8Encoding(true));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "TogglePageEditAsync");
            var next = (Button)Field(log, "_nextButton");
            Assert.True(next.IsEnabled);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 3 + 80L * row.Length);
            Assert.False(log.IsReadOnly);
            var text = PageEditor(log);
            Assert.Equal(string.Concat(Enumerable.Repeat(row, 80)), text.Text);
            const string replacement = "страница 🚀\r\n";
            text.Text = replacement;
            Assert.True(log.HasPendingEdit);
            Assert.False(next.IsEnabled);
            await log.SavePageEditAsync();
            Assert.True(log.IsReadOnly);
            var expected = old[..(80 * row.Length)] + replacement + old[(160 * row.Length)..];
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(new UTF8Encoding(true).GetPreamble(), bytes[..3]);
            Assert.Equal(expected, Encoding.UTF8.GetString(bytes.AsSpan(3)));

            await InvokeTask(log, "TogglePageEditAsync");
            text.Text = "local change";
            await File.AppendAllTextAsync(path, "external\r\n");
            await log.SavePageEditAsync();
            Assert.True(log.HasPendingEdit);
            Assert.Equal("local change", text.Text);
            Assert.EndsWith("external\r\n", await File.ReadAllTextAsync(path));
            Assert.Contains("измени", log.StatusText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task EditableLogNavigatesAcrossPagesAndShowsTheSamePageAfterAnAppend() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "editable-navigation.log");
        var rowLength = "row-000001\n".Length;
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 120_000).Select(row => $"row-{row:D6}\n")));
        var window = new MainWindow { Width = 900, Height = 700 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = Assert.IsType<LogView>(ActiveLog(window));
            await log.InitialPageLoad;
            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            var minimap = (Control)Field(log, "_minimap");
            var target = minimap.TranslatePoint(new Point(minimap.Bounds.Width / 2, minimap.Bounds.Height * .9), window)!.Value;
            window.MouseDown(target, MouseButton.Left);
            window.MouseUp(target, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset >= 100_000L * rowLength);
            var jumped = log.CurrentOffset!.Value;
            var margin = editor.TextArea.LeftMargins.OfType<GroupedLineNumberMargin>().Single();
            await HeadlessTests.WaitForAsync(() => margin.FirstLineNumber == jumped / rowLength + 1);
            Assert.StartsWith($"row-{jumped / rowLength + 1:D6}", editor.Text);

            var scroll = editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.Offset = default;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            var pointer = editor.TranslatePoint(new Point(120, 60), window)!.Value;
            window.MouseMove(pointer);
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy") && scroll.Viewport.Height > 0
                && window.InputHitTest(pointer) is Visual hit && editor.IsVisualAncestorOf(hit));
            window.MouseWheel(pointer, new Vector(0, 1));
            var pageBytes = LogDataReader.DefaultPageSize * rowLength;
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset == jumped - pageBytes && scroll.Offset.Y > 0);

            // AvaloniaEdit shares its default key bindings across headless dispatchers.
            var selectionKey = new KeyEventArgs { Key = Key.End, KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift };
            typeof(LogView).GetMethod("OnLogKeyDown", Private)!.Invoke(log, [editor.TextArea, selectionKey]);
            Assert.False(selectionKey.Handled);

            Assert.True(editor.TextArea.Focus());
            window.KeyPress(Key.End, RawInputModifiers.Control, PhysicalKey.End, "");
            window.KeyRelease(Key.End, RawInputModifiers.Control, PhysicalKey.End, "");
            await HeadlessTests.WaitForAsync(() => editor.Text.EndsWith("row-120000\n", StringComparison.Ordinal)
                && scroll.Offset.Y > 0 && Math.Abs(scroll.Offset.Y - scroll.ScrollBarMaximum.Y) <= 1);
            Assert.Equal(editor.Document.TextLength, editor.CaretOffset);
            Assert.False(log.CaptureState().FollowEnd);

            var tail = log.CurrentOffset!.Value;
            window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
            window.KeyRelease(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset == tail - pageBytes);
            var firstRow = editor.Text[..(rowLength - 1)];
            await File.AppendAllTextAsync(path, "appended\n");
            var readOnly = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => log.IsReadOnly && readOnly.Text?.StartsWith(firstRow, StringComparison.Ordinal) == true);
            Assert.Equal(tail - pageBytes, log.CurrentOffset);
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Theory]
    [InlineData(Key.Home, PhysicalKey.Home)]
    [InlineData(Key.End, PhysicalKey.End)]
    public Task EditableLogShortcutsMoveTheCaretOnTheSamePage(Key key, PhysicalKey physicalKey) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "single-page.log");
        const string original = "first\r\nsecond\r\nlast";
        await File.WriteAllTextAsync(path, original);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            Assert.True(editor.TextArea.Focus());
            editor.Select(1, 2);

            window.KeyPress(key, RawInputModifiers.Control, physicalKey, "");
            window.KeyRelease(key, RawInputModifiers.Control, physicalKey, "");
            Assert.Equal(key == Key.End ? original.Length : 0, editor.CaretOffset);
            Assert.Equal(0, editor.SelectionLength);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task EditableLogLeavesPageKeysToTheEditorWhenThereIsNoAdjacentPage() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "single-page.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("log row\r\n", 60)), new UTF8Encoding(true));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            Assert.False(log.IsReadOnly);

            // AvaloniaEdit shares its default key bindings across headless dispatchers.
            foreach (var key in new[] { Key.PageUp, Key.PageDown })
            {
                var args = new KeyEventArgs { Key = key };
                typeof(LogView).GetMethod("OnLogKeyDown", Private)!.Invoke(log, [editor.TextArea, args]);
                Assert.False(args.Handled);
            }
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task FailedBackNavigationKeepsTheOriginalPageInHistory() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "back-history.log");
        const string row = "log row\n";
        var middle = 200L * row.Length;
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(row, 400)));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "TogglePageEditAsync");
            ((Button)Field(log, "_middleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset == middle);
            await File.AppendAllTextAsync(path, "appended\n");

            var back = (Button)Field(log, "_previousButton");
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => back.IsEnabled
                && log.StatusText.StartsWith("Не удалось загрузить страницу.", StringComparison.Ordinal));
            Assert.Equal(middle, log.CurrentOffset);

            await InvokeTask(log, "TogglePageEditAsync");
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset != middle);
            Assert.Equal(0L, log.CurrentOffset);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task LogSelectionCanBeCopiedWhileReadOnly() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "select.log");
        await File.WriteAllTextAsync(path, "first selection line\nsecond line");
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        await InvokeTask(window, "OpenPathAsync", path, true, null);
        var log = (LogView)ActiveLog(window);
        try
        {
            var text = (TextBox)Field(log, "_logText");
            Assert.True(text.IsReadOnly);
            await HeadlessTests.WaitForAsync(() => text.Text?.StartsWith("first", StringComparison.Ordinal) == true);
            text.Focus();
            text.SelectionStart = 0;
            text.SelectionEnd = 5;
            Assert.Equal("first", SelectedText(text));
            window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
            window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
            var clipboard = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(clipboard);
            Assert.Equal("first", await clipboard.TryGetTextAsync());
            Assert.True(text.IsReadOnly);
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Fact]
    public Task InlineLevelFilterPreservesTheUnderlyingPageAndReturnsToItWhenReset() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "inline-levels.log");
        var original = string.Concat(Enumerable.Range(0, 240).Select(row => row % 2 == 0
            ? $"Fatal fatal-row-{row:D3}\n" : $"Info info-row-{row:D3}\n"));
        await File.WriteAllTextAsync(path, original);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "NavigateAsync", 0L, true);
            await InvokeTask(log, "TogglePageEditAsync");
            var source = PageEditor(log);
            var scrollbar = (ScrollBar)Field(log, "_verticalLogScrollbar");
            await HeadlessTests.WaitForAsync(() => Field(log, "_logScrollViewer") is ScrollViewer scroll
                && source.IsVisualAncestorOf(scroll));
            Assert.Equal(ScrollBarVisibility.Hidden, source.VerticalScrollBarVisibility);
            var originalPage = source.Text;
            source.Select(0, Math.Min(5, source.Text.Length));
            var originalSelection = source.SelectedText;
            var pageOffset = Page(log)!.StartOffset;

            await InvokeTask(log, "ShowLevelFilterAsync");
            var filterPanel = (LogLevelFilterPanel)Field(log, "_levelFilter")!;
            Assert.True(filterPanel.IsVisible);
            Assert.Equal(pageOffset, Page(log)!.StartOffset);
            Assert.True(source.IsVisible);
            Assert.Equal(originalPage, source.Text);
            Assert.Equal(originalSelection, source.SelectedText);
            Assert.False(log.IsReadOnly);

            filterPanel.SetLevels(LogLevel.Fatal);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Fatal fatal-row-000", StringComparison.Ordinal) == true);
            Assert.False(scrollbar.IsEffectivelyVisible);
            Assert.DoesNotContain("Info info-row-", filtered.Text);
            Assert.False(source.IsEffectivelyVisible);
            Assert.Equal(originalPage, source.Text);

            ((Button)Field(log, "_levelFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => !filterPanel.IsVisible && source.IsEffectivelyVisible);
            Assert.True(scrollbar.IsEffectivelyVisible);
            Assert.Equal(pageOffset, Page(log)!.StartOffset);
            Assert.Equal(originalPage, source.Text);
            Assert.Equal(originalSelection, source.SelectedText);

            Assert.False(filterPanel.IsVisible);
            Assert.Equal(originalPage, source.Text);
            Assert.False(log.IsReadOnly);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task PausedTxtLogKeepsSourceLineNumbersAndNavigatesWithFilteredMinimap() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "inline-levels-live.txt");
        var original = string.Concat(Enumerable.Range(1, 160).Select(row =>
            $"[{(row % 2 == 0 ? "ERR" : "INF")}] row-{row:D4}\n"));
        await File.WriteAllTextAsync(path, original, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true));
        try
        {
            var source = (TextBox)Field(log, "_logText");
            source.SelectAll();
            var sourceSelection = SelectedText(source);
            var sourcePage = Page(log);
            var pause = (Button)Field(log, "_pauseButton");
            pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Продолжить", pause.Content);
            await WriteAppend(path, Encoding.UTF8.GetBytes("[ERR] appended while paused\n"));

            await InvokeTask(log, "ShowLevelFilterAsync");
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter");
            panel.SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            var gutter = (TextBlock)Field(log, "_lineGutterText");
            var gutterScroll = (ScrollViewer)Field(log, "_lineGutterScrollViewer");
            var minimap = (LogView.LogMinimap)Field(log, "_minimap");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("row-0160", StringComparison.Ordinal) == true
                && minimap.Bounds.Height > 100);
            Assert.True(gutter.IsEffectivelyVisible);
            Assert.True(minimap.IsEffectivelyVisible);
            Assert.DoesNotContain("[INF]", filtered.Text);
            Assert.DoesNotContain("appended while paused", filtered.Text);
            Assert.Equal(new[] { "2", "4", "6" }, gutter.Text!.Split(Environment.NewLine).Take(3));

            var scroll = Assert.Single(filtered.GetVisualDescendants().OfType<ScrollViewer>());
            await HeadlessTests.WaitForAsync(() => scroll.ScrollBarMaximum.Y > 96);
            window.UpdateLayout();
            scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
            window.UpdateLayout();
            try
            {
                await HeadlessTests.WaitForAsync(() => Math.Abs(gutterScroll.Offset.Y - scroll.Offset.Y) < 1);
            }
            catch (OperationCanceledException)
            {
                var labelCount = gutter.Text?.Split(Environment.NewLine).Length;
                Assert.Fail($"Text scroll {scroll.Offset.Y}/{scroll.ScrollBarMaximum.Y}, gutter scroll {gutterScroll.Offset.Y}/{gutterScroll.ScrollBarMaximum.Y}, gutter extent {gutterScroll.Extent.Height}, gutter viewport {gutterScroll.Viewport.Height}, labels {labelCount}.");
            }
            scroll.Offset = default;
            window.UpdateLayout();

            var firstMarker = minimap.ViewportMarker;
            Point MinimapPoint() => minimap.TranslatePoint(
                new Point(minimap.Bounds.Width / 2, minimap.Bounds.Height * .75), window)!.Value;
            await HeadlessTests.WaitForAsync(() => ReferenceEquals(window.InputHitTest(MinimapPoint()), minimap));
            var target = MinimapPoint();
            window.MouseMove(target);
            window.MouseDown(target, MouseButton.Left);
            Assert.True((bool)Field(log, "_minimapDragging"));
            window.MouseUp(target, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(filtered.Text) > 2);
            var firstRow = FirstRowNumber(filtered.Text);
            Assert.InRange(firstRow, 112, 128);
            Assert.Equal(firstRow.ToString(), gutter.Text!.Split(Environment.NewLine)[0]);
            Assert.True(minimap.ViewportMarker.Y > firstMarker.Y);
            Assert.DoesNotContain("appended while paused", filtered.Text);
            Assert.Same(sourcePage, Page(log));

            pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("appended while paused", StringComparison.Ordinal) == true);
            Assert.EndsWith(Environment.NewLine + "161", gutter.Text);

            panel.SetLevels(LogLevel.All);
            await HeadlessTests.WaitForAsync(() => source.IsEffectivelyVisible);
            Assert.Equal(sourceSelection, SelectedText(source));
            Assert.True(gutter.IsEffectivelyVisible);
            Assert.True(minimap.IsEffectivelyVisible);
            Assert.StartsWith("1" + Environment.NewLine, gutter.Text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FilteredMinimapMarksVisibleSourceRowsWhenScrollingWithinOnePage(bool wrap) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "uneven-levels.log");
        var body = wrap ? new string('x', 240) + " " : "";
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(0, 1000).Select(row =>
            $"{(row < 42 || row >= 945 ? "Error" : "Info ")} {body}row-{row:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            log.WordWrap = wrap;
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            var minimap = (LogView.LogMinimap)Field(log, "_minimap");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("row-0999", StringComparison.Ordinal) == true);
            var scroll = Assert.Single(filtered.GetVisualDescendants().OfType<ScrollViewer>());
            await HeadlessTests.WaitForAsync(() => minimap.Bounds.Height > 100 && scroll.ScrollBarMaximum.Y > 200);
            window.UpdateLayout();
            if (wrap)
                Assert.True(Assert.Single(filtered.GetVisualDescendants().OfType<TextPresenter>()).TextLayout.TextLines.Count > 97);
            var text = filtered.Text;

            Assert.InRange(minimap.ViewportMarker.Bottom / minimap.Bounds.Height, 0.01, 0.2);
            scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
            window.UpdateLayout();
            Assert.InRange(minimap.ViewportMarker.Y / minimap.Bounds.Height, 0.85, 1);
            Assert.Equal(text, filtered.Text); // No new filter page was loaded.

            scroll.Offset = default;
            window.UpdateLayout();
            Assert.InRange(minimap.ViewportMarker.Bottom / minimap.Bounds.Height, 0.01, 0.2);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task InlineLevelFilterCannotOpenWhilePageHasPendingEdits() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "inline-levels-pending.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(0, 100).Select(row => $"Info row-{row:D3}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "TogglePageEditAsync");
            var source = PageEditor(log);
            source.Text = "pending edit";
            Assert.True(log.HasPendingEdit);
            Assert.False(log.CanFilterLevels);
            await InvokeTask(log, "ShowLevelFilterAsync");
            Assert.False(((LogLevelFilterPanel)Field(log, "_levelFilter")!).IsVisible);
            Assert.Equal("pending edit", source.Text);
            Assert.False(log.IsReadOnly);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task FilteredMinimapWheelScrollsInsideTheCurrentPage() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "filtered-wheel.log");
        var contents = string.Concat(Enumerable.Range(0, 480).Select(row =>
            row % 2 == 0 ? $"Error row-{row:D4}\n" : $"Info row-{row:D4}\n"));
        await File.WriteAllTextAsync(path, contents);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            var minimap = (LogView.LogMinimap)Field(log, "_minimap");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Error row-000", StringComparison.Ordinal) == true
                && minimap.Bounds.Height > 100);
            var origin = minimap.TranslatePoint(new Point(0, 0), window) ?? throw new InvalidOperationException("Minimap is not attached.");
            var point = origin + new Point(minimap.Bounds.Width / 2, minimap.Bounds.Height / 2);
            await HeadlessTests.WaitForAsync(() => Field(log, "_filteredLogScrollViewer") is ScrollViewer { ScrollBarMaximum.Y: > 100 });
            var scroll = (ScrollViewer)Field(log, "_filteredLogScrollViewer");

            var firstPage = filtered.Text;
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > 0);
            var firstY = scroll.Offset.Y;
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > firstY);
            window.MouseWheel(point, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => Math.Abs(scroll.Offset.Y - firstY) < 1);
            Assert.Equal(firstPage, filtered.Text);

            scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
            window.UpdateLayout();
            var beforeBoundary = FirstVisibleRowNumber(filtered, scroll);
            window.MouseWheel(point, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("row-0398", StringComparison.Ordinal) == true
                && FirstVisibleRowNumber(filtered, scroll) >= beforeBoundary);
            Assert.InRange(FirstVisibleRowNumber(filtered, scroll) - beforeBoundary, 0, 8);
            var back = (Button)Field(log, "_previousButton");
            Assert.True(back.IsEnabled);
            Assert.NotEqual("Страница 1", ((TextBlock)Field(log, "_filterStatus")).Text);
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Error row-0000") == true && !back.IsEnabled);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task WheelLoadsNearbyEarlierMatchesAfterAFilteredMinimapJump() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "filtered-jump-wheel.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 1000).Select(n =>
            $"[{(n % 5 == 0 ? "ERR" : "INF")}] row-{n:D4}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            window.Height = 420;
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var text = (TextBox)Field(log, "_filteredLogText");
            var minimap = (Control)Field(log, "_minimap");
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) == 5 && minimap.Bounds.Height > 100);
            Point Target() => minimap.TranslatePoint(new Point(minimap.Bounds.Width / 2, minimap.Bounds.Height * .9), window)!.Value;
            window.MouseMove(Target());
            await HeadlessTests.WaitForAsync(() => ReferenceEquals(window.InputHitTest(Target()), minimap));
            var point = Target();
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) >= 895);
            var target = FirstRowNumber(text.Text);
            var scroll = (ScrollViewer)Field(log, "_filteredLogScrollViewer");
            var wheel = text.TranslatePoint(new Point(100, 80), window)!.Value;
            window.MouseMove(wheel);
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(wheel) is Visual hit && text.IsVisualAncestorOf(hit));
            window.MouseWheel(wheel, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) < target && FirstRowNumber(text.Text) > 0
                && scroll.Offset.Y > 0);
            Assert.Contains($"row-{target - 5:D4}{Environment.NewLine}[ERR] row-{target:D4}", text.Text);
            Assert.DoesNotContain("[INF]", text.Text);
            Assert.True(FirstRowNumber(text.Text) > 5);
            Assert.InRange(target - FirstVisibleRowNumber(text, scroll), 0, 20);
            var gutter = (TextBlock)Field(log, "_lineGutterText");
            Assert.StartsWith(FirstRowNumber(text.Text) + Environment.NewLine, gutter.Text);
            var back = (Button)Field(log, "_previousButton");
            var afterWheel = FirstRowNumber(text.Text);
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) > 0 && FirstRowNumber(text.Text) < afterWheel);
            Assert.InRange(afterWheel - FirstRowNumber(text.Text), 5, 5 * LogLevelFilter.PageRows);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task FilteredMinimapJumpToNoMatchesCanReturnToPreviousResults() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "filtered-empty-jump.log");
        var contents = string.Concat(Enumerable.Range(0, 480).Select(row =>
            row < 240 ? $"Error row-{row:D4}\n" : $"Info row-{row:D4}\n"));
        await File.WriteAllTextAsync(path, contents);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            var minimap = (LogView.LogMinimap)Field(log, "_minimap");
            var previous = (Button)Field(log, "_previousButton");
            var next = (Button)Field(log, "_nextButton");
            var status = (TextBlock)Field(log, "_filterStatus");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Error row-000", StringComparison.Ordinal) == true
                && minimap.Bounds.Height > 100 && next.IsEnabled);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Error row-0100", StringComparison.Ordinal) == true
                && previous.IsEnabled);

            bool? backEnabledWhileClearing = null;
            filtered.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty && string.IsNullOrEmpty(filtered.Text))
                    backEnabledWhileClearing ??= previous.IsEnabled;
            };
            var origin = minimap.TranslatePoint(new Point(0, 0), window) ?? throw new InvalidOperationException("Minimap is not attached.");
            var target = origin + new Point(minimap.Bounds.Width / 2, minimap.Bounds.Height * .9);
            window.MouseDown(target, MouseButton.Left);
            window.MouseUp(target, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => status.Text == "Совпадений нет" && previous.IsEnabled);
            Assert.False(backEnabledWhileClearing);
            Assert.Empty(filtered.Text ?? string.Empty);

            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.StartsWith("Error row-0100", StringComparison.Ordinal) == true);

            window.MouseDown(target, MouseButton.Left);
            window.MouseUp(target, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => status.Text == "Совпадений нет");
            window.MouseWheel(target, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("Error row-0239", StringComparison.Ordinal) == true);
            Assert.Equal(140, FirstRowNumber(filtered.Text));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task PageEditingClosesAnActiveLevelFilterBeforeShowingTheEditor() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "edit-filtered-page.log");
        await File.WriteAllTextAsync(path, "Info ordinary\nError editable\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => filtered.Text == "Error editable");
            Assert.True(filtered.IsEffectivelyVisible);

            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            var filterViewport = (Control)Field(log, "_levelFilterViewport");
            await HeadlessTests.WaitForAsync(() => Field(log, "_pageEdit") is not null
                && !filterViewport.IsVisible && editor.IsEffectivelyVisible);
            Assert.Equal("Info ordinary\nError editable\n", editor.Text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FollowControlIsDisabledWhileFilteredAndRestoredWithoutChangingItsState(bool followEnd) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "inline-levels-follow.log");
        await File.WriteAllTextAsync(path, "Info first\nError second\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, FollowEnd: followEnd));
        try
        {
            var follow = (ToggleButton)Field(log, "_endButton");
            Assert.Equal(followEnd, follow.IsChecked);

            await InvokeTask(log, "ShowLevelFilterAsync");
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter")!;
            panel.SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => !follow.IsEnabled
                && ((TextBox)Field(log, "_filteredLogText")).Text == "Error second");
            Assert.Equal(followEnd, follow.IsChecked);

            panel.SetLevels(LogLevel.All);
            await HeadlessTests.WaitForAsync(() => follow.IsEnabled);
            Assert.Equal(followEnd, follow.IsChecked);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task InlineLevelFilterRefreshesAfterAnErrorIsAppended() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "inline-levels-refresh.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(0, 120).Select(row => $"Info row-{row:D3}\n")));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true));
        try
        {
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")!).SetLevels(LogLevel.Error);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => Field(log, "_filterReading") is null
                && ((TextBlock)Field(log, "_filterStatus")).Text == "Совпадений нет");
            await WriteAppend(path, Encoding.UTF8.GetBytes("Error appended while filtered\n"));
            await HeadlessTests.WaitForAsync(() => filtered.Text?.Contains("Error appended while filtered", StringComparison.Ordinal) == true);
            Assert.DoesNotContain("Info row-", filtered.Text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task WrappedConsoleRecordKeepsOneNumberAndItsLevelAcrossFrames() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "console-wrap.log");
        const string header = "2026-11-25 12:00:00.0000 WARN: ";
        var firstPart = header + new string('x', 240) + " registered for ID";
        const string tail = "101; requested ID is 102";
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        await using var writer = new StreamWriter(file);
        var (_, pendingJoin) = await ConsoleCapture.CopyFrameAsync(new StringReader(firstPart + " \0"), writer, 1, 1024, default);

        var (window, log) = await ShowLogAsync(path, new LogTabState(WordWrap: true));
        try
        {
            await InvokeTask(log, "ShowLevelFilterAsync");
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter");
            panel.SetLevels(LogLevel.Warning);
            var filtered = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => filtered.Text == firstPart);
            await ConsoleCapture.CopyFrameAsync(new StringReader($"{tail}\n[ERR] skip\n[WARN] next"), writer, 3, 1024, default, pendingJoin);

            var gutter = (TextBlock)Field(log, "_lineGutterText");
            await HeadlessTests.WaitForAsync(() => filtered.Text?.EndsWith("[WARN] next", StringComparison.Ordinal) == true
                && gutter.Text?.EndsWith("3", StringComparison.Ordinal) == true);
            Assert.Equal(firstPart + " " + tail + Environment.NewLine + "[WARN] next", filtered.Text);
            Assert.Equal("Строк на странице · 3", ((TextBlock)Field(log, "_countLabel")).Text);
            var labels = gutter.Text!.Split(Environment.NewLine, StringSplitOptions.None);
            Assert.True(labels.Length > 2);
            Assert.Equal("1", labels[0]);
            Assert.Equal("3", labels[^1]);
            Assert.All(labels[1..^1], label => Assert.Empty(label));

            panel.SetLevels(LogLevel.Other);
            await HeadlessTests.WaitForAsync(() => ((TextBlock)Field(log, "_filterStatus")).Text == "Совпадений нет");
            Assert.Empty(filtered.Text!);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task AppendDoesNotCancelAFilterScanAndTheNextScanKeepsThePagePrefix() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "filter-live.log");
        var text = "Error first\n" + string.Concat(Enumerable.Repeat("Info ordinary\n", 300)) + "Error half";
        await File.WriteAllTextAsync(path, text);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true));
        try
        {
            await log.InitialPageLoad;
            await InvokeTask(log, "ShowLevelFilterAsync");
            ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            var activeScan = Assert.IsType<CancellationTokenSource>(Field(log, "_filterReading"));
            File.AppendAllText(path, " line\nError new\n");
            typeof(LogView).GetMethod("OnRefreshTimerTick", Private)!.Invoke(log, [null, EventArgs.Empty]);
            Assert.Same(activeScan, Field(log, "_filterReading"));
            Assert.False(activeScan.IsCancellationRequested);

            var filtered = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => Field(log, "_filterReading") is null
                && filtered.Text?.EndsWith("Error new", StringComparison.Ordinal) == true);
            Assert.Equal(new[] { "Error first", "Error half line", "Error new" },
                filtered.Text!.Split(["\r\n", "\n"], StringSplitOptions.None));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData("first\r\nlast", 11, "first", "last")]
    [InlineData("first\r\n\r\nlast", 7, "first\r\nlast", "\r\n")]
    public Task CtrlXInWritablePageEditorCutsTheCurrentLineAndUndoRestoresIt(string original, int caret, string expected, string cut) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "cut-page.log");
        await File.WriteAllTextAsync(path, original);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            var text = (TextBox)Field(log, "_logText");
            text.CaretIndex = caret;
            window.KeyPress(Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            window.KeyRelease(Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            Assert.Equal(original, text.Text);

            await InvokeTask(log, "TogglePageEditAsync");
            Assert.False(log.IsReadOnly);
            var pageEditor = PageEditor(log);
            pageEditor.CaretOffset = caret;
            window.KeyPress(Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            window.KeyRelease(Key.X, RawInputModifiers.Control, PhysicalKey.X, "x");
            await HeadlessTests.WaitForAsync(() => pageEditor.Text == expected);
            var clipboard = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(clipboard);
            Assert.Equal(cut, await clipboard.TryGetTextAsync());

            pageEditor.Undo();
            Assert.Equal(original, pageEditor.Text);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task EditingADraftPublishesANewRecoveryAndCopyLivesInTabMenu() => HeadlessTests.RunAsync(async profile =>
    {
        const string row = "draft row\n";
        const int count = 55_000;
        var before = string.Concat(Enumerable.Repeat(row, count));
        var storage = StorageService.OpenForTesting(profile);
        var draft = new SessionTab(3, null, TextEncodingKind.Utf8, LineCount: count) { DraftOffset = 0 };
        var original = Assert.Single((await storage.SaveSessionAsync(new SessionState([draft]),
            new Dictionary<long, string> { [draft.Id] = before })).Tabs);
        var window = new MainWindow();
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var log = Assert.IsType<LogView>(ActiveLog(window));
            await HeadlessTests.WaitForAsync(() => Page(log) is not null && !(bool)Field(log, "_busy"));
            var tab = (TabItem)Active(window).GetType().GetProperty("Item")!.GetValue(Active(window))!;
            Assert.Same(log, tab.Content);
            Assert.Contains(HeadlessTests.TabCommands(tab).Items.OfType<MenuItem>(), item => Equals(item.Header, "Сохранить копию…"));

            Assert.False(log.IsReadOnly);
            Assert.False(((Button)Field(log, "_editPageButton")).IsVisible);
            var next = (Button)Field(log, "_nextButton");
            Assert.True(next.IsEnabled);
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 80 * row.Length);
            Assert.False(log.IsReadOnly);
            ((Button)Field(log, "_startButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 0);
            PageEditor(log).Text = "updated draft\n";
            await HeadlessTests.WaitForAsync(() => !next.IsEnabled);
            await log.SavePageEditAsync();
            var editedLog = Assert.IsType<LogView>(ActiveLog(window));
            Assert.NotSame(log, editedLog);
            await editedLog.InitialPageLoad;
            Assert.False(editedLog.IsReadOnly);
            var saved = Assert.Single((await storage.LoadSessionAsync())!.Tabs);
            Assert.NotEqual(original.DraftSha256, saved.DraftSha256);
            var edited = "updated draft\n" + before[(80 * row.Length)..];
            Assert.Equal(edited, await File.ReadAllTextAsync(storage.GetDraftPath(saved)!));
            Assert.Equal(before, await File.ReadAllTextAsync(storage.GetDraftPath(original)!));
        }
        finally
        {
            if ((bool)Field(window, "_restoreFinished") && ActiveLog(window) is LogView { IsReadOnly: false } editor)
                await InvokeTask(editor, "EndPageEditAsync", [null]);
            await CloseMainWindowAsync(window);
        }
    });

    [Fact]
    public Task LongLineFragmentsKeepOneGutterNumberAndPreserveFollowingLines() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-line.log");
        var longLine = new string('x', 20_000);
        await File.WriteAllTextAsync(path, longLine + "\r\nsecond\r\nthird\r\n");
        var window = new MainWindow();
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = ActiveLog(window);
            await HeadlessTests.WaitForAsync(() => Page(log) is not null && !(bool)Field(log, "_busy"));
            var gutter = (TextBlock)Field(log, "_lineGutterText");
            Assert.Equal(new[] { "1", "2", "3" }, gutter.Text?.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.Equal("Строки 1–3", ((TextBlock)Field(log, "_lineNumberLabel")).Text);
            Assert.Equal(string.Join(Environment.NewLine, longLine, "second", "third"), ((TextBox)Field(log, "_logText")).Text);
        }
        finally
        {
            await CloseMainWindowAsync(window);
        }
    });

    [Fact]
    public async Task CompactLogKeepsThreeRowsVisibleWithSearchResultsAt760By360()
    {
        await HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "compact.log");
            var rows = Enumerable.Range(1, 96).Select(row => row % 12 == 0
                ? $"2026-11-19 12:{row / 60:D2}:{row % 60:D2}.000 ERROR needle id={row:D3}"
                : $"2026-11-19 12:{row / 60:D2}:{row % 60:D2}.000 INFO request completed id={row:D3}");
            await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, rows) + Environment.NewLine);

            var window = new MainWindow { Width = 760, Height = 360 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = ActiveLog(window);
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => Page(log) is not null && !(bool)Field(log, "_busy"));

            try
            {
                log.GetType().GetMethod("FocusSearch")!.Invoke(log, null);
                ((TextBox)Field(log, "_searchBox")).Text = "needle";
                await InvokeTask(log, "SearchAsync", false, false);
                await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")
                    && ((System.Collections.ICollection)Field(log, "_searchResults")).Count == 8);
                await HeadlessTests.WaitForAsync(() => text.Bounds.Height > 0);

                _output.WriteLine($"Compact log viewport at 760×360 with search: {text.Bounds.Height:0.#}px.");
                Assert.True(text.Bounds.Height >= 58,
                    $"Expected at least about three 12px text rows, but the log viewport is {text.Bounds.Height:0.#}px high.");
            }
            finally
            {
                await CloseMainWindowAsync(window);
            }
        });
    }

    [Fact]
    public Task LogSearchSeedsSelectionAndFindsAutomaticallyWithCollapsibleResults() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "auto-search.log");
        const string query = " needle ";
        await File.WriteAllTextAsync(path, "row needle one\nother\nrow needle two\n");
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        try
        {
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = Assert.IsType<LogView>(ActiveLog(window));
            await log.InitialPageLoad;
            var text = (TextBox)Field(log, "_logText");
            text.SelectionStart = 3;
            text.SelectionEnd = 3 + query.Length;
            log.FocusSearch();
            Assert.Equal(query, ((TextBox)Field(log, "_searchBox")).Text);
            var results = (StackPanel)Field(log, "_searchResultButtons");
            await HeadlessTests.WaitForAsync(() => results.Children.Count == 2);

            var toggle = Assert.Single(log.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == "Скрыть список результатов");
            var scroll = Assert.Single(log.GetVisualDescendants().OfType<ScrollViewer>(),
                viewer => ReferenceEquals(viewer.Content, results));
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(scroll.IsVisible);
            Assert.Equal(2, results.Children.Count);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(scroll.IsVisible);
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Fact]
    public Task LogSearchKeepsLevelFilterAcrossResultBatchesAndPageJumps() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "level-search.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("INFO needle-hidden\n", 40)
            .Concat(Enumerable.Repeat("ERROR needle-first\n", 32))
            .Concat(Enumerable.Repeat("ERROR filler\n", 120))));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await log.ShowLevelFilterAsync();
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter");
            panel.SetLevels(LogLevel.Error);
            var text = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => text.Text?.StartsWith("ERROR needle-first", StringComparison.Ordinal) == true);

            var longLine = "ERROR " + new string('x', LogDataReader.DefaultPageBytes + 1) + " needle-last";
            await File.AppendAllTextAsync(path, longLine + "\n");
            text.SelectionStart = "ERROR ".Length;
            text.SelectionEnd = text.SelectionStart + "needle".Length;
            var openSearch = (Button)Field(log, "_openSearchButton");
            Assert.True(openSearch.IsEnabled);
            openSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var input = (TextBox)Field(log, "_searchBox");
            Assert.Equal("needle", input.Text);
            Assert.True(input.IsFocused);

            var hits = (IReadOnlyList<LogSearchHit>)Field(log, "_searchResults");
            var more = (Button)Field(log, "_moreButton");
            await HeadlessTests.WaitForAsync(() => more.IsEnabled);
            Assert.Equal(Enumerable.Range(41, 32).Select(line => (long?)line), hits.Select(hit => hit.LineNumber));
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => hits.Count == 33);
            var results = (StackPanel)Field(log, "_searchResultButtons");
            ((Button)results.Children[^1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => text.SelectedText == "needle" && text.SelectionStart > LogDataReader.DefaultPageBytes);
            Assert.Equal(longLine, text.Text);
            Assert.Equal("193", ((TextBlock)Field(log, "_lineGutterText")).Text);

            await log.NavigateMatchAsync(backward: true);
            Assert.Equal("needle", text.SelectedText);
            Assert.Equal((long?)72, hits[(int)Field(log, "_activeSearchResult")].LineNumber);
            Assert.Equal(LogLevel.Error, panel.SelectedLevels);
            Assert.True(text.IsEffectivelyVisible);
            Assert.False(log.AutoRefresh);

            panel.SetLevels(0);
            await HeadlessTests.WaitForAsync(() => ((TextBlock)Field(log, "_searchStatusText")).Text == "Совпадений не найдено.");
            Assert.Empty(hits);
            Assert.False(more.IsEnabled);
            Assert.True(log.CloseSearch());
            Assert.True(text.IsFocused);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task AbandonedManualLogSearchJumpKeepsTheFilteredPage(bool click, bool closePanel) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "abandoned-local-hit.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("Error first page\n", 160)) + "Error needle\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await log.ShowLevelFilterAsync();
            var levels = (LogLevelFilterPanel)Field(log, "_levelFilter");
            levels.SetLevels(LogLevel.Error);
            var text = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => text.Text?.StartsWith("Error first page") == true);
            var firstPage = text.Text;
            Assert.DoesNotContain("needle", firstPage);
            log.FocusSearch();
            var input = (TextBox)Field(log, "_searchBox");
            input.Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            var buttons = (StackPanel)Field(log, "_searchResultButtons");
            var hit = Assert.IsType<Button>(Assert.Single(buttons.Children));
            var jump = Task.CompletedTask;
            if (click) hit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else jump = log.NavigateMatchAsync(false);
            var reading = typeof(LogView).GetField("_filterReading", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.NotNull(reading.GetValue(log));
            if (closePanel) Assert.True(log.CloseSearch());
            else input.Text = "unrelated";
            await jump;
            await HeadlessTests.WaitForAsync(() => reading.GetValue(log) is null);
            Assert.Equal(firstPage, text.Text);
            Assert.Empty(text.SelectedText);

            if (!closePanel)
            {
                input.Text = "needle";
                await InvokeTask(log, "SearchAsync", false, false);
            }
            await log.NavigateMatchAsync(false);
            Assert.Equal("needle", text.SelectedText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task LatestManualLogSearchClickWinsDuringPageLoad() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "two-hits.log");
        var other = string.Concat(Enumerable.Repeat("Info other row\n", 180));
        await File.WriteAllTextAsync(path, other + "Error needle first\n" + other + "Error needle last\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            log.FocusSearch();
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            var results = (StackPanel)Field(log, "_searchResultButtons");
            Assert.Equal(2, results.Children.Count);
            foreach (var button in results.Children.Cast<Button>())
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => text.Text?.StartsWith("Error needle last") == true && text.SelectedText == "needle");
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task CancelledSearchJumpDoesNotLeaveTheFilterWithoutItsFirstPage() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "cancel-filtered-jump.log");
        await File.WriteAllTextAsync(path, "Info hidden\nError needle\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            var snapshot = log.CaptureSearchSnapshot();
            var result = await log.SearchSnapshotAsync(snapshot, new SearchOptions("needle", false, true, false), null, 1, default);
            var hit = Assert.Single(result.Hits);
            await log.ShowLevelFilterAsync();
            var panel = (LogLevelFilterPanel)Field(log, "_levelFilter");
            using var cancellation = new CancellationTokenSource();
            Task jump;
            lock (Field(log, "_lineIndexGate"))
            {
                panel.SetLevels(LogLevel.Error);
                jump = InvokeTask(log, "OpenSearchHitAsync", hit, log.CaptureSearchSnapshot(), cancellation.Token, false);
                cancellation.Cancel();
            }
            await jump;
            var text = (TextBox)Field(log, "_filteredLogText");
            await HeadlessTests.WaitForAsync(() => text.Text == "Error needle");
            Assert.Equal(LogLevel.Error, panel.SelectedLevels);
            Assert.Empty(text.SelectedText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task TypingInLogSearchOpensTheFirstMatchingPageAndKeepsFocus() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-scroll.log");
        var padding = string.Concat(Enumerable.Repeat("other row\n", 200));
        var second = padding + new string('x', 9000) + "needle-one\n" + padding;
        await File.WriteAllTextAsync(path, second + new string('x', 8996) + "needle-two\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, WordWrap: true));
        try
        {
            var text = (TextBox)Field(log, "_logText");
            var input = (TextBox)Field(log, "_searchBox");
            text.Focus();
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            Assert.True(input.IsFocused);

            window.KeyTextInput("needle");
            await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset == padding.Length && text.SelectedText == "needle"
                && Field(log, "_logScrollViewer") is ScrollViewer { Offset.Y: > 0 });
            Assert.True(input.IsFocused);

            window.KeyTextInput("-two");
            await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset == second.Length && text.SelectedText == "needle-two"
                && Field(log, "_logScrollViewer") is ScrollViewer { Offset.Y: > 0 });
            Assert.True(input.IsFocused);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task LogMinimapMarksSearchMatchesAndHidesThemWhenSearchCloses() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-minimap.log");
        var content = "video\n" + string.Concat(Enumerable.Repeat("other row\n", 100));
        await File.WriteAllTextAsync(path, content + content);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            log.FocusSearch();
            window.KeyTextInput("video");
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => text.SelectedText == "video");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<LogView.LogMinimap>());
            Assert.Equal(FocusTheme.CurrentMatchMarker.Color, ReadPixel(6, 0));
            Assert.Equal(FocusTheme.MatchMarker.Color, ReadPixel(46, 0.5));

            await log.NavigateMatchAsync(backward: false);
            Assert.Equal((long)content.Length, Page(log)?.StartOffset);
            Assert.Equal(FocusTheme.MatchMarker.Color, ReadPixel(46, 0));
            Assert.Equal(FocusTheme.CurrentMatchMarker.Color, ReadPixel(6, 0.5));

            Assert.True(log.CloseSearch());
            Assert.NotEqual(FocusTheme.MatchMarker.Color, ReadPixel(46, 0));
            Assert.NotEqual(FocusTheme.CurrentMatchMarker.Color, ReadPixel(6, 0.5));

            Color ReadPixel(int x, double fraction)
            {
                var size = new PixelSize((int)minimap.Bounds.Width, (int)minimap.Bounds.Height);
                using var bitmap = new RenderTargetBitmap(size);
                using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using var frame = pixels.Lock();
                bitmap.Render(minimap);
                bitmap.CopyPixels(frame);
                var y = Math.Max(1, (int)(minimap.Bounds.Height * fraction));
                var address = frame.Address + y * frame.RowBytes + x * 4;
                return Color.FromRgb(Marshal.ReadByte(address, 2), Marshal.ReadByte(address, 1), Marshal.ReadByte(address));
            }
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task LogMinimapMarksAppendedSearchHitsWhilePaused() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paused-search.log");
        var content = "needle before\n" + string.Concat(Enumerable.Repeat("some row\n", 80));
        await File.WriteAllTextAsync(path, content);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            await File.AppendAllTextAsync(path, "needle\n");
            log.FocusSearch();
            window.KeyTextInput("needle");
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => text.SelectedText == "needle");
            var minimap = Assert.Single(window.GetVisualDescendants().OfType<LogView.LogMinimap>());
            var matches = HeadlessTests.FindColorRows(minimap, 46, FocusTheme.MatchMarker.Color);
            Assert.Contains(matches, y => y > minimap.Bounds.Height * 0.9);

            await log.NavigateMatchAsync(backward: false);
            Assert.Equal((long)content.Length, Page(log)?.StartOffset);
            Assert.False(log.AutoRefresh);
            var selected = HeadlessTests.FindColorRows(minimap, 6, FocusTheme.CurrentMatchMarker.Color);
            Assert.Contains(selected, y => y > minimap.Bounds.Height * 0.9);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(null)]
    [InlineData("focus")]
    [InlineData("query")]
    public Task FirstSearchHitWaitsForLiveRefreshWhileStillWanted(string? change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "live-search.log");
        await File.WriteAllTextAsync(path, "needle early\n" + string.Concat(Enumerable.Repeat("other row\n", 1200)));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: true));
        try
        {
            await InvokeTask(log, "GoToEndAsync");
            Assert.True(Page(log)!.StartOffset > 0);
            var search = (TextBox)Field(log, "_searchBox");
            var text = (TextBox)Field(log, "_logText");
            var overlapped = false;
            var changedWhileBusy = false;
            log.StatusChanged += status =>
            {
                if (overlapped || !status.StartsWith("Найдено", StringComparison.Ordinal)) return;
                File.AppendAllText(path, "appended\n");
                lock (Field(log, "_lineIndexGate"))
                {
                    if (change is not null)
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            changedWhileBusy = (bool)Field(log, "_busy");
                            if (change == "focus") text.Focus();
                            else search.Text += "-absent";
                        }, Avalonia.Threading.DispatcherPriority.Send);
                    typeof(LogView).GetMethod("OnRefreshTimerTick", Private)!.Invoke(log, [null, EventArgs.Empty]);
                    overlapped = (bool)Field(log, "_busy");
                }
            };
            log.FocusSearch();
            window.KeyTextInput("needle");
            await HeadlessTests.WaitForAsync(() => overlapped && !(bool)Field(log, "_busy") && Field(log, "_searchCancellation") is null);
            if (change == "query")
                await HeadlessTests.WaitForAsync(() => ((TextBlock)Field(log, "_searchStatusText")).Text == "Совпадений не найдено.");
            if (change is not null) Assert.True(changedWhileBusy);
            Assert.Equal(change is null, Page(log)!.StartOffset == 0);
            Assert.Equal(change is null ? "needle" : "", text.SelectedText);
            Assert.Equal(change != "focus", search.IsFocused);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task GigabyteLogWaitsForTheFindCommand() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "gigabyte.log");
        await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("needle\n", 60)));
        using (var file = File.OpenWrite(path)) file.SetLength(1024L * 1024 * 1024);
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        try
        {
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = Assert.IsType<LogView>(ActiveLog(window));
            await log.InitialPageLoad;
            log.FocusSearch();
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            var results = (StackPanel)Field(log, "_searchResultButtons");
            var debounce = Assert.IsType<Avalonia.Threading.DispatcherTimer>(Field(log, "_searchDebounce"));
            Assert.False(debounce.IsEnabled);
            Assert.Equal(Ui.Text("Нажмите «Найти» для поиска по большому файлу"),
                ((TextBlock)Field(log, "_searchStatusText")).Text);
            Assert.Empty(results.Children);
            ((Button)Field(log, "_searchButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var text = (TextBox)Field(log, "_logText");
            await HeadlessTests.WaitForAsync(() => results.Children.Count == 32 && text.SelectedText == "needle");
        }
        finally { await CloseMainWindowAsync(window); }
    });

    [Fact]
    public Task WrappingKeepsLongLogRowsInTheViewportBesideMinimap() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-line.log");
        var line = new string('x', 512) + "-end";
        await File.WriteAllTextAsync(path, line);
        var (window, log) = await ShowLogAsync(path, new LogTabState(WordWrap: true, AutoRefresh: false));
        try
        {
            var text = (TextBox)Field(log, "_logText");
            var minimap = (LogView.LogMinimap)Field(log, "_minimap");
            var wrap = Assert.IsType<CheckBox>(Field(log, "_wrapCheckBox"));
            var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(wrap);
            await HeadlessTests.WaitForAsync(() => text.Text == line
                && Field(log, "_logScrollViewer") is ScrollViewer { Viewport.Width: > 0 });
            var scroll = (ScrollViewer)Field(log, "_logScrollViewer");
            var presenter = Assert.Single(text.GetVisualDescendants().OfType<TextPresenter>());
            Assert.True(presenter.TextLayout.TextLines.Count > 1);
            Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
            Assert.True(text.Bounds.Right <= minimap.Bounds.Left);

            Assert.True(wrap.IsChecked);
            toggle.Toggle();
            Assert.False(wrap.IsChecked);
            Assert.False(log.WordWrap);
            await HeadlessTests.WaitForAsync(() => scroll.Extent.Width > scroll.Viewport.Width);
            var horizontalMaximum = scroll.Extent.Width - scroll.Viewport.Width;
            scroll.Offset = new Vector(horizontalMaximum, 0);
            Assert.Equal(horizontalMaximum, scroll.Offset.X, precision: 1);
            Assert.True(text.Bounds.Right <= minimap.Bounds.Left);

            log.WordWrap = true;
            Assert.True(wrap.IsChecked);
            await HeadlessTests.WaitForAsync(() => scroll.Extent.Width <= scroll.Viewport.Width + 1);
            Assert.Equal(0, scroll.Offset.X);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public async Task MinimapWheelTrackAndDragNavigateLiveAcrossLog()
    {
        await HeadlessTests.RunAsync(async _ =>
        {
            using var directory = new TempDirectory();
            var path = Path.Combine(directory.Path, "long.log");
            await File.WriteAllTextAsync(path, string.Join('\n', Enumerable.Range(1, 2000).Select(row => $"row-{row:D4}")) + "\n");
            var window = new MainWindow { Width = 1400, Height = 900 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = ActiveLog(window);
            var text = (TextBox)Field(log, "_logText");
            var minimap = (LogView.LogMinimap)Field(log, "_minimap");
            await HeadlessTests.WaitForAsync(() => Page(log) is not null && minimap.Bounds.Height > 100
                && minimap.Widths.Length == 32 && Field(log, "_verticalLogScrollbar") is ScrollBar { Bounds.Height: > 100 });
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy"));
            var scrollbar = (ScrollBar)Field(log, "_verticalLogScrollbar");
            var minimapRight = minimap.TranslatePoint(new Point(minimap.Bounds.Width, 0), window)!.Value.X;
            var scrollbarLeft = scrollbar.TranslatePoint(new Point(0, 0), window)!.Value.X;
            Assert.True(scrollbarLeft >= minimapRight);
            Assert.Contains("Строки 1–80", ((TextBlock)Field(log, "_lineNumberLabel")).Text);
            var gutter = (TextBlock)Field(log, "_lineGutterText");
            Assert.StartsWith("1", gutter.Text);
            Assert.Contains(Environment.NewLine + "80", gutter.Text);

            var origin = minimap.TranslatePoint(new Point(0, 0), window) ?? throw new InvalidOperationException("Minimap is not attached.");
            Point At(double ratio) => origin + new Point(minimap.Bounds.Width / 2, minimap.Bounds.Height * ratio);
            Assert.Equal("Прокрутка лога", Avalonia.Automation.AutomationProperties.GetName(minimap));
            var firstMarker = Marker(minimap);
            Assert.True(firstMarker.Height >= 14);

            var beforeWheel = text.Text;
            var scroll = (ScrollViewer)Field(log, "_logScrollViewer");
            window.MouseWheel(At(0.5), new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > 0);
            Assert.Equal(beforeWheel, text.Text);

            window.MouseMove(At(0.2));
            window.MouseDown(At(0.2), MouseButton.Left, RawInputModifiers.None);
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) is > 200 and < 700);
            var afterTrackPress = FirstRowNumber(text.Text);
            window.MouseMove(At(0.8), RawInputModifiers.LeftMouseButton);
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) > afterTrackPress + 500);
            var whileDragging = FirstRowNumber(text.Text);
            window.MouseUp(At(0.8), MouseButton.Left, RawInputModifiers.None);
            Assert.True(whileDragging > afterTrackPress + 500);

            // These input events can all arrive before the first background alignment completes.
            window.MouseMove(At(0.33));
            window.MouseDown(At(0.33), MouseButton.Left, RawInputModifiers.None);
            foreach (var ratio in new[] { .62, .11, .75, .21, .94 })
                window.MouseMove(At(ratio), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(0.94), MouseButton.Left, RawInputModifiers.None);
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) > 1850);
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy"));
            var jumped = FirstRowNumber(text.Text);
            scroll.Offset = default;
            window.UpdateLayout();
            var textPoint = text.TranslatePoint(new Point(100, 80), window)!.Value;
            window.MouseMove(textPoint);
            window.MouseWheel(textPoint, new Vector(0, 1));
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) < jumped && scroll.Offset.Y > 0);
            Assert.InRange(jumped - FirstVisibleRowNumber(text, scroll), 0, 4);

            var reader = Field(log, "_reader");
            var endOffset = (long)reader.GetType().GetMethod("GetEndOffset")!.Invoke(reader, [CancellationToken.None])!;
            await InvokeTask(log, "NavigateAsync", endOffset, true);
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy"));
            Assert.Equal(1921, FirstRowNumber(text.Text));
            Assert.Equal("Строки 1.921–2.000", ((TextBlock)Field(log, "_lineNumberLabel")).Text);
            Assert.True(Marker(minimap).Y > firstMarker.Y && Marker(minimap).Bottom <= minimap.Bounds.Height);
            Assert.StartsWith("1.921", gutter.Text);
            window.MouseMove(At(0.02));
            window.MouseDown(At(0.02), MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(At(0.02), MouseButton.Left, RawInputModifiers.None);
            await HeadlessTests.WaitForAsync(() => FirstRowNumber(text.Text) < 100);

            await CloseMainWindowAsync(window);
        });
    }

    [Fact]
    public Task RestoredDraftShowsGroupedSourceLinesAndScrollsBackToTheStart() => HeadlessTests.RunAsync(async profile =>
    {
        const string row = "line-data\n";
        const int count = 81_000;
        const int startLine = 60_001;
        var original = new SessionTab(5, null, TextEncodingKind.Utf8, LineCount: count)
        {
            UntitledName = "Большой черновик",
            DraftOffset = (startLine - 1L) * row.Length
        };
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSessionAsync(new SessionState([original]),
            new Dictionary<long, string> { [original.Id] = string.Concat(Enumerable.Repeat(row, count)) });
        var window = new MainWindow { Width = 850, Height = 480 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var log = ActiveLog(window);
            var lineLabel = (TextBlock)Field(log, "_lineNumberLabel");
            var countLabel = (TextBlock)Field(log, "_positionLabel");
            await HeadlessTests.WaitForAsync(() => lineLabel.Text == "Строки 60.001–60.080");
            Assert.Equal("Всего строк · 81.000", countLabel.Text);
            Assert.Equal("Большой черновик", ((TextBlock)Field(log, "_fileLabel")).Text);
            Assert.Equal(60_001L, PageEditor(Assert.IsType<LogView>(log)).TextArea.LeftMargins.OfType<GroupedLineNumberMargin>().Single().FirstLineNumber);
            var minimap = (Control)Field(log, "_minimap");
            await HeadlessTests.WaitForAsync(() => Marker(minimap).Height >= 14);
            Assert.InRange(Marker(minimap).Center.Y / minimap.Bounds.Height, .7, .8);

            var text = PageEditor(Assert.IsType<LogView>(log));
            text.TextArea.Focus();
            window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
            window.KeyRelease(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
            await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset == (startLine - 81L) * row.Length);

            window.KeyPress(Key.Home, RawInputModifiers.Control, PhysicalKey.Home, "");
            window.KeyRelease(Key.Home, RawInputModifiers.Control, PhysicalKey.Home, "");
            await HeadlessTests.WaitForAsync(() => Page(log)?.StartOffset == 0 && lineLabel.Text == "Строки 1–80");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")
                && text.GetVisualDescendants().OfType<ScrollViewer>().Any(viewer => viewer.ScrollBarMaximum.Y > 0));
            var scroll = text.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.Offset = new Vector(0, scroll.ScrollBarMaximum.Y);
            window.UpdateLayout();
            var pointer = text.TranslatePoint(new Point(145, 60), window)!.Value;
            window.MouseMove(pointer);
            await HeadlessTests.WaitForAsync(() => scroll.ScrollBarMaximum.Y - scroll.Offset.Y < 1
                && window.InputHitTest(pointer) is Visual hit && text.IsVisualAncestorOf(hit));
            window.MouseWheel(pointer, new Vector(0, -1));
            await HeadlessTests.WaitForAsync(() => Page(log)?.NextOffset == 160L * row.Length);
            Assert.InRange(Page(log)!.StartOffset, row.Length, 79L * row.Length);

            const string insertion = "\nextra\nправка 🙂";
            var editOffset = text.Document.GetLineByNumber(text.Document.LineCount - 1).EndOffset;
            text.Document.Insert(editOffset, insertion);
            text.CaretOffset = editOffset + insertion.Length;
            window.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "");
            window.KeyRelease(Key.S, RawInputModifiers.Control, PhysicalKey.S, "");
            await HeadlessTests.WaitForAsync(() => !ReferenceEquals(log, ActiveLog(window)));
            var saved = Assert.IsType<LogView>(ActiveLog(window));
            await saved.InitialPageLoad;
            Assert.Equal(editOffset + insertion.Length, PageEditor(saved).CaretOffset);
            Assert.Equal(insertion, PageEditor(saved).Document.GetText(editOffset, insertion.Length));
        }
        finally
        {
            await CloseMainWindowAsync(window);
        }
    });

    [Fact]
    public Task SearchNumbersMatchPhysicalLinesAcrossResultPages() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "line-numbers.log");
        var lines = Enumerable.Range(1, 34).Select(n => n == 2 ? new string('x', 17000) + "hit" : $"hit {n}");
        await File.WriteAllTextAsync(path, string.Join("\n", lines), Encoding.Unicode);
        var (window, log) = await ShowLogAsync(path, null);
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "hit";
            await InvokeTask(log, "SearchAsync", false, false);
            await InvokeTask(log, "SearchAsync", true, false);
            var buttons = (StackPanel)Field(log, "_searchResultButtons");
            var labels = buttons.Children.Cast<Button>().Select(button => ((TextBlock)button.Content!).Text!.Split(' ')[0]);
            Assert.Equal(Enumerable.Range(1, 34).Select(n => n.ToString()), labels);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SearchNavigationSelectsMatchesBeyondTheDefaultPageInPageEditor(bool editPagesByDefault) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "long-line.txt");
        await File.WriteAllTextAsync(path, new string('x', 180 * 1024) + "needle\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, EditPages: editPagesByDefault));
        try
        {
            if (!editPagesByDefault) await InvokeTask(log, "TogglePageEditAsync");
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            await InvokeTask(log, "NavigateMatchAsync", false);

            var pageEditor = PageEditor(log);
            Assert.Equal("needle", pageEditor.SelectedText);
            Assert.True(pageEditor.SelectionStart > 128 * 1024);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public async Task SearchNavigatesAndHighlightsLongLineHitsWithF3InBothDirections()
    {
        await HeadlessTests.RunAsync(async _ =>
        {
            using var directory = new TempDirectory();
            var path = Path.Combine(directory.Path, "long-hit.log");
            var lines = new[]
            {
                new string('x', 160 * 1024 - 3) + "Needle-one",
                "short Needle-two",
                string.Join('\n', Enumerable.Range(1, 120).Select(row => $"row-{row:D3} Needle-{row:D3}"))
            };
            await File.WriteAllTextAsync(path, string.Join('\n', lines) + "\n");
            var window = new MainWindow { Width = 1200, Height = 800 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = ActiveLog(window);
            var text = (TextBox)Field(log, "_logText");
            var search = (TextBox)Field(log, "_searchBox");
            search.Text = "needle";
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy"));
            await InvokeTask(log, "SearchAsync", false, false);
            await HeadlessTests.WaitForAsync(() => ((System.Collections.ICollection)Field(log, "_searchResults")).Count > 0);
            await InvokeTask(log, "NavigateMatchAsync", false);
            await AssertSelectedNeedleAfterAsync(text, 128 * 1024);

            text.Focus();
            var firstHitStart = SelectionStart(text);
            window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, "F3");
            await HeadlessTests.WaitForAsync(() => SelectionStart(text) != firstHitStart && SelectedText(text) == "Needle");
            var secondHitOffset = SelectionStart(text);
            Assert.InRange(secondHitOffset, 0, 16 * 1024);

            window.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, "F3");
            await HeadlessTests.WaitForAsync(() => SelectionStart(text) != secondHitOffset && SelectionStart(text) > 128 * 1024);
            Assert.Equal("Needle", SelectedText(text));
            Assert.True(SelectionStart(text) > 128 * 1024);

            for (var hit = 0; hit < 31; hit++)
            {
                await InvokeTask(log, "NavigateMatchAsync", false);
            }
            Assert.Equal(32, ((System.Collections.ICollection)Field(log, "_searchResults")).Count);
            var thirtySecondHit = Page(log)!.StartOffset;
            window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, "F3");
            // The new page and result batch are visible before Loaded selects the match.
            await HeadlessTests.WaitForAsync(() => Page(log)!.StartOffset > thirtySecondHit
                && ((System.Collections.ICollection)Field(log, "_searchResults")).Count > 32
                && (int)Field(log, "_activeSearchResult") == 32);
            Assert.Equal("Needle", SelectedText(text));
            window.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, "F3");
            await HeadlessTests.WaitForAsync(() => Page(log)!.StartOffset == thirtySecondHit
                && (int)Field(log, "_activeSearchResult") == 31);
            Assert.Equal("Needle", SelectedText(text));
            await CloseMainWindowAsync(window);
        });
    }

    [Fact]
    public Task SearchEnumeratesRepeatedMatchesOnOneLineAcrossBatchesAndF3MovesBack() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "same-line-search.log");
        await File.WriteAllTextAsync(path, string.Join(' ', Enumerable.Repeat("needle", 70)));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            var results = (System.Collections.ICollection)Field(log, "_searchResults");
            Assert.Equal(32, results.Count);
            Assert.True((bool)Field(log, "_searchHasMore"));

            for (var index = 0; index < 33; index++)
                await log.NavigateMatchAsync(backward: false);

            Assert.Equal(64, results.Count);
            var text = (TextBox)Field(log, "_logText");
            Assert.Equal("needle", SelectedText(text));
            var thirtyThirdStart = SelectionStart(text);
            Assert.Equal(32 * 7, thirtyThirdStart);

            await log.NavigateMatchAsync(backward: true);
            Assert.Equal("needle", SelectedText(text));
            Assert.Equal(thirtyThirdStart - 7, SelectionStart(text));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task SearchContinuesZeroLengthRegexMatchesAcrossBatches() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "zero-width-search.log");
        await File.WriteAllTextAsync(path, new string('a', 40));
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "(?=a)";
            ((ToggleButton)Field(log, "_regexBox")).IsChecked = true;
            await InvokeTask(log, "SearchAsync", false, false);
            var results = (System.Collections.IList)Field(log, "_searchResults");
            Assert.Equal(32, results.Count);
            Assert.Equal(Enumerable.Range(0, 32), results.Cast<object>().Select(hit => (int)hit.GetType().GetProperty("MatchIndex")!.GetValue(hit)!));

            for (var index = 0; index < 33; index++)
                await log.NavigateMatchAsync(backward: false);

            Assert.Equal(40, results.Count);
            Assert.False((bool)Field(log, "_searchHasMore"));
            var text = (TextBox)Field(log, "_logText");
            Assert.Equal(32, text.CaretIndex);
            Assert.Empty(SelectedText(text));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task LongLineWarningUsesTheLanguageAtSearchCompletion() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "localized-search.log");
        await File.WriteAllTextAsync(path, new string('x', LogDataReader.MaximumSearchLineBytes + 1) + "\nend\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        var originalLanguage = Ui.Language;
        try
        {
            Ui.Initialize("ru");
            var page = await log.SearchSnapshotAsync(log.CaptureSearchSnapshot(),
                new SearchOptions("missing", false, false, false), null, 32, CancellationToken.None);
            Assert.Empty(page.Hits);
            Assert.Contains("Пропущена строка", page.Message);

            // Change language between the worker's result and its presentation without depending on scan timing.
            Ui.Initialize("en");
            var status = LogView.FormatSearchStatus(page.Hits.Count, page.HasMore, page.Message);
            Assert.Equal($"No matches found. · Skipped a line exceeding the search limit of {LogDataReader.MaximumSearchLineBytes:N0} bytes.", status);
            Ui.Initialize("ru");
            Assert.Equal($"Совпадений не найдено. · {page.Message}", Ui.TranslateLabel(status));
        }
        finally
        {
            Ui.Initialize(originalLanguage);
            await CloseLogAsync(window, log);
        }
    });

    [Fact]
    public Task SearchSkipsOverLimitLinesAndFindsTheNextLine() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "oversized-search.log");
        await File.WriteAllTextAsync(path, "needle" + new string('x', 1024 * 1024) + "\nneedle after limit\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            var hit = Assert.Single(((System.Collections.IList)Field(log, "_searchResults")).Cast<object>());
            Assert.True((long)hit.GetType().GetProperty("Offset")!.GetValue(hit)! > 1024 * 1024);
            Assert.Contains("Пропущена строка", log.StatusText);
            await log.NavigateMatchAsync(backward: false);
            Assert.Equal("needle", SelectedText((TextBox)Field(log, "_logText")));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task SearchNavigationRejectsHitsAfterTheSourceFileChanges() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "stale-search.log");
        await File.WriteAllTextAsync(path, "needle first\nneedle second\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            Assert.NotEmpty((System.Collections.ICollection)Field(log, "_searchResults"));
            var originalOffset = log.CurrentOffset;

            await File.WriteAllTextAsync(path, "replacement content\n");
            await log.NavigateMatchAsync(backward: false);

            Assert.Empty((System.Collections.ICollection)Field(log, "_searchResults"));
            Assert.Equal(originalOffset, log.CurrentOffset);
            Assert.Contains("Файл изменился", log.StatusText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task LocalSearchReloadsChangedEditableLineBeyondThePageBoundary() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "paged-search.log");
        var prefix = new string('x', LogDataReader.DefaultPageBytes + 32);
        await File.WriteAllTextAsync(path, prefix + "before\n");
        var timestamp = File.GetLastWriteTimeUtc(path);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false, EditPages: true));
        try
        {
            Assert.DoesNotContain("marker", PageEditor(log).Text);
            await File.WriteAllTextAsync(path, prefix + "marker\n");
            File.SetLastWriteTimeUtc(path, timestamp.AddSeconds(5));

            ((TextBox)Field(log, "_searchBox")).Text = "marker";
            await log.NavigateMatchAsync(backward: false);

            Assert.Equal("marker", PageEditor(log).SelectedText);
            Assert.Equal(prefix.Length, PageEditor(log).SelectionStart);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task SearchNavigationKeepsCompletedPrefixHitsAfterAppendButRejectsOpenTailHit() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "append-search.log");
        await File.WriteAllTextAsync(path, "needle stable\nneedle unfinished");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            Assert.Equal(2, ((System.Collections.ICollection)Field(log, "_searchResults")).Count);

            await File.AppendAllTextAsync(path, " extended\nneedle appended\n");

            await log.NavigateMatchAsync(backward: false);
            Assert.Equal("needle", SelectedText((TextBox)Field(log, "_logText")));
            await log.NavigateMatchAsync(backward: false);
            Assert.Single(((System.Collections.ICollection)Field(log, "_searchResults")).Cast<object>());
            Assert.Contains("Строка изменилась", log.StatusText);
            await log.NavigateMatchAsync(backward: false);
            Assert.Equal("needle", SelectedText((TextBox)Field(log, "_logText")));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task SearchCanNavigateToTheLastCrTerminatedHitAfterAppendingLf() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "append-split-crlf.log");
        await File.WriteAllTextAsync(path, "first\nneedle\r");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            var snapshot = log.CaptureSearchSnapshot();
            await File.AppendAllTextAsync(path, "\nneedle appended\n");
            var result = await log.SearchSnapshotAsync(snapshot, new("needle", false, true, false), null, 32, default);
            var hit = Assert.Single(result.Hits);
            Assert.True(await log.NavigateToSearchHitAsync(snapshot, hit));
            Assert.Equal("needle", SelectedText((TextBox)Field(log, "_logText")));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SearchNavigationRejectsRewrittenHitOutsideAppendWitnessAfterGrowth(bool rewriteBoundary) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "append-rewrite-search.log");
        var content = new string('a', 600) + "\nneedle center\n" + new string('z', 600) + "\n";
        await File.WriteAllTextAsync(path, content);
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            ((TextBox)Field(log, "_searchBox")).Text = "needle";
            await InvokeTask(log, "SearchAsync", false, false);
            Assert.Single(((System.Collections.ICollection)Field(log, "_searchResults")).Cast<object>());

            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Position = rewriteBoundary ? 600 : 601;
                await stream.WriteAsync(Encoding.UTF8.GetBytes(rewriteBoundary ? "x" : "xxxxxx"));
            }
            await File.AppendAllTextAsync(path, "tail\n");

            await log.NavigateMatchAsync(backward: false);
            Assert.Empty((System.Collections.ICollection)Field(log, "_searchResults"));
            Assert.Contains("Строка изменилась", log.StatusText);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task AutomaticSearchStopsInsideOversizedPhysicalLineAndCursorCanContinue() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "oversized-continuation.log");
        const string prefix = "prefix\n";
        await File.WriteAllTextAsync(path, prefix + new string('x', 20 * 1024 * 1024) + "\nneedle after limit\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            var snapshot = log.CaptureSearchSnapshot();
            var options = new SearchOptions("needle", false, false, false);
            var start = Encoding.UTF8.GetByteCount(prefix);
            var automatic = await log.SearchSnapshotAsync(snapshot, options, new LogSearchCursor(start, 0), 32,
                CancellationToken.None);
            Assert.Empty(automatic.Hits);
            Assert.True(automatic.HasMore);
            Assert.NotNull(automatic.NextCursor);
            Assert.True(automatic.NextCursor!.SkipLine);
            Assert.Equal(start + 16 * 1024 * 1024, automatic.NextCursor.Offset);

            var continued = await log.SearchSnapshotAsync(snapshot, options, automatic.NextCursor, 32,
                CancellationToken.None, long.MaxValue);
            var hit = Assert.Single(continued.Hits);
            Assert.True(hit.Offset > 20 * 1024 * 1024);
            Assert.Equal("needle after limit", hit.Preview);
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public Task SearchResumesAnOrdinaryLineAcrossByteAndResultLimits() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search-across-batches.log");
        await File.WriteAllTextAsync(path, "prefix-needle-needle-suffix\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            var snapshot = log.CaptureSearchSnapshot();
            var options = new SearchOptions("^prefix-needle|needle|^e", true, true, false);
            var hits = new List<LogSearchHit>();
            LogSearchCursor? cursor = null;
            for (var batch = 0; batch < 12; batch++)
            {
                var page = await log.SearchSnapshotAsync(snapshot, options, cursor, 1, CancellationToken.None, maxScanBytes: 8);
                hits.AddRange(page.Hits);
                cursor = page.NextCursor;
                if (cursor is null) break;
            }
            Assert.Null(cursor);
            Assert.Equal([0, 14], hits.Select(hit => hit.MatchIndex));
            Assert.Equal([13, 6], hits.Select(hit => hit.MatchLength));
        }
        finally { await CloseLogAsync(window, log); }
    });

    [Fact]
    public async Task SearchFindsCompletedAppendedUtf8AndNullBytesRemainReadable()
    {
        await HeadlessTests.RunAsync(async _ =>
        {
            using var directory = new TempDirectory();
            var path = Path.Combine(directory.Path, "utf8-growth.log");
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("start\n"));
            var window = new MainWindow { Width = 1100, Height = 760 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await InvokeTask(window, "OpenPathAsync", path, true, null);
            var log = ActiveLog(window);
            var search = (TextBox)Field(log, "_searchBox");
            search.Text = "😀";
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy"));
            await WriteAppend(path, [0xF0, 0x9F]);
            await InvokeTask(log, "SearchAsync", false, false);
            Assert.Empty((System.Collections.ICollection)Field(log, "_searchResults"));

            await WriteAppend(path, [0x98, 0x80, (byte)'\n', (byte)'n', (byte)'u', (byte)'l', (byte)'l', 0, (byte)'a', (byte)'f', (byte)'t', (byte)'e', (byte)'r', (byte)'\n']);
            await InvokeTask(log, "SearchAsync", false, false);
            await HeadlessTests.WaitForAsync(() => ((System.Collections.ICollection)Field(log, "_searchResults")).Count == 1);
            await InvokeTask(log, "NavigateMatchAsync", false);
            Assert.Equal("😀", SelectedText((TextBox)Field(log, "_logText")));
            var text = (TextBox)Field(log, "_logText");
            var page = Page(log)!;
            Assert.Contains(page.Rows, row => row.Text.Contains('\0') && row.Text.Contains("after", StringComparison.Ordinal));
            Assert.Contains('\0', text.Text!);
            await CloseMainWindowAsync(window);
        });
    }

    [Fact]
    public async Task LogBookmarkRestoresAppendedFileAndResetsAfterRewrite()
    {
        await HeadlessTests.RunAsync(async _ =>
        {
            using var directory = new TempDirectory();
            var path = Path.Combine(directory.Path, "bookmark.log");
            var initial = string.Join('\n', Enumerable.Range(1, 500).Select(row => $"row-{row:D4}")) + "\n";
            await File.WriteAllTextAsync(path, initial, new UTF8Encoding(false));
            var first = await ShowLogAsync(path, null);
            var offset = Encoding.UTF8.GetByteCount(string.Join('\n', Enumerable.Range(1, 250).Select(row => $"row-{row:D4}")) + "\n");
            await InvokeTask(first.Log, "NavigateAsync", (long)offset, false);
            var bookmark = first.Log.CaptureState();
            Assert.NotNull(bookmark.Identity);
            Assert.NotNull(bookmark.Fingerprint);
            Assert.True(bookmark.Offset > 0);
            await CloseLogAsync(first.Window, first.Log);

            await WriteAppend(path, Encoding.UTF8.GetBytes("appended\n"));
            var appended = await ShowLogAsync(path, bookmark);
            Assert.Equal(bookmark.Offset, Page(appended.Log)!.StartOffset);
            Assert.Equal(bookmark.HiddenOffset, FieldLong(appended.Log, "_hiddenOffset"));
            var appendedBookmark = appended.Log.CaptureState();
            await CloseLogAsync(appended.Window, appended.Log);

            var rewritten = "changed" + initial[7..];
            Assert.Equal(initial.Length, rewritten.Length);
            await File.WriteAllTextAsync(path, rewritten, new UTF8Encoding(false));
            var afterRewrite = await ShowLogAsync(path, appendedBookmark);
            Assert.Equal(0, Page(afterRewrite.Log)!.StartOffset);
            Assert.Equal(0, FieldLong(afterRewrite.Log, "_hiddenOffset"));
            Assert.StartsWith("changed", ((TextBox)Field(afterRewrite.Log, "_logText")).Text);
            await CloseLogAsync(afterRewrite.Window, afterRewrite.Log);
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public Task ResumingIndexRechecksAllTabsHitsAgainstTheDisplayedRewrite(bool filtered, bool searchAfterRewrite) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "workspace-rewrite.log");
            var rows = filtered ? 100 : 40;
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", rows));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + "[ERR] before\n" + suffix);
            var (window, log) = await ShowLogAsync(path, null);
            try
            {
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == rows + 41 && !(bool)Field(log, "_indexBuilding"));
                if (filtered)
                {
                    await log.ShowLevelFilterAsync();
                    ((LogLevelFilterPanel)Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
                    await HeadlessTests.WaitForAsync(() => Field(log, "_filterReading") is null);
                }
                Assert.Contains("before", log.VisibleLogText.Text);
                var button = (Button)Field(log, "_indexButton");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                void Rewrite()
                {
                    var modified = File.GetLastWriteTimeUtc(path);
                    File.WriteAllText(path, prefix + "[ERR] after!\n" + suffix);
                    File.SetLastWriteTimeUtc(path, modified);
                }

                if (searchAfterRewrite) Rewrite();
                var snapshot = log.CaptureSearchSnapshot();
                var options = new SearchOptions(searchAfterRewrite ? "after!" : "before", false, true, false);
                var page = await log.SearchSnapshotAsync(snapshot, options, null, 100, default);
                var hit = Assert.Single(page.Hits);
                Assert.Equal(rows + 1, hit.LineNumber);
                if (!searchAfterRewrite) Rewrite();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_indexBuilding") && Field(log, "_filterReading") is null);
                Assert.Contains("after!", log.VisibleLogText.Text);
                Assert.Equal(searchAfterRewrite, log.IsSearchSnapshotCurrent(snapshot));
                Assert.Equal(searchAfterRewrite, await log.NavigateToSearchHitAsync(snapshot, hit));
                if (searchAfterRewrite) Assert.Equal("after!", log.VisibleLogText.SelectedText);
            }
            finally { await CloseLogAsync(window, log); }
        });

    [Fact]
    public Task SequentialSearchHonorsSnapshotAndResumesAtTheByteBudget() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "bounded.log");
        var prefix = string.Concat(Enumerable.Repeat("x\n", 240));
        await File.WriteAllTextAsync(path, prefix + "needle original\n");
        var (window, log) = await ShowLogAsync(path, new LogTabState(AutoRefresh: false));
        try
        {
            var snapshot = log.CaptureSearchSnapshot();
            await File.AppendAllTextAsync(path, "needle appended\n");
            var options = new SearchOptions("needle", false, false, false);

            var first = await log.SearchSnapshotAsync(snapshot, options, null, 32, CancellationToken.None, maxScanBytes: 322);
            Assert.Empty(first.Hits);
            Assert.True(first.HasMore);
            Assert.Equal(322L, Assert.IsType<LogSearchCursor>(first.NextCursor).Offset);

            var last = await log.SearchSnapshotAsync(snapshot, options, first.NextCursor, 32, CancellationToken.None);
            var hit = Assert.Single(last.Hits);
            Assert.Equal((long)prefix.Length, hit.Offset);
            Assert.Equal("needle original", hit.Preview);
            Assert.False(last.HasMore);
        }
        finally { await CloseLogAsync(window, log); }
    });

    private static async Task<(Window Window, LogView Log)> ShowLogAsync(string path, LogTabState? state, string? draftName = null)
    {
        var log = new LogView(path, state: state, draftName: draftName);
        var window = new Window { Width = 900, Height = 700, Content = log };
        window.Show();
        await HeadlessTests.WaitForAsync(() => Page(log) is not null);
        return (window, log);
    }

    private static async Task CloseLogAsync(Window window, LogView log)
    {
        log.Dispose();
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }

    private static async Task CloseMainWindowAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
    }

    private static LogPage? Page(object log) => (LogPage?)Field(log, "_page");
    private static object ActiveLog(MainWindow window)
    {
        var active = Active(window);
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return active.GetType().GetProperty("Log", flags)!.GetValue(active)!;
    }
    private static object Active(MainWindow window) => typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
    private static object Field(object owner, string name) => owner.GetType().GetField(name, Private)!.GetValue(owner)!;
    private static Rect Marker(Control minimap) => (Rect)minimap.GetType().GetProperty("ViewportMarker", Private)!.GetValue(minimap)!;
    private static long FieldLong(object owner, string name) => (long)Field(owner, name);
    private static Task InvokeTask(object owner, string name, params object?[] arguments) =>
        (Task)(owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(owner, arguments) ?? throw new InvalidOperationException($"{name} returned null."));

    private static int FirstRowNumber(string? text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text ?? "", "row-(\\d{4})");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    private static int FirstVisibleRowNumber(TextBox text, ScrollViewer scroll)
    {
        var presenter = text.GetVisualDescendants().OfType<TextPresenter>().Single();
        var y = presenter.TranslatePoint(default, scroll.Presenter!)!.Value.Y;
        var contents = text.Text!;
        foreach (var line in presenter.TextLayout.TextLines)
        {
            if (y + line.Height > 0)
            {
                var index = contents.LastIndexOf("row-", Math.Min(contents.Length - 1, line.FirstTextSourceIndex + 3),
                    StringComparison.Ordinal);
                if (index >= 0) return int.Parse(contents.AsSpan(index + 4, 4));
                return FirstRowNumber(contents);
            }
            y += line.Height;
        }
        throw new InvalidOperationException("No visible row");
    }

    private static int SelectionStart(TextBox text) => (int)text.GetType().GetProperty("SelectionStart")!.GetValue(text)!;
    private static int SelectionEnd(TextBox text) => (int)text.GetType().GetProperty("SelectionEnd")!.GetValue(text)!;
    private static string SelectedText(TextBox text) => text.Text!.Substring(SelectionStart(text), SelectionEnd(text) - SelectionStart(text));

    private static async Task AssertSelectedNeedleAfterAsync(TextBox text, int threshold)
    {
        await HeadlessTests.WaitForAsync(() => SelectedText(text) == "Needle" && SelectionStart(text) > threshold);
        Assert.True(SelectionStart(text) > threshold);
        Assert.Equal("Needle", SelectedText(text));
        Assert.Equal(SelectionEnd(text), text.CaretIndex);
    }

    private static async Task WriteAppend(string path, byte[] bytes)
    {
        await using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await file.WriteAsync(bytes);
        await file.FlushAsync();
    }
}
