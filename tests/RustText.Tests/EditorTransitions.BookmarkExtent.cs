using Avalonia.Controls;
using Avalonia.Interactivity;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task BookmarkExtentTracksPausedPageNotDiskAtCapture(bool rewrite, bool resume)
        => CheckPausedBookmarkAsync(rewrite, resume, alteredPrefix: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BookmarkExtentRejectsUnwitnessedPageAfterPrefixReturns(bool resume)
        => CheckPausedBookmarkAsync(rewrite: true, resume: resume, alteredPrefix: true);

    private static Task CheckPausedBookmarkAsync(bool rewrite, bool resume, bool alteredPrefix)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "extent.log");
        const string prefix = "initial\n";
        const string tail = "padding\nvisited\nold-end\n";
        const int middle = 16;
        await File.WriteAllTextAsync(path, prefix);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        Assert.Equal("initial", log.VisibleLogText.Text);
        if (alteredPrefix) await File.WriteAllTextAsync(path, "altered\n" + tail);
        else await File.AppendAllTextAsync(path, tail);
        Assert.Equal(prefix.Length, log.CaptureState().Size);
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == middle);
        Assert.StartsWith("visited", log.VisibleLogText.Text);
        ((Button)Field(log, "_hideButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        // Both files grow again, so a timestamp check alone cannot distinguish them.
        if (rewrite) await File.WriteAllTextAsync(path, prefix + "padding\nchanged\nnew-end\n");
        await File.AppendAllTextAsync(path, "extra\n");
        var state = log.CaptureState();
        Assert.False(state.AutoRefresh);
        Assert.Equal(middle, state.Offset);
        Assert.Equal(middle, state.HiddenOffset);
        Assert.Equal(alteredPrefix ? prefix.Length : prefix.Length + tail.Length, state.Size);
        if (resume)
        {
            log.SetAutoRefresh(true);
            await HeadlessTests.WaitForAsync(() => log.VisibleLogText.Text?.EndsWith("extra") == true);
            Assert.StartsWith(rewrite ? "initial" : "visited", log.VisibleLogText.Text);
            Assert.Equal(rewrite ? 0 : middle, log.CurrentOffset);
            Assert.Equal(rewrite ? 0 : middle, log.CaptureState().HiddenOffset);
            return;
        }
        using var opened = new LogView(path, state: state);
        await opened.InitialPageLoad;
        Assert.StartsWith(rewrite ? "initial" : "visited", opened.VisibleLogText.Text);
        Assert.Equal(rewrite ? 0 : middle, opened.CurrentOffset);
        Assert.Equal(rewrite ? 0 : middle, opened.CaptureState().HiddenOffset);
    });

    [Theory]
    [InlineData(8, 8, 8)]
    [InlineData(-1, 8, 0)]
    [InlineData(8, -1, 0)]
    [InlineData(16, 0, 0)]
    [InlineData(16, 16, 0)]
    [InlineData(8, 16, 0)]
    public Task BookmarkExtentRejectsCoordinatesPastWitness(long offset, long hidden, long expected)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "legacy.log");
        await File.WriteAllTextAsync(path, "initial\n");
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var state = log.CaptureState() with { Offset = offset, HiddenOffset = hidden };
        await File.AppendAllTextAsync(path, "padding\nchanged\n");
        using var opened = new LogView(path, state: state);
        await opened.InitialPageLoad;
        Assert.StartsWith(expected == 0 ? "initial" : "padding", opened.VisibleLogText.Text);
        Assert.Equal(expected, opened.CurrentOffset);
        Assert.Equal(expected, opened.CaptureState().HiddenOffset);
    });
}
