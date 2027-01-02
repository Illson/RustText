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
        if (duringRead) stream.DuringProbe = Append;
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
    public Task PageLengthBelongsToOneRead(string action, bool during) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "extent.log");
        const string original = "initial\npadding\ncurrent\nold-end\n";
        const string tail = "new-end\n";
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await File.WriteAllTextAsync(path, original);
        File.SetLastWriteTimeUtc(path, time);
        using var stream = new PageBoundaryStream(path);
        using var log = new LogView(path, state: new(AutoRefresh: false, IndexPaused: true));
        await log.InitialPageLoad;
        var append = action == "append";
        var interrupted = during && !append;
        var reader = Assert.IsType<LogDataReader>(Field(log, "_reader"));
        typeof(LogView).GetField("_reader", Private)!.SetValue(log, new LogDataReader(stream, reader.Encoding));
        stream.BeforePage = () =>
        {
            if (interrupted) File.WriteAllText(path, original[..24]);
        };
        stream.AfterLength = () =>
        {
            if (append && during) File.AppendAllText(path, tail);
        };
        stream.AfterPage = () =>
        {
            if (!interrupted) return;
            File.WriteAllText(path, original);
            File.SetLastWriteTimeUtc(path, time);
        };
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

    private sealed class PageBoundaryStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete)
    {
        private readonly int _owner = Environment.CurrentManagedThreadId;
        public Action? DuringProbe, BeforePage, AfterLength, AfterPage;
        public bool Completed => _reads >= 3;
        private int _reads;

        public override long Length
        {
            get
            {
                // Skip the midpoint calculation on the UI thread. The worker samples the prefix,
                // fixes the page extent, then checks for truncation. Never fake the file length.
                if (Environment.CurrentManagedThreadId == _owner) return base.Length;
                var read = Interlocked.Increment(ref _reads);
                if (read == 1) DuringProbe?.Invoke();
                if (read == 2) BeforePage?.Invoke();
                if (read == 3) AfterPage?.Invoke();
                var length = base.Length;
                if (read == 2) AfterLength?.Invoke();
                return length;
            }
        }
    }
}
