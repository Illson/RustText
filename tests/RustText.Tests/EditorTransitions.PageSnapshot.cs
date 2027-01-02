using Avalonia.Controls;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("stable")]
    [InlineData("append")]
    [InlineData("shortened")]
    [InlineData("same-size")]
    [InlineData("grown")]
    [InlineData("grown-short")]
    [InlineData("grown-tail")]
    public Task FreshFilteredTarget(string change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "filter-delivery.log");
        var first = string.Concat(Enumerable.Repeat("[ERR] first\n", LogLevelFilter.PageRows + 1));
        var current = first + "[ERR] find\n";
        File.WriteAllText(path, change == "shortened" ? first + "[ERR] older line\n" : first);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        log.OpenInlineLevelFilter();
        Assert.IsType<LogLevelFilterPanel>(Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
        await HeadlessTests.WaitForAsync(() => Field(log, "_filterReading") is null);
        var text = log.VisibleLogText.Text;
        Assert.Contains("first", text);
        Assert.DoesNotContain("find", text);
        var history = Assert.IsAssignableFrom<System.Collections.ICollection>(Field(log, "_filterHistory"));
        Assert.Empty(history);
        File.WriteAllText(path, current);
        var snapshot = log.CaptureSearchSnapshot();
        Assert.Equal(current.Length, snapshot.Length);
        var result = await log.SearchSnapshotAsync(snapshot, new SearchOptions("find", false, true, false),
            null, 1, CancellationToken.None);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(first.Length, hit.Offset);
        const string extra = "[ERR] next\n[ERR] last\n";
        // An accepted append can extend the filtered page beyond the search snapshot.
        if (change.StartsWith("grown", StringComparison.Ordinal))
        {
            File.AppendAllText(path, extra);
            log.SetAutoRefresh(true);
            await HeadlessTests.WaitForAsync(() => log.CaptureState().Size == current.Length + extra.Length
                && Field(log, "_filterReading") is null && !(bool)Field(log, "_busy")!);
            log.SetAutoRefresh(false);
            Assert.Equal(text, log.VisibleLogText.Text);
        }
        var ui = SynchronizationContext.Current!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new HeldRead(ui, release.Task);
        Task<bool> pending;
        hold.Install();
        try { pending = log.NavigateToSearchHitAsync(snapshot, hit); }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
        try
        {
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.NotNull(Field(log, "_filterReading"));
            Assert.False(pending.IsCompleted);
            Assert.Equal(text, log.VisibleLogText.Text);
            if (change == "append") File.AppendAllText(path, "[ERR] new\n");
            if (change == "grown-short") File.WriteAllText(path, current + "[ERR] next\n");
            if (change is "same-size" or "grown-tail")
            {
                var time = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, change == "same-size" ? first + "[ERR] gone\n" : current + "[ERR] next\n[ERR] gone\n");
                File.SetLastWriteTimeUtc(path, time);
            }
        }
        finally { release.TrySetResult(); }
        var accepted = await pending;
        if (change is "same-size" or "grown-short" or "grown-tail")
        {
            Assert.Equal(text, log.VisibleLogText.Text);
            Assert.Empty(history);
            Assert.False(accepted);
            return;
        }
        Assert.True(accepted);
        Assert.Equal("find", log.VisibleLogText.SelectedText);
        Assert.Single(history);
        if (change == "grown") Assert.Contains("last", log.VisibleLogText.Text);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ReusedSearchHitChecksItsPrefix(bool filtered, bool replaced) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "visible-hit.log");
        File.WriteAllText(path, "[ERR] find\n");
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        if (filtered)
        {
            log.OpenInlineLevelFilter();
            Assert.IsType<LogLevelFilterPanel>(Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => Field(log, "_filterReading") is null);
        }
        Assert.Contains("find", log.VisibleLogText.Text);
        var snapshot = log.CaptureSearchSnapshot();
        var result = await log.SearchSnapshotAsync(snapshot, new SearchOptions("find", false, true, false),
            null, 1, CancellationToken.None);
        var hit = Assert.Single(result.Hits);
        if (replaced)
        {
            var time = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "[ERR] gone\n");
            File.SetLastWriteTimeUtc(path, time);
        }
        Assert.Equal(!replaced, await log.NavigateToSearchHitAsync(snapshot, hit));
        Assert.Equal(replaced ? "" : "find", log.VisibleLogText.SelectedText);
    });

    // The time command first awaits its scan. Hold only the following page delivery,
    // just like navigation from a search result whose scan has already finished.
    private sealed class AfterTimeLookup(SynchronizationContext ui, HeldRead delivery) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => ui.Post(_ =>
        {
            delivery.Install();
            try { callback(state); }
            finally { SetSynchronizationContext(ui); }
        }, null);
    }

    [Theory]
    [InlineData(true, "stable")]
    [InlineData(false, "stable")]
    [InlineData(true, "append")]
    [InlineData(false, "append")]
    [InlineData(true, "short")]
    [InlineData(false, "short")]
    [InlineData(true, "tail")]
    [InlineData(false, "tail")]
    [InlineData(true, "same-size")]
    [InlineData(false, "same-size")]
    public Task DeliverOnlyThePageThatWasRead(bool byTime, string change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "delivery.log");
        const string first = "10:00:00\n";
        const string searched = first + "11:00:00\n12:00:00\n";
        var loaded = change == "same-size" ? searched : searched + "13:00:00\n14:00:00\n";
        File.WriteAllText(path, first);
        using var extent = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_minimapLoading")!);
        var previous = log.CaptureState();
        var text = log.VisibleLogText.Text;
        var history = Assert.IsType<List<long>>(Field(log, "_previousOffsets"));
        Assert.Empty(history);
        File.AppendAllText(path, searched[first.Length..]);
        using var file = Assert.IsType<FileStream>(Field(log, "_file"));
        typeof(LogView).GetField("_file", Private)!.SetValue(log, extent);
        // Append after the search snapshot, before the loader measures the page.
        extent.BeforeLength(1, () =>
        {
            if (loaded.Length > searched.Length) File.AppendAllText(path, loaded[searched.Length..]);
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = SynchronizationContext.Current!;
        var hold = new HeldRead(ui, release.Task);
        async Task<bool> NavigateAsync(bool holdDelivery)
        {
            if (byTime)
            {
                ((TextBox)Field(log, "_searchBox")!).Text = "12:00:00";
                await (Task)typeof(LogView).GetMethod("JumpToTimeAsync", Private)!.Invoke(log, null)!;
                return log.CurrentOffset == 18;
            }
            var snapshot = log.CaptureSearchSnapshot();
            var page = await log.SearchSnapshotAsync(snapshot, new SearchOptions("12:00:00", false, true, false),
                null, 1, CancellationToken.None);
            var hit = Assert.Single(page.Hits);
            Assert.Equal(18, hit.Offset);
            if (!holdDelivery) return await log.NavigateToSearchHitAsync(snapshot, hit);
            Task<bool> moving;
            hold.Install();
            try { moving = log.NavigateToSearchHitAsync(snapshot, hit); }
            finally { SynchronizationContext.SetSynchronizationContext(ui); }
            return await moving;
        }
        Task<bool> pending;
        try
        {
            if (byTime)
            {
                hold.Install();
                SynchronizationContext.SetSynchronizationContext(new AfterTimeLookup(ui, hold));
            }
            pending = NavigateAsync(true);
        }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
        try
        {
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.True((bool)Field(log, "_busy")!);
            Assert.False(pending.IsCompleted);
            Assert.Equal(loaded, File.ReadAllText(path));
            Assert.Equal(text, log.VisibleLogText.Text);
            var time = File.GetLastWriteTimeUtc(path);
            if (change == "short") File.WriteAllText(path, loaded[..^9]);
            if (change == "append") File.AppendAllText(path, "15:00:00\n");
            if (change is "tail" or "same-size")
            {
                File.WriteAllText(path, loaded[..^9] + "16:00:00\n");
                File.SetLastWriteTimeUtc(path, time);
            }
        }
        finally { release.TrySetResult(); }
        var accepted = await pending;
        if (change is "stable" or "append")
        {
            Assert.True(accepted);
            Assert.Equal(18, log.CurrentOffset);
            Assert.Contains("14:00:00", log.VisibleLogText.Text);
            Assert.DoesNotContain("15:00:00", log.VisibleLogText.Text);
            Assert.Equal(loaded.Length, log.CaptureState().Size);
            Assert.Equal(0, Assert.Single(history));
            return;
        }
        Assert.Equal(text, log.VisibleLogText.Text);
        Assert.Empty(history);
        Assert.False(accepted);
        Assert.Equal(0, log.CurrentOffset);
        Assert.Equal(previous.Size, log.CaptureState().Size);
        Assert.Same(previous.Fingerprint, log.CaptureState().Fingerprint);
        if (byTime) Assert.Contains("Файл изменился. Повторите переход по времени.", log.StatusText);
        File.WriteAllText(path, loaded);
        Assert.True(await NavigateAsync(false));
        Assert.StartsWith("12:00:00", log.VisibleLogText.Text);
        if (!byTime) Assert.Equal("12:00:00", log.VisibleLogText.SelectedText);
    });

    [Theory]
    [InlineData(true, "stable")]
    [InlineData(false, "stable")]
    [InlineData(true, "shortened")]
    [InlineData(false, "shortened")]
    [InlineData(true, "rewritten")]
    [InlineData(false, "rewritten")]
    [InlineData(true, "unavailable")]
    [InlineData(false, "unavailable")]
    public Task FreshTargetOwnsItsExtent(bool byTime, string prior) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "fresh.log");
        const string current = "10:00:00\n11:00:00\n";
        File.WriteAllText(path, prior switch
        {
            "shortened" => current + "12:00:00\n",
            "rewritten" => "08:00:00\n09:00:00\n",
            _ => current
        });
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_minimapLoading")!);
        Assert.NotNull(log.CaptureState().Fingerprint);
        if (prior == "unavailable") typeof(LogView).GetField("_bookmarkFingerprint", Private)!.SetValue(log, null);
        if (prior is "shortened" or "rewritten") File.WriteAllText(path, current);
        // Unlike a short read in flight, the change is over before this request starts.
        if (byTime)
        {
            ((TextBox)Field(log, "_searchBox")!).Text = "11:00:00";
            await (Task)typeof(LogView).GetMethod("JumpToTimeAsync", Private)!.Invoke(log, null)!;
        }
        else
        {
            var snapshot = log.CaptureSearchSnapshot();
            Assert.Equal(current.Length, snapshot.Length);
            var results = await log.SearchSnapshotAsync(snapshot, new SearchOptions("11:00:00", false, true, false),
                null, 1, CancellationToken.None);
            var hit = Assert.Single(results.Hits);
            Assert.Equal(9, hit.Offset);
            Assert.True(await log.NavigateToSearchHitAsync(snapshot, hit));
            Assert.Equal("11:00:00", log.VisibleLogText.SelectedText);
        }
        Assert.Equal(9, log.CurrentOffset);
        Assert.StartsWith("11:00:00", log.VisibleLogText.Text);
        Assert.Equal(prior != "stable", log.CaptureState().Fingerprint is null);
        Assert.Equal(current, File.ReadAllText(path));
    });

    [Theory]
    [InlineData(true, "same")]
    [InlineData(false, "same")]
    [InlineData(true, "append")]
    [InlineData(false, "append")]
    [InlineData(true, "length")]
    [InlineData(false, "length")]
    [InlineData(true, "eof")]
    [InlineData(false, "eof")]
    [InlineData(true, "sample")]
    [InlineData(false, "sample")]
    [InlineData(true, "same-size")]
    [InlineData(false, "same-size")]
    [InlineData(true, "later-sample")]
    [InlineData(false, "later-sample")]
    [InlineData(true, "no-bookmark")]
    [InlineData(false, "no-bookmark")]
    [InlineData(true, "grew")]
    [InlineData(false, "grew")]
    public Task VerifiedTargetChecksPageRead(bool byTime, string change) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "target.log");
        const string first = "10:00:00\n";
        const string original = first + "11:00:00\n12:00:00\n";
        const string tail = "13:00:00\n";
        File.WriteAllText(path, first);
        using var extent = new PageBoundaryStream(path);
        using var bytes = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_minimapLoading")!);
        File.AppendAllText(path, original[first.Length..]);
        var time = File.GetLastWriteTimeUtc(path);
        var stamp = LogView.FileStamp.Read(path, extent);
        using var file = Assert.IsType<FileStream>(Field(log, "_file"));
        var encoding = Assert.IsType<LogDataReader>(Field(log, "_reader")).Encoding;
        typeof(LogView).GetField("_file", Private)!.SetValue(log, extent);
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(bytes, encoding));
        var grew = change is "append" or "grew";
        var interrupted = change != "same" && !grew;
        if (change == "no-bookmark") typeof(LogView).GetField("_bookmarkFingerprint", Private)!.SetValue(log, null);
        var temporary = first + "11:00:00\n" + tail;
        var previous = log.VisibleLogText.Text;
        var history = Assert.IsType<List<long>>(Field(log, "_previousOffsets"));
        Assert.Empty(history);
        var loaded = false;
        void Shorten() => File.WriteAllText(path, first);
        void Restore()
        {
            Assert.Equal(change is "length" or "eof" ? first : temporary, File.ReadAllText(path));
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        }
        void Rewrite()
        {
            File.WriteAllText(path, temporary);
            File.SetLastWriteTimeUtc(path, time);
        }
        // Both searches have already verified 27 bytes. The view still knows only nine.
        extent.BeforeLength(1, () =>
        {
            loaded = true;
            if (change == "grew") File.AppendAllText(path, tail);
            if (change == "later-sample") bytes.BeforeLength(bytes.NextLength + 1, Rewrite);
            if (change is "sample" or "same-size" or "no-bookmark")
            {
                // The sample and page see 13:00; restore before the final size check
                // or hold the changed samples at the original timestamp until delivery.
                Rewrite();
                if (change == "sample") bytes.BeforeLength(bytes.NextLength + 2, Restore);
            }
            if (change == "length") Shorten();
            if (change == "eof")
            {
                // The sample comes first, then the actual page, then the final length.
                bytes.AfterLength(bytes.NextLength + 1, Shorten);
                bytes.BeforeLength(bytes.NextLength + 2, Restore);
            }
        });
        extent.AfterLength(1, () =>
        {
            if (change == "length") Restore();
            if (change == "append") File.AppendAllText(path, tail);
        });
        async Task JumpAsync(bool retry)
        {
            if (byTime)
            {
                ((TextBox)Field(log, "_searchBox")!).Text = "12:00:00";
                await (Task)typeof(LogView).GetMethod("JumpToTimeAsync", Private)!.Invoke(log, null)!;
            }
            else
            {
                var snapshot = log.CaptureSearchSnapshot();
                var page = await log.SearchSnapshotAsync(snapshot, new SearchOptions("12:00:00", false, true, false),
                    null, 1, CancellationToken.None);
                var hit = Assert.Single(page.Hits);
                Assert.Equal(18, hit.Offset);
                var opened = await log.NavigateToSearchHitAsync(snapshot, hit);
                Assert.Equal(retry || !interrupted, opened);
                if (opened) Assert.Equal("12:00:00", log.VisibleLogText.SelectedText);
            }
        }
        await JumpAsync(false);
        Assert.True(loaded);
        if (change is "same-size" or "later-sample" or "no-bookmark") Restore();
        if (interrupted)
        {
            Assert.Equal(previous, log.VisibleLogText.Text);
            Assert.Empty(history);
        }
        Assert.Equal(grew ? original + tail : original, File.ReadAllText(path));
        if (!grew) Assert.Equal(stamp, LogView.FileStamp.Read(path, extent));
        var position = log.CurrentOffset;
        var status = log.StatusText;
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        var expected = interrupted ? 0L : 18L;
        Assert.Equal((expected, expected), (position, log.CurrentOffset));
        Assert.StartsWith(interrupted ? "10:00:00" : "12:00:00", log.VisibleLogText.Text);
        if (!interrupted) return;
        if (byTime) Assert.Contains("Файл изменился. Повторите переход по времени.", status);
        await JumpAsync(true);
        Assert.Equal(18, log.CurrentOffset);
        Assert.StartsWith("12:00:00", log.VisibleLogText.Text);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TimeTargetCanStartAtExistingOffset(bool pausedAppend) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "same-offset.log");
        const string text = "12:00:00 message\n";
        File.WriteAllText(path, pausedAppend ? "" : text);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        if (pausedAppend) File.AppendAllText(path, text);
        ((TextBox)Field(log, "_searchBox")!).Text = "12:00:00";
        await (Task)typeof(LogView).GetMethod("JumpToTimeAsync", Private)!.Invoke(log, null)!;
        Assert.Equal(0, log.CurrentOffset);
        Assert.Equal("12:00:00 message", log.VisibleLogText.Text);
    });

    [Theory]
    [InlineData("source", false)]
    [InlineData("source", true)]
    [InlineData("filter", false)]
    [InlineData("filter", true)]
    [InlineData("recheck", false)]
    [InlineData("recheck", true)]
    public Task LatePageNumbersRequireCompleteExtent(string view, bool shorter) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "gutter.log");
        var prefix = string.Concat(Enumerable.Repeat("regular\n", 20480));
        var original = prefix + "[ERR] current\n[ERR] last\n";
        File.WriteAllText(path, original);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false));
        await log.InitialPageLoad;
        await HeadlessTests.WaitForAsync(() => log.KnownLineCount == 20482 && !(bool)Field(log, "_indexBuilding")!
            && !(bool)Field(log, "_minimapLoading")!);
        var filtered = view != "source";
        if (filtered)
        {
            log.OpenInlineLevelFilter();
            Assert.IsType<LogLevelFilterPanel>(Field(log, "_levelFilter")).SetLevels(LogLevel.Error);
            await HeadlessTests.WaitForAsync(() => Field(log, "_filterReading") is null);
        }
        else await (Task)typeof(LogView).GetMethod("NavigateAsync", Private)!.Invoke(log, [(long)prefix.Length, false])!;
        long? Number() => Assert.IsType<long?[]>(Field(log,
            filtered ? "_filteredSourceLineNumbers" : "_displaySourceLineNumbers"))[0];
        Assert.Equal(20481, Number());
        var page = Field(log, "_page");
        if (filtered)
        {
            typeof(LogView).GetMethod("InvalidateFilteredLineNumbers", Private)!.Invoke(log, null);
            typeof(LogView).GetField("_recheckFilteredOffsets", Private)!.SetValue(log, view == "recheck");
        }
        else typeof(LogView).GetMethod("UpdatePageLineNumbers", Private)!.Invoke(log, [page, null]);
        Assert.Null(Number());
        var reader = new LogDataReader(stream, Assert.IsType<LogDataReader>(Field(log, "_reader")).Encoding);
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, reader);
        var stamp = LogView.FileStamp.Read(path, stream);
        var time = File.GetLastWriteTimeUtc(path);
        // The visible line starts at the same byte, but has a different number in the shorter file.
        var temporary = new string('x', prefix.Length - 1) + "\n" + original[prefix.Length..^2];
        if (shorter) stream.BeforeLength(1, () => File.WriteAllText(path, temporary));
        Task RefreshAsync() => filtered
            ? (Task)typeof(LogView).GetMethod("RefreshFilteredLineNumbersAsync", Private)!.Invoke(log, null)!
            : (Task)typeof(LogView).GetMethod("RefreshCurrentPageNumbersAsync", Private)!.Invoke(log,
                [reader, page, Field(log, "_dataGeneration")])!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = SynchronizationContext.Current!;
        var hold = new HeldRead(ui, release.Task);
        Task pending;
        hold.Install();
        try { pending = RefreshAsync(); }
        finally { SynchronizationContext.SetSynchronizationContext(ui); }
        try
        {
            await HeadlessTests.WaitForAsync(() => hold.Queued);
            Assert.False(pending.IsCompleted);
            Assert.True(stream.NextLength > 1);
            Assert.Equal(shorter ? temporary : original, File.ReadAllText(path));
            if (shorter)
            {
                File.WriteAllText(path, original);
                File.SetLastWriteTimeUtc(path, time);
            }
            Assert.Equal(stamp, LogView.FileStamp.Read(path, stream));
            Assert.Null(Number());
        }
        finally { release.TrySetResult(); }
        await pending;
        Assert.Equal(stamp, LogView.FileStamp.Read(path, stream));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(shorter ? (long?)null : 20481, Number());
        if (shorter) await RefreshAsync();
        Assert.Equal(20481, Number());
    });
}
