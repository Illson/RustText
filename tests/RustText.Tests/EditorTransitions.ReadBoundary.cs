using Avalonia.Controls;
using Avalonia.Interactivity;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConcurrentAppendPreservesPausedPosition(bool duringRead)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "append.log");
        await File.WriteAllTextAsync(path, "initial\npadding\ncurrent\nold-end\n");
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var file = (FileStream)Field(log, "_file")!;
        var stamp = LogView.FileStamp.Read(path, file);
        Assert.Equal(32, stamp.Length);
        var reader = (LogDataReader)Field(log, "_reader")!;
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        void Append() => File.AppendAllText(path, "extra\n");
        if (duringRead) stream.BeforeLength(1, Append);
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 16 && !(bool)Field(log, "_busy")!);
        if (!duringRead) Append();
        var now = LogView.FileStamp.Read(path, file);
        Assert.Equal((38L, stamp.Identity), (now.Length, now.Identity));
        ((Button)Field(log, "_hideButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((16L, 16L), (log.CurrentOffset, log.CaptureState().HiddenOffset));
        Assert.StartsWith("current", log.VisibleLogText.Text);
        log.VisibleLogText.SelectionStart = 0;
        log.VisibleLogText.SelectionEnd = 7;
        Assert.Equal("current", log.VisibleLogText.SelectedText);

        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        Assert.Equal(now, Field(log, "_fileStamp"));
        var text = log.VisibleLogText.Text;
        Assert.Equal((16L, 16L, "current", "current\nold-end\nextra"),
            (log.CurrentOffset, log.CaptureState().HiddenOffset, log.VisibleLogText.SelectedText, text?.ReplaceLineEndings("\n")));
    });

    [Theory]
    [InlineData("append", true)]
    [InlineData("append", false)]
    [InlineData("truncate", true)]
    [InlineData("truncate", false)]
    [InlineData("short-read", true)]
    [InlineData("short-read", false)]
    [InlineData("no-probe", true)]
    [InlineData("no-probe", false)]
    public Task PageLengthBelongsToOneRead(string action, bool during) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "extent.log");
        const string original = "initial\npadding\ncurrent\nold-end\n";
        const string tail = "new-end\n";
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        var noProbe = action == "no-probe";
        using var stream = new PageBoundaryStream(path, noProbe);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        if (noProbe)
        {
            // No initial samples: a real short read still invalidates the page, silence does not.
            typeof(LogView).GetField("_observedDigest", Private)!.SetValue(log, null);
            typeof(LogView).GetField("_bookmarkFingerprint", Private)!.SetValue(log, null);
        }
        var append = action == "append";
        var interrupted = during && !append;
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        void Shorten() => File.WriteAllText(path, original[..24]);
        if (during && action == "truncate") stream.BeforeLength(2, Shorten);
        if (during && (action == "short-read" || noProbe)) stream.AfterLength(2, Shorten);
        if (during && append) stream.AfterLength(2, () => File.AppendAllText(path, tail));
        stream.BeforeLength(3, () =>
        {
            if (!interrupted) return;
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        });
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 16 && !(bool)Field(log, "_busy")!);
        Assert.True(stream.Completed);
        Assert.Equal(interrupted ? "current" : "current\nold-end", Text());
        if (append && !during) await File.AppendAllTextAsync(path, tail);
        var expected = original + (append ? tail : "");
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        Assert.Equal(expected, await File.ReadAllTextAsync(path));
        Assert.Equal(expected.Length, log.CaptureState().Size);
        Assert.Equal(expected[(interrupted ? 0 : 16)..].TrimEnd('\n'), Text());
        Assert.Equal(interrupted ? 0 : 16, log.CurrentOffset);
        string? Text() => log.VisibleLogText.Text?.ReplaceLineEndings("\n");
    });

    [Theory]
    [InlineData("unchanged")]
    [InlineData("before-length")]
    [InlineData("after-length")]
    public Task FollowEndRecoversFromShortBackwardScan(string interruption) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "tail.log");
        var original = string.Concat(Enumerable.Range(0, 160).Select(i => $"row-{i:D3}\n"));
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        void Shorten() => File.WriteAllText(path, original[..(96 * 8)]);
        if (interruption == "before-length") stream.BeforeLength(2, Shorten);
        if (interruption == "after-length") stream.AfterLength(2, Shorten);
        stream.BeforeLength(3, () =>
        {
            // Restore before the forward read: only the backward scan can see the shortened tail.
            if (interruption == "unchanged") return;
            Assert.Equal(96 * 8, new FileInfo(path).Length);
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        });
        await (Task)typeof(LogView).GetMethod("GoToEndAsync", Private)!.Invoke(log, null)!;
        Assert.True(stream.Completed);
        Assert.True(log.CaptureState().FollowEnd);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        Assert.Equal(original[(80 * 8)..].TrimEnd('\n'), log.VisibleLogText.Text?.ReplaceLineEndings("\n"));
        Assert.Equal(80 * 8, log.CurrentOffset);
        Assert.True(log.CaptureState().FollowEnd);
    });

    [Theory]
    [InlineData("unchanged")]
    [InlineData("line-length")]
    [InlineData("line-eof")]
    [InlineData("beyond-line")]
    [InlineData("append")]
    [InlineData("prefix")]
    public Task ShortReadDuringPageValidation(string step) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "verification.log");
        const string original = "initial\npadding\ncurrent\nold-end\n";
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var grown = step is "append" or "prefix";
        var interrupted = step is not ("unchanged" or "append");
        await File.WriteAllTextAsync(path, grown ? original[..16] : original);
        File.SetLastWriteTimeUtc(path, time);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        if (grown) await File.AppendAllTextAsync(path, original[16..]);
        File.SetLastWriteTimeUtc(path, time);
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        var shortened = false;
        void Shorten()
        {
            File.WriteAllText(path, original[..(step is "beyond-line" or "prefix" ? 24 : 8)]);
            shortened = true;
        }
        void Restore()
        {
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        }
        if (interrupted)
        {
            // Supply a different page between equal samples. Only the line scan (4) or the
            // comparison with the old prefix after growth (5) observes a shorter file.
            stream.BeforeLength(2, () => File.WriteAllText(path, original.Replace("current", "altered")));
            if (step == "line-eof") stream.AfterLength(4, Shorten);
            else stream.BeforeLength(step == "prefix" ? 5 : 4, Shorten);
            stream.BeforeLength(step == "prefix" ? 6 : 5, Restore);
        }
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 16 && !(bool)Field(log, "_busy")!);
        Assert.Equal(interrupted, shortened);
        Assert.StartsWith(interrupted ? "altered" : "current", log.VisibleLogText.Text);
        // A rejected read can skip the last sample. In both paths restore the same bytes and time.
        if (interrupted && new FileInfo(path).Length != original.Length) Restore();
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        var saved = log.CaptureState();
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        var offset = interrupted ? 0L : 16L;
        Assert.Equal((offset, original[(int)offset..].TrimEnd('\n'), interrupted),
            (log.CurrentOffset, log.VisibleLogText.Text?.ReplaceLineEndings("\n"), saved.Fingerprint is null));
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task PageStartsBelowKnownExtent(bool samples, bool interrupted) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "before.log");
        const string original = "initial\npadding\ncurrent\nold-end\n";
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        if (!samples)
        {
            typeof(LogView).GetField("_observedDigest", Private)!.SetValue(log, null);
            typeof(LogView).GetField("_bookmarkFingerprint", Private)!.SetValue(log, null);
        }
        var reader = Field(log, "_reader");
        Assert.Equal(32, log.CaptureState().Size);
        if (interrupted) await File.WriteAllTextAsync(path, original[..24]);
        await (Task)typeof(LogView).GetMethod("GoToEndAsync", Private)!.Invoke(log, null)!;
        Assert.Equal((interrupted ? original[..24] : original).TrimEnd('\n'), Text());
        if (interrupted)
        {
            await File.WriteAllTextAsync(path, original);
            File.SetLastWriteTimeUtc(path, time);
        }
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        Assert.Equal((original.TrimEnd('\n'), interrupted, true),
            (Text(), !ReferenceEquals(reader, Field(log, "_reader")), log.CaptureState().FollowEnd));
        string? Text() => log.VisibleLogText.Text?.ReplaceLineEndings("\n");
    });

    [Theory]
    [InlineData("previous", false)]
    [InlineData("previous", true)]
    [InlineData("edit-end", false)]
    [InlineData("edit-end", true)]
    [InlineData("same", false)]
    [InlineData("same", true)]
    [InlineData("middle", false)]
    [InlineData("middle", true)]
    [InlineData("percent", false)]
    [InlineData("percent", true)]
    [InlineData("percent-end", false)]
    [InlineData("percent-end", true)]
    [InlineData("minimap", false)]
    [InlineData("minimap", true)]
    [InlineData("minimap-end", false)]
    [InlineData("minimap-end", true)]
    public Task PageTargetRejectsShorterRevision(string command, bool interrupted) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "target.log");
        var original = string.Concat(Enumerable.Range(0, 240).Select(i => $"row-{i:D3}\n"));
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        using var stream = new PageBoundaryStream(path, includeUi: true);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true, EditPages: command == "edit-end"));
        await log.InitialPageLoad;
        if (command is "previous" or "same")
        {
            var initial = (command == "previous" ? 160L : 96L) * 8;
            await (Task)typeof(LogView).GetMethod("NavigateAsync", Private)!.Invoke(log, [initial, false])!;
            Assert.Equal(initial, log.CurrentOffset);
        }
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        var observed = false;
        // Only the coordinate calculation sees the short length. All bytes, samples and
        // subsequent length checks see the restored file, including its original timestamp.
        if (interrupted) stream.BeforeLength(1, () => File.WriteAllText(path, original[..(96 * 8)]));
        stream.AfterLength(1, () =>
        {
            observed = true;
            if (!interrupted) return;
            Assert.Equal(96 * 8, new FileInfo(path).Length);
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        });
        switch (command)
        {
            case "previous":
                await (Task)typeof(LogView).GetMethod("NavigatePreviousAsync", Private)!.Invoke(log, [false, true])!;
                break;
            case "middle":
                ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
                break;
            case "edit-end":
                await (Task)typeof(LogView).GetMethod("GoToEndAsync", Private)!.Invoke(log, null)!;
                break;
            case "percent" or "percent-end" or "same":
                ((TextBox)Field(log, "_percentBox")!).Text = command == "percent-end" ? "100" : "50";
                await (Task)typeof(LogView).GetMethod("JumpByPercentageAsync", Private)!.Invoke(log, null)!;
                break;
            default:
                await (Task)typeof(LogView).GetMethod("NavigateMinimapToRatioAsync", Private)!.Invoke(log,
                    [command == "minimap" ? .5d : 1d])!;
                break;
        }
        Assert.True(observed);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        var saved = log.CaptureState();
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        var row = interrupted ? 0 : command switch
        {
            "previous" => 80,
            "percent-end" or "minimap-end" or "edit-end" => 160,
            _ => 120
        };
        var text = command == "edit-end" ? log.VisiblePageEditor!.Text : log.VisibleLogText.Text;
        Assert.Equal((row * 8L, interrupted), (log.CurrentOffset, saved.Fingerprint is null));
        Assert.Equal(original[(row * 8)..((row + 80) * 8)].TrimEnd('\n'), text?.ReplaceLineEndings("\n").TrimEnd('\n'));
    });

    [Theory]
    [InlineData("unchanged")]
    [InlineData("append")]
    [InlineData("short-length")]
    [InlineData("early-eof")]
    [InlineData("long-clean")]
    [InlineData("long-eof")]
    [InlineData("long-append")]
    public Task TimeJumpChecksScanBoundary(string change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "time-boundary.log");
        // An EOF in read-ahead can leave a complete first window of the wrong file.
        var padding = change.StartsWith("long-", StringComparison.Ordinal) ? new string('x', 160 * 1024) + "\n" : "";
        var original = "10:00:00\n11:00:00\n12:00:00\n" + padding;
        var shorter = "10:00:00\n12:00:00\n" + padding;
        const string tail = "13:00:00\n";
        var interrupted = change is "short-length" or "early-eof" or "long-eof";
        var append = change is "append" or "long-append";
        await File.WriteAllTextAsync(path, original);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_minimapLoading")!);
        var file = Assert.IsType<FileStream>(Field(log, "_file"));
        var stamp = LogView.FileStamp.Read(path, file);
        var time = File.GetLastWriteTimeUtc(path);
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        ((TextBox)Field(log, "_searchBox")!).Text = "12:00:00";
        void Shorten() => File.WriteAllText(path, shorter);
        if (change == "short-length") stream.BeforeLength(1, Shorten);
        if (change is "early-eof" or "long-eof") stream.AfterLength(1, Shorten);
        if (append) stream.AfterLength(1, () => File.AppendAllText(path, tail));
        // Restore before the scan's final length check. The temporary match points at 11:00:00.
        var scanned = false;
        stream.BeforeLength(2, () =>
        {
            scanned = true;
            if (!interrupted) return;
            Assert.Equal(shorter, File.ReadAllText(path));
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        });
        await (Task)typeof(LogView).GetMethod("JumpToTimeAsync", Private)!.Invoke(log, null)!;
        Assert.True(scanned);
        Assert.Equal(append ? original + tail : original, await File.ReadAllTextAsync(path));
        if (!append) Assert.Equal(stamp, LogView.FileStamp.Read(path, file));
        Assert.Equal(interrupted ? 0L : original.IndexOf("12:00:00", StringComparison.Ordinal), log.CurrentOffset);
        Assert.StartsWith(interrupted ? "10:00:00" : "12:00:00", log.VisibleLogText.Text);
        if (interrupted) Assert.Contains("Файл изменился. Повторите переход по времени.", log.StatusText);
    });

    [Theory]
    [InlineData("percent", "after", 50)]
    [InlineData("percent", "during", 50)]
    [InlineData("percent", "after", 75)]
    [InlineData("percent", "during", 75)]
    [InlineData("percent", "short", 50)]
    [InlineData("percent", "rotate", 50)]
    [InlineData("minimap", "after", 50)]
    [InlineData("minimap", "during", 50)]
    [InlineData("minimap", "after", 75)]
    [InlineData("minimap", "during", 75)]
    [InlineData("minimap", "short", 50)]
    [InlineData("minimap", "rotate", 50)]
    public Task AppendBetweenAlignmentAndPage(string command, string tick, int percent) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "align.log");
        var original = string.Concat(Enumerable.Range(0, 240).Select(i => $"row-{i:D3}\n"));
        await File.WriteAllTextAsync(path, original);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        await (Task)typeof(LogView).GetMethod("NavigateAsync", Private)!.Invoke(log, [160L, false])!;
        ((Button)Field(log, "_hideButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(160, log.CaptureState().HiddenOffset);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_minimapLoading")!);
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        var shortened = false;
        if (tick == "short")
        {
            stream.BeforeLength(1, () => File.WriteAllText(path, original[..(96 * 8)]));
            stream.AfterLength(1, () => { shortened = true; File.WriteAllText(path, original); });
        }
        ((TextBox)Field(log, "_percentBox")!).Text = percent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Keep only the continuation: the coordinate has been read, the page has not.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = SynchronizationContext.Current!;
        var hold = new HeldRead(ui, release.Task);
        Task moving;
        hold.Install();
        try
        {
            moving = command == "percent"
                ? (Task)typeof(LogView).GetMethod("JumpByPercentageAsync", Private)!.Invoke(log, null)!
                : (Task)typeof(LogView).GetMethod("NavigateMinimapToRatioAsync", Private)!.Invoke(log, [percent / 100d])!;
        }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
        async Task TickAsync()
        {
            log.SetAutoRefresh(true);
            await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
            log.SetAutoRefresh(false);
        }
        try
        {
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.False(moving.IsCompleted);
            Assert.Equal(tick == "short", shortened);
            if (tick == "rotate") File.Move(path, path + ".previous");
            File.AppendAllText(path, "row-240\n");
            if (tick != "after")
            {
                await TickAsync();
                Assert.Equal(new FileInfo(path).Length, log.CaptureState().Size);
                Assert.NotNull(log.CaptureState().Fingerprint);
            }
        }
        finally { release.TrySetResult(); }
        await moving;
        if (tick == "after") await TickAsync();
        var state = log.CaptureState();
        log.VisibleLogText.SelectionStart = 0;
        log.VisibleLogText.SelectionEnd = 7;
        await TickAsync();
        if (tick == "short" || tick == "rotate")
        {
            Assert.Equal(tick == "short", state.Fingerprint is null);
            Assert.Equal((0L, 0L), (log.CurrentOffset, log.CaptureState().HiddenOffset));
            Assert.StartsWith(tick == "short" ? "row-000" : "row-240", log.VisibleLogText.Text);
            return;
        }
        var row = command == "percent" ? 240 * percent / 100 : 20 + 220 * percent / 100;
        Assert.Equal((row * 8L, 160L, $"row-{row:D3}"),
            (log.CurrentOffset, log.CaptureState().HiddenOffset, log.VisibleLogText.SelectedText));
        Assert.Equal(160L, Assert.Single(Assert.IsType<List<long>>(Field(log, "_previousOffsets"))));
        Assert.NotNull(state.Fingerprint);
        if (percent == 75) Assert.EndsWith("row-240", log.VisibleLogText.Text);
        using var reopened = new LogView(path, state: state);
        await reopened.InitialPageLoad;
        Assert.Equal((log.CurrentOffset, log.VisibleLogText.Text), (reopened.CurrentOffset, reopened.VisibleLogText.Text));
        Assert.Equal(original + "row-240\n", await File.ReadAllTextAsync(path));
    });

    [Theory]
    [InlineData("line")]
    [InlineData("length")]
    [InlineData("window")]
    [InlineData("read-ahead")]
    [InlineData("append")]
    [InlineData("resume")]
    public Task SearchBoundaryRejectsTransientHits(string change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "search.log");
        var original = "absent\nneedle\n" + new string('x', 2 * LogDataReader.DefaultPageBytes);
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        void Restore()
        {
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        }
        Restore();
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        var snapshot = log.CaptureSearchSnapshot();
        var append = change == "append";
        var temporary = "needle\n" + (change == "read-ahead" ? new string('x', LogDataReader.DefaultPageBytes) : "");
        void Change()
        {
            if (append) File.AppendAllText(path, "\nneedle\n");
            else File.WriteAllText(path, temporary);
        }
        // Worker first calculates the line number, then samples the search length.
        var resume = change is "line" or "resume";
        if (change == "line")
        {
            stream.BeforeLength(1, () => File.WriteAllText(path, "shorter"));
            stream.BeforeLength(2, Restore);
        }
        else if (change == "length" || append) stream.BeforeLength(2, Change);
        else if (!resume) stream.AfterLength(2, Change);
        var options = new SearchOptions("needle", false, true, false);
        var worker = Task.Run(() => (LogSearchPage)typeof(LogView).GetMethod("SearchFile", Private)!.Invoke(log,
            [snapshot, options, new LogSearchCursor(resume ? 7 : 0, 0), append ? 10 : 1,
                resume ? 7L : long.MaxValue, CancellationToken.None])!);
        await worker;
        Assert.Equal(append ? original + "\nneedle\n" : resume ? original : temporary, File.ReadAllText(path));
        // Restore before the UI observes completion, not before the worker reads the file.
        Restore();
        Assert.Equal(snapshot.Stamp, LogView.FileStamp.Read(path, stream));
        Assert.True(log.IsSearchSnapshotCurrent(snapshot));
        var page = await (Task<LogSearchPage>)typeof(LogView).GetMethod("FinishSearchAsync", Private)!.Invoke(log,
            [snapshot, worker, CancellationToken.None])!;
        if (append || change == "resume")
        {
            Assert.False(page.FileChanged);
            var hit = Assert.Single(page.Hits);
            Assert.Equal(7, hit.Offset);
            Assert.Equal(2, hit.LineNumber);
            return;
        }
        Assert.Empty(page.Hits);
        Assert.True(page.FileChanged);
        Assert.Null(page.NextCursor);
        Assert.False(page.HasMore);
        var retry = await log.SearchSnapshotAsync(log.CaptureSearchSnapshot(), options, null, 1, CancellationToken.None);
        Assert.False(retry.FileChanged);
        Assert.Equal(7, Assert.Single(retry.Hits).Offset);
    });

    [Theory]
    [InlineData(true, "length")]
    [InlineData(false, "length")]
    [InlineData(true, "eof")]
    [InlineData(false, "eof")]
    [InlineData(true, "append")]
    [InlineData(false, "append")]
    [InlineData(true, "incomplete")]
    [InlineData(false, "incomplete")]
    [InlineData(true, "short-tail")]
    [InlineData(false, "short-tail")]
    public Task PublishedSearchChecksItsOwnExtent(bool local, string change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "published.log");
        var incomplete = change is "incomplete" or "short-tail";
        var original = "a\nbbbb\nneedle" + (incomplete ? "" : "\nextra\n");
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        void Restore()
        {
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        }
        Restore();
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var reader = new LogDataReader(stream, Assert.IsType<LogDataReader>(Field(log, "_reader")).Encoding);
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, reader);
        var options = new SearchOptions("needle", false, true, false);
        LogView.LogSearchSnapshot snapshot;
        IReadOnlyList<LogSearchHit> hits;
        if (local)
        {
            ((TextBox)Field(log, "_searchBox")!).Text = "needle";
            await (Task)typeof(LogView).GetMethod("SearchAsync", Private)!.Invoke(log, [false, false])!;
            snapshot = Assert.IsType<LogView.LogSearchSnapshot>(Field(log, "_searchSnapshot"));
            hits = Assert.IsAssignableFrom<IReadOnlyList<LogSearchHit>>(Field(log, "_searchResults"));
        }
        else
        {
            snapshot = log.CaptureSearchSnapshot();
            hits = (await log.SearchSnapshotAsync(snapshot, options, null, 2, CancellationToken.None)).Hits;
            Assert.Same(hits, snapshot.WorkspaceHits);
        }
        var hit = Assert.Single(hits);
        Assert.Equal(7, hit.Offset);
        Assert.Equal(3, hit.LineNumber);
        Assert.Equal(incomplete, hit.WasIncomplete);

        // The hit text still matches. Either recounting the line or checking the
        // end of an unterminated hit is the only place that sees the short file.
        var next = stream.NextLength + (incomplete ? 1 : 0);
        if (change is "length" or "short-tail")
        {
            stream.BeforeLength(next, () => File.WriteAllText(path, original[..^2]));
            stream.AfterLength(next, Restore);
        }
        else if (change == "eof") stream.AfterLength(next, () => File.WriteAllText(path, original[..4]));
        else if (change == "append") stream.BeforeLength(next, () => File.AppendAllText(path, "more\n"));
        await (Task)typeof(LogView).GetMethod("RecheckSearchHitsAsync", Private)!.Invoke(log, [reader, CancellationToken.None])!;
        Assert.True(stream.NextLength > next);
        if (change == "eof") Restore();
        if (change is "append" or "incomplete")
        {
            Assert.True(log.IsSearchSnapshotCurrent(snapshot));
            Assert.Same(hit, Assert.Single(hits));
            Assert.Equal(3, hit.LineNumber);
            return;
        }
        Assert.Equal(snapshot.Stamp, LogView.FileStamp.Read(path, stream));
        Assert.True(snapshot.Invalidated);
        Assert.False(log.IsSearchSnapshotCurrent(snapshot));
        if (local) Assert.Empty(hits);
        var retry = await log.SearchSnapshotAsync(log.CaptureSearchSnapshot(), options, null, 2, CancellationToken.None);
        Assert.Equal(3, Assert.Single(retry.Hits).LineNumber);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LateSearchRechecksTheSnapshotLength(bool truncate) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "late.log");
        const string original = "a\nbbbb\nneedle\nextra\n";
        File.WriteAllText(path, original);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 4 && !(bool)Field(log, "_indexBuilding")!);
        var toggle = typeof(LogView).GetMethod("ToggleIndexing", Private)!;
        toggle.Invoke(log, null);
        Assert.True((bool)Field(log, "_indexPaused")!);
        var reader = new LogDataReader(stream, Assert.IsType<LogDataReader>(Field(log, "_reader")).Encoding);
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, reader);
        var snapshot = log.CaptureSearchSnapshot();
        var generation = (long)Field(log, "_searchRecheckGeneration")!;
        var worker = new TaskCompletionSource<LogSearchPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = (Task<LogSearchPage>)typeof(LogView).GetMethod("FinishSearchAsync", Private)!
            .Invoke(log, [snapshot, worker.Task, CancellationToken.None])!;
        var page = (LogSearchPage)typeof(LogView).GetMethod("SearchFile", Private)!.Invoke(log,
            [snapshot, new SearchOptions("needle", false, true, false), new LogSearchCursor(7, 0), 32,
                long.MaxValue, CancellationToken.None])!;
        var hit = Assert.Single(page.Hits);
        Assert.Equal(7, hit.Offset);
        Assert.Equal(3, hit.LineNumber);

        // The index resumes with no published hits. Only the late recount sees a shorter file.
        toggle.Invoke(log, null);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_indexBuilding")!);
        Assert.True((long)Field(log, "_searchRecheckGeneration")! > generation);
        Assert.Empty(snapshot.WorkspaceHits);
        var next = stream.NextLength;
        if (truncate)
        {
            stream.BeforeLength(next, () => File.WriteAllText(path, "xxxxxx\nneedle\n"));
            stream.AfterLength(next, () =>
            {
                File.WriteAllText(path, original);
                File.SetLastWriteTimeUtc(path, snapshot.Stamp.LastWriteUtc);
            });
        }
        worker.SetResult(page);
        var result = await pending;
        Assert.True(stream.NextLength > next);
        Assert.Equal(snapshot.Stamp, LogView.FileStamp.Read(path, stream));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(truncate, result.FileChanged);
        if (truncate)
        {
            Assert.Empty(result.Hits);
            Assert.Empty(snapshot.WorkspaceHits);
            Assert.Null(result.NextCursor);
            Assert.False(result.HasMore);
            return;
        }
        Assert.Same(result.Hits, snapshot.WorkspaceHits);
        Assert.Equal(3, Assert.Single(result.Hits).LineNumber);
    });

    private sealed class PageBoundaryStream(string path, bool noProbe = false, bool includeUi = false)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly Dictionary<int, Action> _before = new(), _after = new();
        public void BeforeLength(int number, Action action) => _before.Add(number, action);
        public void AfterLength(int number, Action action) => _after.Add(number, action);
        public int NextLength => Volatile.Read(ref _reads) + 1;
        public bool Completed => _reads >= 3;
        private int _reads = noProbe ? 1 : 0;

        public override long Length
        {
            get
            {
                // Unless testing the target itself, skip the UI calculation. The worker samples the prefix,
                // reads the page (or scans backward first), then asks for the length again.
                if (!includeUi && Environment.CurrentManagedThreadId == _owner) return base.Length;
                var read = Interlocked.Increment(ref _reads);
                if (_before.TryGetValue(read, out var before)) before();
                var length = base.Length;
                if (_after.TryGetValue(read, out var after)) after();
                return length;
            }
        }
    }
}
