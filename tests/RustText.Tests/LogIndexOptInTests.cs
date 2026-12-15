using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RustText.Demo;
using RustText.Demo.Editor;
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
                var button = Field<Button>(log, "_indexButton");
                Assert.Equal("Индексирование", button.Content);

                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue && !Field<bool>(log, "_indexBuilding"));
                Invoke(log, "ToggleIndexing");
                Assert.Equal("Продолжить индекс", button.Content);
                Assert.DoesNotContain("Загружен", ToolTip.GetTip(button)?.ToString());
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

    [Fact]
    public Task ReopeningAndRestoringLargeLogUsesCompletedIndexWithoutOptingIntoScanning() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                Assert.Equal(3, log.KnownLineCount);
            }
            finally { Close(window, log); }

            using var file = LogDataReader.Open(path);
            if (LogIndexCache.Open(file, new(file, TextEncodingKind.Utf8), file.Length) is null) return;
            LogTabState? state = null;
            for (var pass = 0; pass < 2; pass++)
            {
                (window, log) = ShowLog(path, state);
                try
                {
                    await log.InitialPageLoad;
                    await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                    Assert.Equal(3, log.KnownLineCount);
                    Assert.Equal("Индекс готов", Field<Button>(log, "_indexButton").Content);
                    Assert.Contains("Загружен сохранённый индекс", ToolTip.GetTip(Field<Button>(log, "_indexButton"))?.ToString());
                    state = log.CaptureState();
                    Assert.True(state.IndexPaused);
                    Assert.False(state.IndexOptIn);
                    Assert.False(Field<bool>(log, "_indexBuilding"));
                    if (pass == 0) continue;

                    using (var append = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        append.Write("\nmore\n"u8);
                    Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                    await HeadlessTests.WaitForAsync(() => log.KnownLineCount is null);
                    Assert.Equal("", Field<TextBlock>(log, "_positionLabel").Text);
                    Assert.False(Field<bool>(log, "_indexBuilding"));
                    Invoke(log, "ToggleIndexing");
                    await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                    Assert.Equal(4, log.KnownLineCount);
                }
                finally { Close(window, log); }
            }
        });

    [Fact]
    public Task StartingASecondPassRechecksTheActualFileSizeEvenWithoutRefresh() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "crossing.log");
            File.WriteAllText(path, "first\n");
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    writer.SetLength(128L * 1024 * 1024);
                Invoke(log, "StartIndexIfNeeded");
                Assert.True(log.CaptureState().IndexPaused);
                Assert.False(Field<bool>(log, "_indexBuilding"));
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public Task ResumingAPausedCachedIndexRechecksTheWholeVersion(bool startPaused, bool truncate, bool append) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            using (var file = LogDataReader.Open(path))
            {
                var reader = new LogDataReader(file, TextEncodingKind.Utf8);
                var cache = LogIndexCache.Open(file, reader, file.Length);
                if (cache is null) return;
                var points = new List<LogLineCheckpoint>();
                await cache.BuildAsync(file, reader, points, points,
                    () => reader.ScanIndexAsync(default, file.Length, points.Add, default), default);
            }

            var state = new LogTabState(AutoRefresh: append, IndexPaused: startPaused, IndexOptIn: true);
            var (window, log) = ShowLog(path, state);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                Assert.Equal(3, log.KnownLineCount);
                if (!startPaused) Invoke(log, "ToggleIndexing");
                Assert.True(log.CaptureState().IndexPaused);
                Assert.True(log.CaptureState().IndexOptIn);
                Assert.False(Field<bool>(log, "_indexBuilding"));
                var modified = File.GetLastWriteTimeUtc(path);
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    if (truncate)
                    {
                        writer.SetLength(0);
                        writer.Write("one\n"u8);
                    }
                    else
                    {
                        // The bookmark's first and last 256 bytes do not cover this change.
                        writer.Position = 1024 * 1024;
                        writer.WriteByte((byte)'\n');
                        if (append)
                        {
                            writer.Position = writer.Length;
                            writer.Write("\nmore\n"u8);
                        }
                    }
                }
                File.SetLastWriteTimeUtc(path, modified);
                if (append)
                {
                    Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                    await HeadlessTests.WaitForAsync(() => log.KnownLineCount is null);
                    Assert.False(Field<bool>(log, "_indexBuilding"));
                    Assert.Equal("Продолжить индекс", Field<Button>(log, "_indexButton").Content);
                }
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(truncate ? 1 : append ? 5 : 4, log.KnownLineCount);
                Assert.Equal(new FileInfo(path).Length, Field<long>(log, "_indexedTo"));
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task ResumingUnchangedLogReusesVerifiedPointsEvenAfterCacheEviction() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            using var file = LogDataReader.Open(path);
            if (LogIndexCache.Open(file, new(file, TextEncodingKind.Utf8), file.Length) is null) return;
            using (var initial = new LogView(path, state: new LogTabState(IndexOptIn: true)))
            {
                await initial.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => initial.KnownLineCount.HasValue);
            }
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 3);
                var points = Field<List<LogLineCheckpoint>>(log, "_lineIndex");
                var cache = Assert.Single(Directory.GetFiles(profile, "*.bin", SearchOption.AllDirectories));
                File.Delete(cache);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Same(points, Field<List<LogLineCheckpoint>>(log, "_lineIndex"));
                Assert.Equal(3, log.KnownLineCount);
                Assert.False(log.CaptureState().IndexPaused);
                Assert.False(File.Exists(cache));
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData("one\n", 1, false)]
    [InlineData("one-two-three\n", 1, false)]
    [InlineData("one-two-three\n", 1, true)]
    [InlineData("one-two-three\nfour\n", 2, false)]
    public Task ResumingAfterRewriteDiscardsLiveCheckpoints(string rewritten, int expectedLines, bool autoRefresh) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "truncate.log");
            await File.WriteAllTextAsync(path, "one\ntwo\nthree\n");
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 3);
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, rewritten);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(expectedLines, log.KnownLineCount);
                Assert.Equal(rewritten.Length, Field<long>(log, "_indexedTo"));
                if (autoRefresh) Assert.Equal(rewritten.TrimEnd('\n'), Field<TextBox>(log, "_logText").Text);
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task ResumingRejectsAHiddenBoundaryInsideARewrittenUtf8Character() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "hidden-boundary.log");
            var left = new string('a', 300);
            var right = new string('b', 300);
            await File.WriteAllTextAsync(path, left + "\nX\n" + right);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 3);
                await (Task)Invoke(log, "NavigateAsync", 301L, true)!;
                await (Task)Invoke(log, "HideBeginningAsync")!;
                Assert.Equal(301L, Field<long>(log, "_hiddenOffset"));
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, left + "Я\n" + right);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 2 && !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(0L, Field<long>(log, "_hiddenOffset"));
                Assert.False(Field<Button>(log, "_trimButton").IsEnabled);
                Assert.Equal(left + "Я", Field<LogPage>(log, "_page").Rows[0].Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData("", 1)]
    [InlineData("first\n", 2)]
    public Task ResumingAfterMiddleRewriteRefreshesTheVisiblePageAtItsOffset(string prefix, int line) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "window.log");
            var left = new string('x', 300);
            var right = new string('y', 300);
            await File.WriteAllTextAsync(path, prefix + left + "\n" + right + "\n");
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == line + 1);
                await (Task)Invoke(log, "NavigateAsync", (long)prefix.Length, true)!;
                Assert.Equal(2, Field<LogPage>(log, "_page").Rows.Count);
                var snapshot = log.CaptureSearchSnapshot();
                Assert.True(log.IsSearchSnapshotCurrent(snapshot));
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + left + "-" + right + "\n");
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(line, log.KnownLineCount);
                Assert.Equal((long)prefix.Length, log.CurrentOffset);
                Assert.Single(Field<LogPage>(log, "_page").Rows);
                Assert.Equal(left + "-" + right, Field<TextBox>(log, "_logText").Text);
                Assert.False(log.IsSearchSnapshotCurrent(snapshot));
                Assert.Equal($"Строки {line}–{line}", Field<TextBlock>(log, "_lineNumberLabel").Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData("[ERR] before", "[INF] after!", "")]
    [InlineData("[ERR] before", "[INF] after!", "", "[INF] append\n")]
    [InlineData("[INF] before", "[ERR] after!", "[ERR] after!")]
    [InlineData("[ERR] before", "[ERR] after!", "[ERR] after!")]
    [InlineData("[ERR] before", "[ERR] after!", "[ERR] after!", "", true)]
    public Task ResumingAfterMiddleRewriteReappliesTheFilterOutsideTheSourcePage(
        string before, string after, string expected, string append = "", bool searchWhilePaused = false) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-rewrite.log");
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", 100));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + before + "\n" + suffix);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 141);
                Assert.True(Field<LogPage>(log, "_page").NextOffset <= prefix.Length);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is not null);
                Assert.Equal(before.StartsWith("[ERR]", StringComparison.Ordinal) ? before : "", log.VisibleLogText.Text);
                Field<TextBox>(log, "_searchBox").Text = "before";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                var hits = Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults");
                if (before.StartsWith("[ERR]", StringComparison.Ordinal)) Assert.Single(hits);
                var snapshot = log.CaptureSearchSnapshot();
                Assert.True(log.IsSearchSnapshotCurrent(snapshot));

                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + after + "\n" + suffix + append);
                File.SetLastWriteTimeUtc(path, modified);
                if (searchWhilePaused)
                {
                    // Search the new bytes without navigating away from the old filtered page.
                    log.FocusSearch();
                    Field<TextBox>(log, "_searchBox").Text = "after!";
                    await (Task)Invoke(log, "SearchAsync", false, false)!;
                    Assert.Equal(101, Assert.Single(hits).LineNumber);
                }
                Invoke(log, "ToggleIndexing");
                if (append.Length > 0)
                    await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 142);
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);

                Assert.Equal(append.Length > 0 ? 142 : 141, log.KnownLineCount);
                Assert.Equal(expected, log.VisibleLogText.Text);
                Assert.False(log.IsSearchSnapshotCurrent(snapshot));
                var page = Field<FilterPage>(log, "_filteredPage");
                if (expected.Length == 0) Assert.Empty(page.Rows);
                else Assert.Equal(101, Assert.Single(page.Rows).SourceLine);
                Assert.Equal(expected.Length == 0 ? "Совпадений нет" : "От строки 101",
                    Field<TextBlock>(log, "_filterStatus").Text);
                if (searchWhilePaused)
                {
                    Assert.Equal(101, Assert.Single(hits).LineNumber);
                    await log.NavigateMatchAsync(false);
                    Assert.Equal("after!", log.VisibleLogText.SelectedText);
                }
                else Assert.Empty(hits);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public Task ResumingFilteredSearchRejectsRewrittenHitsOnTheNextPage(bool allTabs, bool append, bool autoRefresh) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-next.log");
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", 100))
                + string.Concat(Enumerable.Repeat("[ERR] keep\n", 100));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + "[ERR] before\n" + suffix);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 241);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                var firstPage = log.VisibleLogText.Text;
                Assert.DoesNotContain("before", firstPage);
                LogView.LogSearchSnapshot snapshot;
                LogSearchHit hit;
                if (allTabs)
                {
                    snapshot = log.CaptureSearchSnapshot();
                    var results = await log.SearchSnapshotAsync(snapshot, new("before", false, true, false), null, 100, default);
                    hit = Assert.Single(results.Hits);
                }
                else
                {
                    log.FocusSearch();
                    Field<TextBox>(log, "_searchBox").Text = "before";
                    await (Task)Invoke(log, "SearchAsync", false, false)!;
                    snapshot = Field<LogView.LogSearchSnapshot>(log, "_searchSnapshot");
                    hit = Assert.Single(Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults"));
                }
                Assert.Equal(201, hit.LineNumber);
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + "[ERR] after!\n" + suffix + (append ? "[INF] append\n" : ""));
                File.SetLastWriteTimeUtc(path, modified);
                if (allTabs)
                {
                    // This local search already sees the rewrite. The stale workspace snapshot must
                    // not clear a newer set of results when the index finishes.
                    log.FocusSearch();
                    Field<TextBox>(log, "_searchBox").Text = "after!";
                    await (Task)Invoke(log, "SearchAsync", false, false)!;
                }
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);

                Assert.Equal(firstPage, log.VisibleLogText.Text);
                Assert.Equal(autoRefresh, log.AutoRefresh);
                Assert.False(log.IsSearchSnapshotCurrent(snapshot));
                Assert.False(await log.NavigateToSearchHitAsync(snapshot, hit));
                var hits = Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults");
                if (allTabs) Assert.Contains("after!", Assert.Single(hits).Preview);
                else Assert.Empty(hits);
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Assert.Equal("[ERR] after!", log.VisibleLogText.Text);
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task RestoredPausedIndexKeepsTheLineNumberOfAFreshFilteredSearchBeyondTheScanLimit() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-paused.log");
            // Fill the first filtered page, then put the hit beyond the 128 KiB lookup limit.
            var prefix = string.Concat(Enumerable.Repeat("[ERR] keep\n", 100))
                + string.Concat(Enumerable.Repeat("[INF] keep\n", 15_000));
            await File.WriteAllTextAsync(path, prefix + "[ERR] needle\n");
            var state = new LogTabState(AutoRefresh: false, IndexPaused: true, IndexOptIn: true);
            var (window, log) = ShowLog(path, state);
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                Assert.DoesNotContain("needle", log.VisibleLogText.Text);

                log.FocusSearch();
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await log.NavigateMatchAsync(false);

                Assert.Equal(0, Field<long>(log, "_indexedTo"));
                Assert.Equal("needle", log.VisibleLogText.SelectedText);
                Assert.Equal(15_101, Assert.Single(Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults")).LineNumber);
                Assert.Equal(15_101, Assert.Single(Field<FilterPage>(log, "_filteredPage").Rows).SourceLine);
                Assert.Equal($"От строки {LineNumbers.Format(15_101)}", Field<TextBlock>(log, "_filterStatus").Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public Task ResumingFilteredSearchChecksTheSourceLineEvenWhenHitBytesMatch(bool splitLine, bool autoRefresh) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-number.log");
            const string line = "[INF] keep\n";
            var prefix = string.Concat(Enumerable.Repeat(line, 100));
            var suffix = "[ERR] needle\n" + string.Concat(Enumerable.Repeat("[ERR] tail\n", 105));
            await File.WriteAllTextAsync(path, prefix + suffix);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh));
            try
            {
                FilterPage Page() => Field<FilterPage>(log, "_filteredPage");
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 206);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                log.FocusSearch();
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                var hits = Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults");
                var hit = Assert.Single(hits);
                var snapshot = Field<LogView.LogSearchSnapshot>(log, "_searchSnapshot");
                Assert.Equal(101, hit.LineNumber);
                var button = Assert.IsType<Button>(Assert.Single(Field<StackPanel>(log, "_searchResultButtons").Children));
                var workspace = log.CaptureSearchSnapshot();
                var page = await log.SearchSnapshotAsync(workspace, new("needle", false, true, false), null, 100, default);
                Assert.Equal(101, Assert.Single(page.Hits).LineNumber);
                Invoke(log, "ToggleIndexing");
                if (splitLine)
                {
                    // Insert an LF outside both the source viewport and the two bookmark samples.
                    var modified = File.GetLastWriteTimeUtc(path);
                    var space = 89 * line.Length + line.IndexOf(' ');
                    File.WriteAllText(path, prefix[..space] + "\n" + prefix[(space + 1)..] + suffix);
                    File.SetLastWriteTimeUtc(path, modified);
                }
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                var expected = splitLine ? 102 : 101;
                Assert.Equal(splitLine ? 207 : 206, log.KnownLineCount);
                await HeadlessTests.WaitForAsync(() => Page().Rows[0].SourceLine is not null);
                Assert.Equal(expected, Page().Rows[0].SourceLine);
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Assert.DoesNotContain("needle", log.VisibleLogText.Text);
                Assert.True(log.IsSearchSnapshotCurrent(snapshot));
                Assert.Equal(!splitLine, log.IsSearchSnapshotCurrent(workspace));
                Assert.Equal(expected, Assert.Single(hits).LineNumber);
                Assert.StartsWith($"{expected} · ", Assert.IsType<TextBlock>(button.Content).Text);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => log.VisibleLogText.SelectedText == "needle");
                Assert.Equal("needle", log.VisibleLogText.SelectedText);
                Assert.Equal(expected, Page().Rows[0].SourceLine);
                Assert.Equal($"От строки {expected}", Field<TextBlock>(log, "_filterStatus").Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ResumingAfterAnAppendPreservesCompletedFilteredSearchHits(bool refreshLongLine) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-append.log");
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", 100));
            await File.WriteAllTextAsync(path, prefix + "[ERR] needle\n[ERR] partial");
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 102);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: 2 });
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                var hits = Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults");
                var hit = Assert.Single(hits);
                var snapshot = log.CaptureSearchSnapshot();

                Invoke(log, "ToggleIndexing");
                var appended = refreshLongLine ? new string('x', 40_000) : "another";
                File.AppendAllText(path, " completed\n[ERR] " + appended + "\n");
                if (refreshLongLine)
                {
                    Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                    await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text?.Length > 40_000
                        && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                    Assert.Same(hit, Assert.Single(hits));
                }
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 103
                    && Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: >= 3 }
                    && !Field<bool>(log, "_indexBuilding") && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.Same(hit, Assert.Single(hits));
                Assert.True(log.IsSearchSnapshotCurrent(snapshot));
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task BackFindsEarlierMatchesAfterTheScrolledFilterWindowBecomesEmpty() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-wheel-rewrite.log");
            var prefix = string.Concat(Enumerable.Repeat("[ERR] keep\n[INF] keep\n", 40));
            var middle = string.Concat(Enumerable.Repeat("[ERR] gone\n", 185));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + middle + suffix);
            var (window, log) = ShowLog(path);
            try
            {
                window.Height = 420;
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 305);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<ScrollViewer?>(log, "_filteredLogScrollViewer")
                    is { ScrollBarMaximum.Y: > 100 } && Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                var viewer = Field<ScrollViewer>(log, "_filteredLogScrollViewer");
                viewer.Offset = new Avalonia.Vector(0, viewer.ScrollBarMaximum.Y);
                window.UpdateLayout();
                Assert.True((bool)Invoke(log, "TryContinueFilteredScroll", -1d, null)!);
                await HeadlessTests.WaitForAsync(() => Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.True(Field<FilterCursor>(log, "_filterCurrent").Offset > prefix.Length);
                var back = Field<Button>(log, "_previousButton");
                Assert.True(back.IsEnabled);

                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + middle.Replace("[ERR]", "[INF]", StringComparison.Ordinal) + suffix);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.Empty(Field<FilterPage>(log, "_filteredPage").Rows);
                Assert.True(back.IsEnabled);
                await (Task)Invoke(log, "NavigateFilteredAsync", false)!;
                var rows = Field<FilterPage>(log, "_filteredPage").Rows;
                Assert.Equal(40, rows.Count);
                Assert.All(rows, row => Assert.Equal("[ERR] keep", row.Text));
                Assert.False(back.IsEnabled);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResumingAfterAnAppendChecksTheSourcePageBehindTheFilter(bool tickBeforeResume) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "rewritten-and-appended.log");
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", 30));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 110));
            await File.WriteAllTextAsync(path, prefix + "[ERR] before\n" + suffix);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 141);
                Assert.True(Field<LogPage>(log, "_page").HasMore);
                Assert.Equal("[ERR] before", Field<LogPage>(log, "_page").Rows[30].Text);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text == "[ERR] before");

                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + "[INF] after!\n" + suffix + "[INF] append\n");
                File.SetLastWriteTimeUtc(path, modified);
                if (tickBeforeResume) Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 142 && !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.Empty(Field<FilterPage>(log, "_filteredPage").Rows);
                Invoke(log, "CloseInlineLevelFilter");
                Assert.Equal("[INF] after!", log.VisibleLogText.Text!.Split(Environment.NewLine)[30]);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    [InlineData(true, true, 512)]
    [InlineData(true, true, 8192)]
    public Task ResumingPreservesTheCurrentFilteredWindowAndItsBackStack(
        bool rewriteSourcePage, bool addLine = false, int lastPadding = 0) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "filtered-position.log");
            const string row = "[ERR] prefix\n";
            var prefix = string.Concat(Enumerable.Repeat(row, 99)) + "[ERR] prefix" + new string('x', lastPadding) + "\n";
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + "[ERR] before\n" + suffix);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 141);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Assert.Equal("[ERR] before", log.VisibleLogText.Text);
                log.VisibleLogText.SelectionStart = 2;
                log.VisibleLogText.SelectionEnd = 8;
                var generation = Field<long>(log, "_filterGeneration");
                var versioned = Field<LogIndexCache?>(log, "_filterVersion") is not null;
                async Task Resume()
                {
                    Invoke(log, "ToggleIndexing");
                    await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                        && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                }

                Invoke(log, "ToggleIndexing");
                await Resume();
                if (versioned) Assert.Equal(generation, Field<long>(log, "_filterGeneration"));
                Assert.Equal(2, log.VisibleLogText.SelectionStart);
                Assert.Equal(8, log.VisibleLogText.SelectionEnd);

                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                if (rewriteSourcePage)
                {
                    // Change row 51 on the hidden source page without moving any offsets.
                    var middle = 50 * row.Length;
                    var changed = addLine ? "[ERR]\nchange\n" : "[ERR] change\n";
                    prefix = prefix[..middle] + changed + prefix[(middle + row.Length)..];
                }
                File.WriteAllText(path, prefix + "[ERR] after!\n" + suffix);
                File.SetLastWriteTimeUtc(path, modified);
                await Resume();
                Assert.Equal("[ERR] after!", log.VisibleLogText.Text);
                Assert.Equal(prefix.Length, Field<FilterCursor>(log, "_filterCurrent").Offset);
                Assert.Equal(addLine ? 102 : 101, Assert.Single(Field<FilterPage>(log, "_filteredPage").Rows).SourceLine);
                await (Task)Invoke(log, "NavigateFilteredAsync", false)!;
                Assert.Equal(0, Field<FilterPage>(log, "_filteredPage").Rows[0].StartOffset);
                if (rewriteSourcePage)
                {
                    var changed = addLine ? "[ERR]" : "[ERR] change";
                    Assert.Equal(changed, Field<FilterPage>(log, "_filteredPage").Rows[50].Text);
                    Invoke(log, "CloseInlineLevelFilter");
                    Assert.Equal(changed, Field<LogPage>(log, "_page").Rows[50].Text);
                }
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResumingReclassifiesAContinuationAndRespectsANewLevelSelection(bool advanceWhilePaused) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "continued-filter.log");
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", 100));
            var suffix = new string('x', 3 * LogDataReader.DefaultPageBytes) + "\n[WRN] warning\n";
            await File.WriteAllTextAsync(path, prefix + "[ERR] " + suffix);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 102);
                await log.ShowLevelFilterAsync();
                var panel = Field<LogLevelFilterPanel>(log, "_levelFilter");
                panel.SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Assert.True(Field<FilterPage>(log, "_filteredPage").Rows[0].Continuation);
                var middle = Field<FilterCursor>(log, "_filterCurrent").Offset;
                if (!advanceWhilePaused) await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + "[INF] " + suffix);
                File.SetLastWriteTimeUtc(path, modified);
                if (advanceWhilePaused) await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Assert.True(Field<FilterCursor>(log, "_filterCurrent").Offset > middle);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.Empty(Field<FilterPage>(log, "_filteredPage").Rows);

                await (Task)Invoke(log, "NavigateFilteredAsync", false)!;
                Assert.Equal(middle, Field<FilterCursor>(log, "_filterCurrent").Offset);
                Assert.Empty(Field<FilterPage>(log, "_filteredPage").Rows);

                Invoke(log, "RecheckFilteredPage");
                panel.SetLevels(LogLevel.Warning);
                await HeadlessTests.WaitForAsync(() => Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.Equal("[WRN] warning", log.VisibleLogText.Text);
                Assert.Equal(102, Assert.Single(Field<FilterPage>(log, "_filteredPage").Rows).SourceLine);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, true)]
    public Task ResumingWithAFilterCursorOnTheMovedNewlineCountsTheNextRow(
        bool autoRefresh, bool wheel, bool shiftLeft, bool jumpBySearch = false) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "moved-separator.log");
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", 100))
                + string.Concat(Enumerable.Repeat("[ERR] prefix\n", 99));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + "[ERR] prefix\n[ERR] before\n" + suffix);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 241);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                if (autoRefresh)
                {
                    if (jumpBySearch)
                    {
                        log.FocusSearch();
                        Field<TextBox>(log, "_searchBox").Text = "before";
                        await (Task)Invoke(log, "SearchAsync", false, false)!;
                        await log.NavigateMatchAsync(false);
                        Assert.Equal("before", log.VisibleLogText.SelectedText);
                    }
                    else await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                    Assert.Equal("[ERR] before", log.VisibleLogText.Text);
                }
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                // The old cursor now points either to the LF or to the E after the opening bracket.
                var previous = shiftLeft ? "[ERR] prefi" : "[ERR] prefixx";
                var current = shiftLeft ? "[ERR] after!!" : "[ERR] after";
                File.WriteAllText(path, prefix + previous + "\n" + current + "\n" + suffix);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                if (!autoRefresh)
                {
                    Assert.EndsWith("[ERR] prefix", log.VisibleLogText.Text);
                    await AdvanceFilteredPageAsync(window, log, wheel);
                }
                var rows = Field<FilterPage>(log, "_filteredPage").Rows;
                if (!wheel) Assert.Single(rows);
                Assert.EndsWith(wheel ? Environment.NewLine + current : current, log.VisibleLogText.Text);
                Assert.False(rows[^1].Continuation);
                Assert.Equal(prefix.Length + previous.Length + 1, rows[^1].StartOffset);
                Assert.Equal(201, rows[^1].SourceLine);
                Assert.Equal(201, Field<long?[]>(log, "_filteredSourceLineNumbers")[^1]);

                await (Task)Invoke(log, "NavigateFilteredAsync", false)!;
                Assert.Equal(101, Field<FilterPage>(log, "_filteredPage").Rows[0].SourceLine);
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                Assert.EndsWith(current, log.VisibleLogText.Text);
                Assert.Equal(201, Field<FilterPage>(log, "_filteredPage").Rows[^1].SourceLine);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task PausedFilterFindsANewMatchBeforeTheOldNextPage(bool wheel, bool splitLastRecord) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "new-match-between-pages.log");
            var prefix = string.Concat(Enumerable.Repeat("[ERR] keep\n", 100));
            var before = splitLastRecord ? prefix[..^1] + "-----------\n" : prefix + "[INF] new!\n";
            var suffix = "[ERR] last\n" + string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, before + suffix);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false, IndexPaused: true));
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                var page = Field<FilterPage>(log, "_filteredPage");
                Assert.Equal(before.Length, page.Next?.Offset);
                var frozen = log.VisibleLogText.Text;

                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + "[ERR] new!\n" + suffix);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 142 && !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(frozen, log.VisibleLogText.Text);

                await AdvanceFilteredPageAsync(window, log, wheel);
                CheckMatches();
                await (Task)Invoke(log, "NavigateFilteredAsync", false)!;
                Assert.Equal(1, Field<FilterPage>(log, "_filteredPage").Rows[0].SourceLine);
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                CheckMatches();

                void CheckMatches()
                {
                    Assert.EndsWith("[ERR] new!" + Environment.NewLine + "[ERR] last", log.VisibleLogText.Text);
                    var rows = Field<FilterPage>(log, "_filteredPage").Rows;
                    Assert.Equal(101, rows[^2].SourceLine);
                    Assert.Equal(102, rows[^1].SourceLine);
                    Assert.Single(rows, row => row.Text == "[ERR] new!");
                }
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public Task ShorteningThePenultimateRecordDoesNotHideTheNextFilteredPage(
        bool autoRefresh, bool wheel, bool sameWidth = false) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "moved-last-record.log");
            var prefix = string.Concat(Enumerable.Repeat("[ERR] keep\n", 98));
            var suffix = string.Concat(Enumerable.Repeat("[INF] tail\n", 40));
            await File.WriteAllTextAsync(path, prefix + "[ERR] 12345678keep\n[ERR] z\n[ERR] before\n" + suffix);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 141);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                var previous = Field<FilterPage>(log, "_filteredPage").Rows[^1];
                Assert.Equal("[ERR] z", previous.Text);
                if (autoRefresh)
                {
                    await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                    Assert.Equal("[ERR] before", log.VisibleLogText.Text);
                }

                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                // Line 101 now starts exactly where line 100 used to begin.
                var match = sameWidth ? "[ERR] a" : "[ERR] after!12345678";
                var padding = sameWidth ? new string('x', 13) : "";
                File.WriteAllText(path, prefix + "[ERR] keep\n[ERR] z\n" + match + "\n" + padding + suffix);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                if (!autoRefresh) await AdvanceFilteredPageAsync(window, log, wheel);
                var rows = Field<FilterPage>(log, "_filteredPage").Rows;
                if (!wheel) Assert.Single(rows);
                var last = Assert.Single(rows, row => row.Text == match);
                Assert.Equal(previous.StartOffset, last.StartOffset);
                Assert.Equal(101, last.SourceLine);
                Assert.False(last.Continuation);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true, 270, 98, "end", "end", true)]
    [InlineData(false, 270, 98, "end", "end", true)]
    [InlineData(true, 270, 97, "end", "hit")]
    [InlineData(false, 270, 97, "end", "hit")]
    [InlineData(true, 270, 97, "pen", "end")]
    [InlineData(false, 270, 97, "pen", "end")]
    [InlineData(true, 270, 97, "end", "end")]
    [InlineData(false, 270, 97, "end", "end")]
    [InlineData(true, 17000, 94, "end", "hit")]
    [InlineData(false, 17000, 94, "end", "hit")]
    [InlineData(true, 17000, 94, "end", "end")]
    [InlineData(false, 17000, 94, "end", "end")]
    public Task ResumingDoesNotSkipANearDuplicateAtTheFilteredPageBoundary(
        bool autoRefresh, int padding, int shortRows, string priorSuffix, string targetSuffix, bool hidden = false) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "near-duplicate.log");
            var prefix = string.Concat(Enumerable.Repeat("[ERR] keep\n", shortRows));
            string Row(string suffix) => "[ERR] " + new string('a', padding) + suffix + "\n";
            var size = Row("end").Length;
            var target = Row(targetSuffix);
            // Move the target into the exact byte range of the last record on page one.
            // At 17,000 characters the last three records on page one each take two frames.
            string Content(bool moved) => prefix + (hidden ? "[INF] " : "[ERR] ") + new string('b', moved ? 0 : size)
                + "cut\n" + Row(priorSuffix) + Row("end") + target
                + "[INF] " + new string('c', moved ? size + 300 : 300) + "\n";
            await File.WriteAllTextAsync(path, Content(false));
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == shortRows + 5);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                Assert.EndsWith("end", Field<FilterPage>(log, "_filteredPage").Rows[^1].Text);
                if (autoRefresh)
                {
                    await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                    CheckTarget();
                }
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, Content(true));
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                if (!autoRefresh) await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                CheckTarget();

                void CheckTarget()
                {
                    var rows = Field<FilterPage>(log, "_filteredPage").Rows;
                    Assert.Equal(target[..^1], string.Concat(rows.Select(row => row.Text)));
                    Assert.All(rows, row => Assert.Equal(shortRows + 4, row.SourceLine));
                    Assert.False(rows[0].Continuation);
                }
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(98, 0, "[ERR] after!!")]
    [InlineData(98, 1, "[ERR] after!!!")]
    [InlineData(99, 2, "[ERR] after!!!!")]
    public Task PausedFilterKeepsTheNextMatchWhenTheLastContinuationShrinksToANewline(
        int shortRows, int trim, string expected) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "shorter-continuation.log");
            var prefix = string.Concat(Enumerable.Repeat("[ERR] keep\n", shortRows))
                + "[ERR] " + new string('x', LogDataReader.DefaultFrameBytes - 6);
            await File.WriteAllTextAsync(path, prefix + "x\n[ERR] before\n");
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false, IndexPaused: true));
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                var previous = Field<FilterPage>(log, "_filteredPage").Rows[^1];
                // With 99 short rows the continuation itself starts the next page.
                Assert.Equal(shortRows == 98, previous.Continuation);
                if (previous.Continuation) Assert.Equal("x", previous.Text);
                else Assert.Equal(LogDataReader.DefaultFrameBytes, previous.Text.Length);

                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix[..^trim] + "\n" + expected + "\n");
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                var expectedLine = shortRows + 2;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == expectedLine && !Field<bool>(log, "_indexBuilding"));
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                var next = Assert.Single(Field<FilterPage>(log, "_filteredPage").Rows);
                Assert.Equal(expected, next.Text);
                Assert.Equal(prefix.Length - trim + 1, next.StartOffset);
                Assert.Equal(expectedLine, next.SourceLine);
                Assert.False(next.Continuation);
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task PausedFilterResumesInsideAnUnchangedLongRecordWithoutRepeatingItsHeader() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "continued-record.log");
            await File.WriteAllTextAsync(path, "[ERR] header " + new string('x', 2 * LogDataReader.DefaultPageBytes) + "\n");
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false, IndexPaused: true));
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage")?.Next is not null);
                var end = Field<FilterPage>(log, "_filteredPage").Rows[^1].EndOffset;
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 1 && !Field<bool>(log, "_indexBuilding"));
                await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
                var first = Field<FilterPage>(log, "_filteredPage").Rows[0];
                Assert.True(first.Continuation);
                Assert.Equal(end, first.StartOffset);
                Assert.Equal(1, first.SourceLine);
                Assert.DoesNotContain("header", log.VisibleLogText.Text);
            }
            finally { Close(window, log); }
        });

    private static async Task AdvanceFilteredPageAsync(Window window, LogView log, bool wheel)
    {
        if (!wheel)
        {
            await (Task)Invoke(log, "NavigateFilteredAsync", true)!;
            return;
        }
        await HeadlessTests.WaitForAsync(() => Field<ScrollViewer?>(log, "_filteredLogScrollViewer")
            is { ScrollBarMaximum.Y: > 0 });
        var viewer = Field<ScrollViewer>(log, "_filteredLogScrollViewer");
        viewer.Offset = new Avalonia.Vector(0, viewer.ScrollBarMaximum.Y);
        window.UpdateLayout();
        Assert.True((bool)Invoke(log, "TryContinueFilteredScroll", -1d, null)!);
        await HeadlessTests.WaitForAsync(() => Field<CancellationTokenSource?>(log, "_filterReading") is null);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(100)]
    public Task AVerifiedIndexDoesNotCertifyAnOlderFilteredPage(int prefixLines) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            var prefix = string.Concat(Enumerable.Repeat("[INF] keep\n", prefixLines));
            var suffix = string.Concat(Enumerable.Repeat("[ERR] tail\n", 100));
            void WriteWindow(string message)
            {
                using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                writer.Write(System.Text.Encoding.UTF8.GetBytes(prefix + "[ERR] " + message + "\n" + suffix));
            }
            WriteWindow("before");
            var (window, log) = ShowLog(path, new LogTabState(Encoding: TextEncodingKind.Utf8, IndexPaused: true));
            try
            {
                await log.InitialPageLoad;
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: 100 });
                Assert.Equal("[ERR] before", Field<FilterPage>(log, "_filteredPage").Rows[0].Text);
                log.SetAutoRefresh(false);
                var modified = File.GetLastWriteTimeUtc(path);
                WriteWindow("after!");
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue && !Field<bool>(log, "_indexBuilding"));
                Assert.Equal("[ERR] before", Field<FilterPage>(log, "_filteredPage").Rows[0].Text);
                var version = Field<LogIndexCache?>(log, "_indexVersion");
                var points = Field<List<LogLineCheckpoint>>(log, "_lineIndex");

                Invoke(log, "ToggleIndexing");
                log.SetAutoRefresh(true);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && Field<CancellationTokenSource?>(log, "_filterReading") is null);
                Assert.Equal("[ERR] after!", Field<FilterPage>(log, "_filteredPage").Rows[0].Text);
                if (prefixLines < LogDataReader.DefaultPageSize)
                {
                    Invoke(log, "CloseInlineLevelFilter");
                    Assert.Equal("[ERR] after!", log.VisibleLogText.Text!.Split(Environment.NewLine)[prefixLines]);
                }
                if (version is not null) Assert.Same(points, Field<List<LogLineCheckpoint>>(log, "_lineIndex"));
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task ResumingAfterRewriteKeepsAnUnsavedPageUntilDiscarded() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "editing.log");
            await File.WriteAllTextAsync(path, "old\n");
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: true, EditPages: true));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 1);
                var editor = Field<AvaloniaEdit.TextEditor>(log, "_pageEditor");
                editor.Document.Insert(0, "!");
                Invoke(log, "ToggleIndexing");
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, "new\n");
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.True(log.CaptureState().IndexPaused);
                Assert.True(log.HasPendingEdit);
                Assert.Equal("!old\n", editor.Text);

                log.DiscardPageEdits();
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.False(log.CaptureState().IndexPaused);
                Assert.Equal("new\n", editor.Text);
                Assert.Equal(1, log.KnownLineCount);
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task ResumingAfterRotationUsesTheNewFileAtTheSamePath() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "rotate.log");
            await File.WriteAllTextAsync(path, "a\nb\n");
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 2);
                Invoke(log, "ToggleIndexing");
                File.Move(path, path + ".old");
                await File.WriteAllTextAsync(path, "new\n");
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(1, log.KnownLineCount);
                Assert.Equal("new", Field<TextBox>(log, "_logText").Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData("a\nb\nc\nd\ne\nf\ng\nh\ni\nj\n", 10)]
    [InlineData("a\nb\n", 2)]
    [InlineData("a", 1)]
    [InlineData("", 0)]
    public Task ResumingAfterUtf16RewriteResetsPageAndNavigation(string rewritten, int expectedLines) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "utf16.log");
            await File.WriteAllTextAsync(path, "old\nlast\n", System.Text.Encoding.Unicode);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 2);
                await (Task)Invoke(log, "NavigateAsync", 10L, true)!;
                Assert.Equal(2, log.CaptureState().HiddenOffset);
                Assert.NotEmpty(Field<List<long>>(log, "_previousOffsets"));
                Invoke(log, "ToggleIndexing");
                await File.WriteAllTextAsync(path, rewritten);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(expectedLines, log.KnownLineCount);
                Assert.Equal(0, log.CaptureState().HiddenOffset);
                Assert.Empty(Field<List<long>>(log, "_previousOffsets"));
                Assert.Equal(rewritten.TrimEnd('\n').ReplaceLineEndings(), Field<TextBox>(log, "_logText").Text);
                Field<TextBox>(log, "_percentBox").Text = "50";
                await (Task)Invoke(log, "JumpByPercentageAsync")!;
                await (Task)Invoke(log, "NavigateAsync", log.CaptureState().HiddenOffset, true)!;
                Assert.Equal(0, log.CurrentOffset);
                Assert.Equal(rewritten.TrimEnd('\n').ReplaceLineEndings(), Field<TextBox>(log, "_logText").Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ResumingAfterBomRemovalIncludesTheFirstBytes(bool paused) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "bom.log");
            await File.WriteAllTextAsync(path, "old\n", System.Text.Encoding.UTF8);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 1);
                Assert.Equal(3, Field<LogDataReader>(log, "_reader").PreambleLength);
                var originalLength = new FileInfo(path).Length;
                if (paused) Invoke(log, "ToggleIndexing");
                else Invoke(log, "ResetLineIndex", true);
                await File.WriteAllTextAsync(path, "a\nb\n");
                if (paused) Invoke(log, "ToggleIndexing");
                // Simulate truncation after the indexer captured the original length.
                else await (Task)Invoke(log, "BuildLineIndexAsync", originalLength)!;
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(2, log.KnownLineCount);
                Assert.Equal(0, Field<LogDataReader>(log, "_reader").PreambleLength);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LateSearchPageUsesTheRebuiltIndexBeforePublication(bool splitLine) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "late-search.log");
            var prefix = new string('x', LogIndexCache.Step - 1) + "\n";
            const string tail = "needle needle\n";
            await File.WriteAllTextAsync(path, prefix + tail);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 2 && !Field<bool>(log, "_indexBuilding"));
                Invoke(log, "ToggleIndexing");
                if (splitLine) File.WriteAllText(path, prefix[..300] + "\n" + prefix[301..] + tail);

                // The snapshot sees the new file but the cursor still uses the paused checkpoint.
                var snapshot = log.CaptureSearchSnapshot();
                var worker = new TaskCompletionSource<LogSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = (Task<LogSearchPage>)Invoke(log, "FinishSearchAsync", snapshot, worker.Task, CancellationToken.None)!;
                var page = (LogSearchPage)Invoke(log, "SearchFile", snapshot, new SearchOptions("needle", false, true, false),
                    new LogSearchCursor(prefix.Length, 0), 32, long.MaxValue, CancellationToken.None)!;
                Assert.Equal(2, page.Hits.Count);
                Assert.All(page.Hits, hit => Assert.Equal(2, hit.LineNumber));

                // Hold delivery until the recheck has run with no published hits.
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                worker.SetResult(page);
                var result = await pending;
                Assert.True(log.IsSearchSnapshotCurrent(snapshot));
                Assert.Same(result.Hits, snapshot.WorkspaceHits);
                Assert.Equal(2, result.Hits.Count);
                Assert.All(result.Hits, hit => Assert.Equal(splitLine ? 3 : 2, hit.LineNumber));
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task AppendWhilePublishingIndexIsStillIndexedAfterSearchRecheck() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "late-append.log");
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("needle\n", 100)));
            var (window, log) = ShowLog(path, new LogTabState(IndexPaused: true, AutoRefresh: true));
            try
            {
                await log.InitialPageLoad;
                Assert.True(Field<LogPage>(log, "_page").HasMore);
                log.FocusSearch();
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                var appended = false;
                Field<TextBlock>(log, "_positionLabel").PropertyChanged += (_, _) =>
                {
                    if (appended || log.KnownLineCount != 100) return;
                    appended = true;
                    File.AppendAllText(path, "extra\n");
                    Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                };
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.True(appended);
                Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                Assert.Equal(101, log.KnownLineCount);
                Assert.Equal(new FileInfo(path).Length, Field<long>(log, "_indexedTo"));
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public Task SearchCannotContinueInsideACrlfAfterIndexResume(string language) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "moved-search-boundary.log");
            var prefix = string.Concat(Enumerable.Repeat("needle\n", 31)) + "needle\r";
            await File.WriteAllTextAsync(path, prefix + "Xneedle\n");
            var (window, log) = ShowLog(path, new LogTabState(IndexPaused: true, AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                log.FocusSearch();
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                Assert.Equal(prefix.Length, Field<LogSearchCursor>(log, "_searchCursor").Offset);

                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix + "\nneedle\n");
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(33, log.KnownLineCount);
                Ui.Initialize(language);
                await (Task)Invoke(log, "SearchAsync", true, false)!;
                Assert.Empty(Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults"));
                Assert.Equal(Ui.Text("Файл изменился. Повторите поиск."), Field<TextBlock>(log, "_searchStatusText").Text);
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                await (Task)Invoke(log, "SearchAsync", true, false)!;
                Assert.Equal(33, Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults")[^1].LineNumber);
            }
            finally { Ui.Initialize("ru"); Close(window, log); }
        });

    [Theory]
    [InlineData(false, 33)]
    [InlineData(true, 32)]
    public Task FirstIndexFillsMissingLineNumbersOnLaterSearchPages(bool sharedRow, int expectedLine) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "continued-search.log");
            var row = new string('x', 5000) + "needle\n";
            var prefix = string.Concat(Enumerable.Repeat(row, 31));
            await File.WriteAllTextAsync(path, prefix + (sharedRow ? "needle needle\n" : row + row));
            var (window, log) = ShowLog(path, new LogTabState(IndexPaused: true, AutoRefresh: false));
            try
            {
                await log.InitialPageLoad;
                log.FocusSearch();
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                await (Task)Invoke(log, "SearchAsync", true, false)!;
                var hits = Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults");
                Assert.Equal(33, hits.Count);
                Assert.Equal(32, hits[^2].LineNumber);
                Assert.Null(hits[^1].LineNumber);

                var workspace = log.CaptureSearchSnapshot();
                var result = await log.SearchSnapshotAsync(workspace, new SearchOptions("needle", false, true, false),
                    new LogSearchCursor(prefix.Length, 0), 1, CancellationToken.None);
                Assert.Null(Assert.Single(result.Hits).LineNumber);

                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.True(log.IsSearchSnapshotCurrent(workspace));
                Assert.Equal(expectedLine, log.KnownLineCount);
                Assert.Equal(expectedLine, hits[^1].LineNumber);
                var button = Assert.IsType<Button>(Field<StackPanel>(log, "_searchResultButtons").Children[^1]);
                Assert.StartsWith($"{expectedLine} · ", Assert.IsType<TextBlock>(button.Content).Text);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public Task FirstIndexAfterPrefixRewriteRefreshesKnownPageAndSearchLineNumbers(bool autoRefresh, bool filtered) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "first-index.log");
            var prefix = new string('x', 600) + "\n";
            var tail = "[ERR] needle\n" + new string('y', 300) + "\n";
            await File.WriteAllTextAsync(path, prefix + tail);
            var (window, log) = ShowLog(path, new LogTabState(IndexPaused: true, AutoRefresh: autoRefresh));
            try
            {
                await log.InitialPageLoad;
                await (Task)Invoke(log, "NavigateAsync", (long)prefix.Length, true)!;
                if (filtered)
                {
                    await log.ShowLevelFilterAsync();
                    Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                    await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: 1 });
                }
                log.FocusSearch();
                Field<TextBox>(log, "_searchBox").Text = "needle";
                await (Task)Invoke(log, "SearchAsync", false, false)!;
                var hits = Field<IReadOnlyList<LogSearchHit>>(log, "_searchResults");
                var gutter = Field<TextBlock>(log, "_lineGutterText");
                Assert.Equal(0, Field<long>(log, "_indexedTo"));
                Assert.StartsWith("2", gutter.Text);
                Assert.Equal(2, Assert.Single(hits).LineNumber);

                // Keep the visible page, length, timestamp and both bookmark samples unchanged.
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, prefix[..300] + "\n" + prefix[301..] + tail);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding")
                    && !log.TextPosition!.Value.IsPageLine && gutter.Text?.StartsWith('+') == false);
                Assert.Equal(4, log.KnownLineCount);
                Assert.Equal(3, Assert.Single(hits).LineNumber);
                Assert.StartsWith("3", gutter.Text);
                Assert.Equal(3, log.TextPosition!.Value.Line);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ResumingAfterRewriteRechecksAnIncompletePrefix(bool autoRefresh) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "prefix.log");
            var block = new string('x', LogIndexCache.Step - 1);
            var tail = new string('y', 300) + "\n"; // Keep both 256-byte samples identical.
            await File.WriteAllTextAsync(path, block + "\n" + tail);
            var (window, log) = ShowLog(path, new LogTabState(AutoRefresh: autoRefresh, IndexPaused: true));
            try
            {
                await log.InitialPageLoad;
                // Publish one block as a cancelled scan would, without racing disk speed.
                var reader = Field<LogDataReader>(log, "_reader");
                var points = Field<List<LogLineCheckpoint>>(log, "_lineIndex");
                await reader.ScanIndexAsync(default, LogIndexCache.Step, points.Add, default);
                Invoke(log, "PublishIndexProgress", reader, points, null);
                Assert.Equal(LogIndexCache.Step, Field<long>(log, "_indexedTo"));
                Assert.Null(log.KnownLineCount);
                var modified = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, block + "-" + tail);
                File.SetLastWriteTimeUtc(path, modified);
                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(1, log.KnownLineCount);
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task ReindexingRefreshesVisibleAndRememberedFilteredLineNumbers() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            var errorsOffset = new FileInfo(path).Length + 1;
            const string error = "[ERR] failure\n";
            await File.AppendAllTextAsync(path, "\n" + string.Concat(Enumerable.Repeat(error, 201))
                + "[INF] an intermediate message\n" + string.Concat(Enumerable.Repeat(error, 109)));
            using var file = LogDataReader.Open(path);
            if (LogIndexCache.Open(file, new(file, TextEncodingKind.Utf8), file.Length) is null) return;
            LogTabState state;
            using (var initial = new LogView(path, state: new LogTabState(IndexOptIn: true)))
            {
                await initial.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => initial.KnownLineCount.HasValue);
                Assert.Equal(314, initial.KnownLineCount);
                state = initial.CaptureState() with { IndexPaused = true, HiddenOffset = errorsOffset, Offset = errorsOffset };
            }

            var (window, log) = ShowLog(path, state);
            try
            {
                FilterPage Page() => Field<FilterPage>(log, "_filteredPage");
                Task Navigate(bool forward) => (Task)Invoke(log, "NavigateFilteredAsync", forward)!;
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                await log.ShowLevelFilterAsync();
                Field<LogLevelFilterPanel>(log, "_levelFilter").SetLevels(LogLevel.Error);
                await HeadlessTests.WaitForAsync(() => Field<FilterPage?>(log, "_filteredPage") is { Rows.Count: 100 });
                await Navigate(true);
                await Navigate(true);
                var offset = Page().Rows[0].StartOffset;
                Assert.Equal(204, Page().Rows[0].SourceLine);
                Assert.Equal(206, Page().Rows[1].SourceLine);
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    writer.Position = 1024 * 1024;
                    writer.WriteByte((byte)'\n');
                    writer.Position = Page().Rows[1].StartOffset - 10;
                    writer.WriteByte((byte)'\n');
                    writer.Position = writer.Length;
                    writer.Write("[ERR] appended\n"u8);
                }
                Invoke(log, "OnRefreshTimerTick", null, EventArgs.Empty);
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount is null);
                Assert.Equal(offset, Page().Rows[0].StartOffset);
                Assert.Null(Page().Rows[0].SourceLine);
                Assert.Null(Page().Tail.SourceLine);
                Assert.Null(Field<FilterCursor>(log, "_filterCurrent").SourceLine);
                Assert.StartsWith("+1" + Environment.NewLine, Field<TextBlock>(log, "_lineGutterText").Text);

                Invoke(log, "ToggleIndexing");
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue && Page().Rows[0].SourceLine.HasValue);
                Assert.Equal(317, log.KnownLineCount);
                Assert.Equal(offset, Page().Rows[0].StartOffset);
                Assert.Equal(205, Page().Rows[0].SourceLine);
                Assert.Equal(208, Page().Rows[1].SourceLine);
                Assert.Equal("От строки 205", Field<TextBlock>(log, "_filterStatus").Text);
                Assert.StartsWith("205" + Environment.NewLine, Field<TextBlock>(log, "_lineGutterText").Text);
                await Navigate(true);
                Assert.Equal(307, Page().Rows[0].SourceLine);
                await Navigate(false);
                Assert.Equal(205, Page().Rows[0].SourceLine);
                await Navigate(false);
                Assert.Equal(105, Page().Rows[0].SourceLine);
            }
            finally { Close(window, log); }
        });

    [Theory]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    public Task IncompleteUtf16UnitDoesNotFormANewlineAcrossUnits(TextEncodingKind encoding) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "odd.log");
            byte[] bytes = encoding == TextEncodingKind.Utf16LittleEndian
                ? [0xff, 0xfe, 0x00, 0x0a, 0x00]
                : [0xfe, 0xff, 0x41, 0x00, 0x0a];
            await File.WriteAllBytesAsync(path, bytes);
            var (window, log) = ShowLog(path, new LogTabState(Encoding: encoding));
            try
            {
                await log.InitialPageLoad;
                await HeadlessTests.WaitForAsync(() => log.KnownLineCount.HasValue);
                Assert.Single(Field<LogPage>(log, "_page").Rows);
                Assert.Equal(1, log.KnownLineCount);
            }
            finally { Close(window, log); }
        });

    [Fact]
    public Task ImmediateResumeWhileCancellationDrainsFinishesIndexing() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = await CreateLargeLogAsync(profile);
            var (window, log) = ShowLog(path);
            try
            {
                await log.InitialPageLoad;
                Invoke(log, "ToggleIndexing");
                Invoke(log, "ToggleIndexing");
                Assert.True(Field<bool>(log, "_indexBuilding"));
                Assert.True(log.CaptureState().IndexPaused);
                Assert.False(Field<Button>(log, "_cancelIndexButton").IsVisible);
                Invoke(log, "ToggleIndexing");
                Assert.False(log.CaptureState().IndexPaused);
                await HeadlessTests.WaitForAsync(() => !Field<bool>(log, "_indexBuilding"));
                Assert.Equal(3, log.KnownLineCount);
                Assert.Equal(new FileInfo(path).Length, Field<long>(log, "_indexedTo"));
            }
            finally { Close(window, log); }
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
