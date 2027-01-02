using Avalonia.Controls;
using Avalonia.Interactivity;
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

    private sealed class PageBoundaryStream(string path, bool noProbe = false, bool includeUi = false)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private readonly Dictionary<int, Action> _before = new(), _after = new();
        public void BeforeLength(int number, Action action) => _before.Add(number, action);
        public void AfterLength(int number, Action action) => _after.Add(number, action);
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
