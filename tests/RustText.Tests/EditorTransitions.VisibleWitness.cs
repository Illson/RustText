using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(79, false)]
    [InlineData(80, true)]
    public Task VisibleWitnessOnResumeAfterPrefixReturns(int rows, bool hasMore)
        => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "visible.log");
        const string prefix = "initial\n";
        var tail = string.Concat(Enumerable.Repeat("x\n", rows));
        await File.WriteAllTextAsync(path, prefix);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var file = (FileStream)Field(log, "_file")!;
        var original = LogView.FileStamp.Read(path, file);
        Assert.NotEmpty(original.Identity);
        Assert.Equal("initial", log.VisibleLogText.Text);

        await File.WriteAllTextAsync(path, "altered\n" + tail);
        Assert.Equal(original.Identity, LogView.FileStamp.Read(path, file).Identity);
        Click("_middleButton");
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset > prefix.Length && Idle());
        Assert.Equal("x", FirstLine());
        Click("_startButton");
        await HeadlessTests.WaitForAsync(() => log.CurrentOffset == 0 && Idle());
        Assert.Equal("altered", FirstLine());
        var page = Assert.IsType<LogPage>(Field(log, "_page"));
        Assert.Equal(hasMore, page.HasMore);
        Assert.Equal(prefix.Length + tail.Length, page.FileLength);
        var paused = log.CaptureState();
        Assert.False(paused.AutoRefresh);
        Assert.True(paused.IndexPaused);
        Assert.Equal((0L, 0L), (paused.Offset, paused.HiddenOffset));
        Assert.Equal(prefix.Length, paused.Size);

        await File.WriteAllTextAsync(path, prefix + tail);
        var now = LogView.FileStamp.Read(path, file);
        Assert.Equal(original.Identity, now.Identity);
        Assert.Equal(page.FileLength, now.Length);
        Assert.Equal(original, Field(log, "_fileStamp"));
        Click("_pauseButton");
        await HeadlessTests.WaitForAsync(() => now.Equals(Field(log, "_fileStamp")) && Idle());
        var resumed = log.CaptureState();
        Assert.True(resumed.AutoRefresh);
        Assert.True(resumed.IndexPaused);
        Assert.Equal(now.Length, resumed.Size);
        var first = FirstLine();

        // Observe a real periodic tick after the immediate refresh triggered by the button.
        var timer = (DispatcherTimer)Field(log, "_refreshTimer")!;
        var ticked = false;
        timer.Tick += (_, _) => ticked = true;
        await HeadlessTests.WaitForAsync(() => ticked && Idle());
        Assert.Equal(now, Field(log, "_fileStamp"));
        Assert.Equal(0, log.CurrentOffset);
        Assert.Equal(prefix + tail, await File.ReadAllTextAsync(path));
        Assert.Equal(("initial", "initial"), (first, FirstLine()));

        bool Idle() => !(bool)Field(log, "_busy")!;
        string? FirstLine() => log.VisibleLogText.Text?.Split('\n')[0].TrimEnd('\r');
        void Click(string name)
        {
            var button = (Button)Field(log, name)!;
            Assert.True(button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    });
}
