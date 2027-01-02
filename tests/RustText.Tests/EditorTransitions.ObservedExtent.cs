using Avalonia.Controls;
using Avalonia.Interactivity;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public Task ObservedExtentOnResumeAndReopen(bool keepTail, bool changeTime, bool alteredPrefix)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "observed.log");
        const string prefix = "initial\n";
        const string tail = "padding\nvisited\nold-end\n";
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, prefix);
        File.SetLastWriteTimeUtc(path, time);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var file = (FileStream)Field(log, "_file")!;
        var original = LogView.FileStamp.Read(path, file);
        Assert.True(original.Exists);
        Assert.Equal(time, original.LastWriteUtc);
        Assert.Equal(prefix.Length, original.Length);
        Assert.Equal(original, Field(log, "_fileStamp"));
        Assert.Equal("initial", log.VisibleLogText.Text);

        if (alteredPrefix) await File.WriteAllTextAsync(path, "altered\n" + tail);
        else await File.AppendAllTextAsync(path, tail);
        File.SetLastWriteTimeUtc(path, time);
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 16 && !(bool)Field(log, "_busy")!);
        ((Button)Field(log, "_hideButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var paused = log.CaptureState();
        Assert.False(paused.AutoRefresh);
        Assert.True(paused.IndexPaused);
        Assert.Equal(alteredPrefix ? prefix.Length : prefix.Length + tail.Length, paused.Size);
        Assert.Equal((16L, 16L), (paused.Offset, paused.HiddenOffset));
        Assert.StartsWith("visited", log.VisibleLogText.Text);

        if (!keepTail)
        {
            await File.WriteAllTextAsync(path, prefix);
            File.SetLastWriteTimeUtc(path, changeTime ? time.AddDays(1) : time);
        }
        var now = LogView.FileStamp.Read(path, file);
        Assert.Equal(original with
        {
            Length = keepTail ? prefix.Length + tail.Length : prefix.Length,
            LastWriteUtc = changeTime ? time.AddDays(1) : time
        }, now);
        Assert.Equal(original, Field(log, "_fileStamp"));
        Assert.False((bool)Field(log, "_busy")!);
        log.SetAutoRefresh(true);
        // The immediate tick either returns synchronously or marks the page busy before awaiting I/O.
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        var state = log.CaptureState();
        Assert.True(state.AutoRefresh);
        Assert.True(state.IndexPaused);
        Assert.Equal(now, Field(log, "_fileStamp"));
        var live = Snapshot(log, state);
        using var opened = new LogView(path, state: state);
        await opened.InitialPageLoad;
        var reopened = Snapshot(opened, opened.CaptureState());
        var offset = keepTail ? 16L : 0L;
        var expected = (keepTail ? "visited" : "initial", (long?)offset, offset, offset, now.Length);
        Assert.True(live == expected && reopened == expected,
            $"First line, current, offset, hidden, size: expected {expected}; live {live}; reopened {reopened}; paused size {paused.Size}");

        static (string?, long?, long, long, long) Snapshot(LogView view, LogTabState saved) =>
            (view.VisibleLogText.Text?.Split('\n')[0].TrimEnd('\r'), view.CurrentOffset,
                saved.Offset, saved.HiddenOffset, saved.Size);
    });
}
