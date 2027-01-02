using Avalonia.Controls;
using Avalonia.Interactivity;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task PausedPageMustBelongToResumedRevision(bool temporaryRewrite, bool append)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "pause.log");
        var tail = string.Concat(Enumerable.Repeat("x\n", 180));
        var original = "initial\n" + tail;
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var file = (FileStream)Field(log, "_file")!;
        var stamp = LogView.FileStamp.Read(path, file);
        Assert.StartsWith("initial", log.VisibleLogText.Text);
        if (temporaryRewrite)
        {
            await File.WriteAllTextAsync(path, "altered\n" + tail);
            File.SetLastWriteTimeUtc(path, time);
        }
        Assert.Equal(stamp, LogView.FileStamp.Read(path, file));
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset > 0 && !(bool)Field(log, "_busy")!);
        ((Button)Field(log, "_startButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 0 && !(bool)Field(log, "_busy")!);
        log.VisibleLogText.SelectionStart = 0;
        log.VisibleLogText.SelectionEnd = 7;
        Assert.Equal(temporaryRewrite ? "altered" : "initial", log.VisibleLogText.SelectedText);
        if (temporaryRewrite) await File.WriteAllTextAsync(path, original);
        if (append) await File.AppendAllTextAsync(path, "extra\n");
        File.SetLastWriteTimeUtc(path, time);
        var now = LogView.FileStamp.Read(path, file);
        Assert.Equal(stamp with { Length = original.Length + (append ? 6 : 0) }, now);
        log.SetAutoRefresh(true);
        await HeadlessTests.WaitForAsync(() => !(bool)Field(log, "_busy")!);
        Assert.Equal(now, Field(log, "_fileStamp"));
        Assert.StartsWith("initial", log.VisibleLogText.Text);
        Assert.Equal(temporaryRewrite ? "" : "initial", log.VisibleLogText.SelectedText);
        Assert.Equal(0, log.CurrentOffset);
        Assert.Equal(now.Length, log.CaptureState().Size);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PausedPageCannotLendOldProofToANewHiddenBoundary(bool temporaryRewrite)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "pause.log");
        const string original = "initial\npadding\ncurrent\nold-end\n";
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        if (temporaryRewrite) await File.WriteAllTextAsync(path, original.Replace("current", "visited"));
        ((Button)Field(log, "_middleButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 16 && !(bool)Field(log, "_busy")!);
        Assert.StartsWith(temporaryRewrite ? "visited" : "current", log.VisibleLogText.Text);
        ((Button)Field(log, "_hideButton")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (temporaryRewrite) await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        var state = log.CaptureState();
        Assert.Equal((16L, 16L), (state.Offset, state.HiddenOffset));
        using var opened = new LogView(path, state: state);
        await opened.InitialPageLoad;
        var offset = temporaryRewrite ? 0L : 16L;
        Assert.Equal(offset, opened.CurrentOffset);
        Assert.Equal(offset, opened.CaptureState().HiddenOffset);
        Assert.StartsWith(temporaryRewrite ? "initial" : "current", opened.VisibleLogText.Text);
    });
}
