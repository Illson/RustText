using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LogIndexOptInTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void FilterReadErrorTranslatesOnlyApplicationMessagesAtDisplayTime()
    {
        var original = Ui.Language;
        try
        {
            Ui.Initialize("ru");
            const string reason = "Файл изменился. Закройте фильтр и повторите попытку.";
            var error = new IOException(Ui.Text(reason));
            var literal = new IOException(reason);

            Ui.Initialize("en");
            const string prefix = "Could not read the log. ";
            Assert.Equal(prefix + "The file changed. Close the filter and try again.", LogView.FormatFilterReadError(error));
            Assert.Equal(prefix + reason, LogView.FormatFilterReadError(literal));
        }
        finally { Ui.Initialize(original); }
    }

    [Fact]
    public Task SmallLogKeepsAutomaticIndexingByDefault() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "small.log");
            await File.WriteAllTextAsync(path, "one\ntwo\nthree\n");
            var (window, log) = ShowLog(path);
            try
            {
                await HeadlessTests.WaitForAsync(() => Field<long>(log, "_indexedTo") == new FileInfo(path).Length);

                Assert.False(Field<bool>(log, "_indexPaused"));
                Assert.False(Field<bool>(log, "_indexOptIn"));
                Assert.Equal("Индексирование", Field<Button>(log, "_indexButton").Content);
            }
            finally
            {
                Close(window, log);
            }
        });

    [Fact]
    public Task SmallLogThatGrowsPastTheThresholdStopsAutomaticIndexing() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "growing.log");
            await File.WriteAllTextAsync(path, "one\ntwo\nthree\n");
            var initialLength = new FileInfo(path).Length;
            var (window, log) = ShowLog(path);
            try
            {
                await HeadlessTests.WaitForAsync(() => Field<long>(log, "_indexedTo") == initialLength);
                await using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    file.SetLength(128L * 1024 * 1024);
                }

                Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                await HeadlessTests.WaitForAsync(() => Field<bool>(log, "_indexPaused")
                    && !Field<bool>(log, "_indexBuilding")
                    && !Field<bool>(log, "_busy"));

                Assert.Equal(initialLength, Field<long>(log, "_indexedTo"));
                Assert.Equal("Индексировать весь файл", Field<Button>(log, "_indexButton").Content);
            }
            finally
            {
                Close(window, log);
            }
        });

    [Fact]
    public Task LargeLogOpensWithoutFullIndexAndExplainsTheAction() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            var (window, log) = ShowLog(path);
            try
            {
                await HeadlessTests.WaitForAsync(() => Field<LogPage?>(log, "_page") is not null
                    && !Field<bool>(log, "_busy"));

                var indexButton = Field<Button>(log, "_indexButton");
                Assert.StartsWith("first", Field<TextBox>(log, "_logText").Text);
                Assert.True(Field<bool>(log, "_indexPaused"));
                Assert.False(Field<bool>(log, "_indexBuilding"));
                Assert.Equal(0, Field<long>(log, "_indexedTo"));
                Assert.Equal("Индексировать весь файл", indexButton.Content);
                Assert.Contains("не индексируется автоматически", ToolTip.GetTip(indexButton)?.ToString());
            }
            finally
            {
                Close(window, log);
            }
        });

    [Fact]
    public Task EndOfUnindexedLogShowsPageNumbersUntilFileNumbersAreReady() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "unindexed.log");
            var row = new string('x', 192) + "\n";
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(row, 2_000)));
            var (window, log) = ShowLog(path, new LogTabState(WordWrap: true, IndexPaused: true, AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await (Task)Invoke(log, "GoToEndAsync")!;
                window.UpdateLayout();

                var gutter = Field<TextBlock>(log, "_lineGutterText");
                var labels = gutter.Text!.Split(Environment.NewLine);
                Assert.Contains(string.Empty, labels);
                Assert.Equal(Enumerable.Range(1, 80).Select(line => $"+{line}"), labels.Where(label => label.Length > 0));
                Assert.Equal(0, Field<long>(log, "_indexedTo"));
                Assert.True(log.TextPosition!.Value.IsPageLine);
                var offset = log.CurrentOffset;

                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => gutter.Text?.StartsWith("1.921", StringComparison.Ordinal) == true);
                Assert.Equal("2.000", gutter.Text!.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[^1]);
                Assert.Equal(offset, log.CurrentOffset);
                Assert.False(log.TextPosition!.Value.IsPageLine);
            }
            finally
            {
                Close(window, log);
            }
        });

    [Fact]
    public Task FilteredJumpWithoutIndexShowsPageMatchNumbers() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "unindexed-levels.log");
            var message = new string('x', 128);
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat($"[INF] {message}\n[ERR] {message}\n", 1_000)));
            var (window, log) = ShowLog(path, new LogTabState(IndexPaused: true, AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: 100 });
                await (Task)Invoke(log, "NavigateMinimapToRatioAsync", .75d)!;

                var gutter = Field<TextBlock>(log, "_lineGutterText");
                Assert.Equal(Enumerable.Range(1, 100).Select(line => $"+{line}"), gutter.Text!.Split(Environment.NewLine));
                Assert.Equal("Номера с «+» — в пределах страницы", Field<TextBlock>(log, "_lineNumberLabel").Text);
                Assert.Equal(0, Field<long>(log, "_indexedTo"));
                Invoke(log, "CloseInlineLevelFilter");
                Assert.Equal("Строки 1–80", Field<TextBlock>(log, "_lineNumberLabel").Text);
            }
            finally
            {
                Close(window, log);
            }
        });

    [Fact]
    public Task IndexReplacesUnknownNumbersOnAMixedFilterPage() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "mixed-levels.log");
            const int rowBytes = 135;
            var message = new string('x', 128);
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat($"[INF] {message}\n[ERR] {message}\n", 1_000)));
            var (window, log) = ShowLog(path, new LogTabState(IndexPaused: true, AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: 100 });
                await (Task)Invoke(log, "NavigateMinimapToRatioAsync", .55d)!;
                await HeadlessTests.WaitForAsync(() => Field<ScrollViewer?>(log, "_filteredLogScrollViewer") is { Viewport.Height: > 0 });
                var viewer = Field<ScrollViewer>(log, "_filteredLogScrollViewer");
                for (var wheel = 0; wheel < 2; wheel++)
                {
                    await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                    var previous = Field<FilterPage>(log, "_filteredPage").Rows[0].StartOffset;
                    viewer.Offset = default;
                    window.UpdateLayout();
                    Assert.True((bool)Invoke(log, "TryContinueFilteredScroll", 1d, null)!,
                        $"Expected to scroll back from {previous} at offset {viewer.Offset.Y}.");
                    await HeadlessTests.WaitForAsync(() => Field<CancellationTokenSource?>(log, "_filterReading") is null);
                    Assert.True(Field<FilterPage>(log, "_filteredPage").Rows[0].StartOffset < previous);
                }

                var gutter = Field<TextBlock>(log, "_lineGutterText");
                var before = gutter.Text!.Split(Environment.NewLine);
                Assert.False(before[0].StartsWith('+'));
                Assert.Contains(before, line => line.StartsWith('+'));
                var rows = Field<FilterPage>(log, "_filteredPage").Rows;
                var labels = rows.Select(row => LineNumbers.Format(row.StartOffset / rowBytes + 1)).ToArray();

                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => Field<long>(log, "_indexedTo") == 2_000 * rowBytes
                    && !gutter.Text!.Contains('+'));
                Assert.Equal(labels, gutter.Text!.Split(Environment.NewLine));
                Assert.Equal($"Строки {labels[0]}–{labels[^1]}", Field<TextBlock>(log, "_lineNumberLabel").Text);
            }
            finally
            {
                Close(window, log);
            }
        });

    [Fact]
    public Task ExplicitLargeLogIndexOptInRestoresAndCanBeCancelled() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            var (firstWindow, firstLog) = ShowLog(path);
            LogTabState optedIn;
            try
            {
                await HeadlessTests.WaitForAsync(() => Field<LogPage?>(firstLog, "_page") is not null
                    && !Field<bool>(firstLog, "_busy"));
                Invoke(firstLog, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => Field<bool>(firstLog, "_indexBuilding"));
                optedIn = firstLog.CaptureState();
                Assert.True(optedIn.IndexOptIn);
                Assert.False(optedIn.IndexPaused);
                Invoke(firstLog, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(firstLog, "_indexBuilding"));
            }
            finally
            {
                Close(firstWindow, firstLog);
            }

            var (restoredWindow, restoredLog) = ShowLog(path, optedIn);
            try
            {
                await HeadlessTests.WaitForAsync(() => Field<bool>(restoredLog, "_indexBuilding"));
                Assert.False(Field<bool>(restoredLog, "_indexPaused"));
                Assert.Equal("Индексирование", Field<Button>(restoredLog, "_indexButton").Content);
                Invoke(restoredLog, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(restoredLog, "_indexBuilding"));
            }
            finally
            {
                Close(restoredWindow, restoredLog);
            }
        });

    private static async Task<string> CreateLargeLogAsync(string directory)
    {
        var path = Path.Combine(directory, "large.log");
        await File.WriteAllTextAsync(path, "first line\nsecond line\n");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        file.SetLength(128L * 1024 * 1024);
        return path;
    }

    private static (Window Window, LogView Log) ShowLog(string path, LogTabState? state = null)
    {
        var log = new LogView(path, state: state);
        var window = new Window { Width = 900, Height = 700, Content = log };
        window.Show();
        return (window, log);
    }

    private static void Close(Window window, LogView log)
    {
        log.Dispose();
        window.Close();
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static object? Invoke(object owner, string name, params object?[] args) =>
        owner.GetType().GetMethod(name, Private)!.Invoke(owner, args);
}
