using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SyntaxPagesTests
{
    [Fact]
    public Task CachedLinesDoNotRestartWorkOrRedrawUncolouredText() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new DocumentEditor { Text = new string(' ', 4097) + new string('\n', 63) +
            string.Concat(Enumerable.Repeat("if (ready) run();\n", 17 * 64)) };
        var document = editor.Document;
        var view = editor.TextArea.TextView;
        var window = new Window { Content = editor, Width = 600, Height = 300 };
        window.Show();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            view.EnsureVisualLines();
            var first = view.GetVisualLine(1);
            Assert.NotNull(first);
            var completed = 0;
            using var pages = new SyntaxPages(ScriptHighlighting.ForExtension(".js")!, view, document,
                visible => { if (!visible) completed++; });
            var line = document.GetLineByNumber(64);
            Assert.Null(pages.GetSections(line));
            Assert.Null(pages.GetSections(document.GetLineByNumber(63)));
            await HeadlessTests.WaitForAsync(() => completed == 1);
            window.UpdateLayout();
            view.EnsureVisualLines();
            Assert.Same(first, view.GetVisualLine(1));
            var cached = pages.GetSections(line);
            Assert.NotNull(cached);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 256; i++)
                if (!ReferenceEquals(cached, pages.GetSections(line))) Assert.Fail("Cached line was rebuilt.");
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1024);

            for (var page = 1; page <= 16; page++)
            {
                var next = document.GetLineByNumber(page * 64 + 1);
                Assert.Null(pages.GetSections(next));
                await HeadlessTests.WaitForAsync(() => completed == page + 1);
                Assert.NotNull(pages.GetSections(next));
                if (page is 14 or 15) Assert.Same(cached, pages.GetSections(line));
            }
            Assert.Null(pages.GetSections(line)); // Page 17 evicted the farthest one.
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task EditAndDisposeCancelPendingSyntaxAndPreventLatePublication() => HeadlessTests.RunAsync(async profile =>
    {
        var editor = new DocumentEditor { Text = "if (ready) run();" };
        var document = editor.Document;
        var callbacks = new List<bool>();
        using var release = new ManualResetEventSlim();
        var slow = new SlowHighlightingTests.DelayedDefinition(ScriptHighlighting.ForExtension(".js")!, release);
        var pages = new SyntaxPages(slow, editor.TextArea.TextView, document, callbacks.Add);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var work = typeof(SyntaxPages).GetField("_work", flags)!;
        CancellationTokenSource Start()
        {
            Assert.Null(pages.GetSections(document.GetLineByNumber(1)));
            return Assert.IsType<CancellationTokenSource>(work.GetValue(pages));
        }

        var stale = Start();
        CancellationTokenSource pending;
        try
        {
            await slow.Started.WaitAsync(TimeSpan.FromSeconds(8));
            document.Insert(0, "//");
            Assert.True(stale.IsCancellationRequested);
            pending = Start();
        }
        finally
        {
            pages.Dispose();
            release.Set();
        }
        Assert.True(pending.IsCancellationRequested);
        await slow.Resumed.WaitAsync(TimeSpan.FromSeconds(8));
        static bool Disposed(CancellationTokenSource source)
        {
            try { _ = source.Token; return false; }
            catch (ObjectDisposedException) { return true; }
        }
        await HeadlessTests.WaitForAsync(() => Disposed(stale) && Disposed(pending));
        Assert.Null(work.GetValue(pages));
        Assert.Empty(Assert.IsAssignableFrom<System.Collections.IDictionary>(
            typeof(SyntaxPages).GetField("_pages", flags)!.GetValue(pages)));
        Assert.Equal([false, false], callbacks);
    });

    [Theory]
    [InlineData(".ps1", "<#", "#>", "Get-Item $path")]
    [InlineData(".js", "/*", "*/", "if (ready) run();")]
    public Task JumpAcrossPagesKeepsMultilineStateAndEditsInvalidateFollowingLines(
        string extension, string start, string end, string command) => HeadlessTests.RunAsync(async _ =>
    {
        const int lines = 4800;
        var text = start + "\n" + string.Concat(Enumerable.Repeat("plain\n", lines)) + command + "\n" + end + "\n" + command;
        var document = new TextDocument(text);
        var editor = new DocumentEditor
        {
            Document = document,
            Foreground = FocusTheme.Text,
            SyntaxHighlighting = ScriptHighlighting.ForExtension(extension)
        };
        var window = new Window { Width = 900, Height = 600, Content = editor };
        window.Show();
        try
        {
            var view = editor.TextArea.TextView;
            Color FirstColor(int number)
            {
                view.EnsureVisualLines();
                var element = view.GetOrConstructVisualLine(document.GetLineByNumber(number)).Elements.First();
                return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
            }

            var codeColor = extension == ".ps1" ? FocusTheme.Link.Color : FocusTheme.JsonLiteral.Color;
            editor.ScrollToEnd();
            await HeadlessTests.WaitForAsync(() => FirstColor(lines + 4) == codeColor);
            Assert.Equal(FocusTheme.Muted.Color, FirstColor(lines + 2));
            document.Replace(0, start.Length, "  ");
            await HeadlessTests.WaitForAsync(() => FirstColor(lines + 2) == codeColor);
            editor.Undo();
            await HeadlessTests.WaitForAsync(() => FirstColor(lines + 2) == FocusTheme.Muted.Color);
            Assert.Equal(text, editor.Text);
        }
        finally
        {
            editor.SyntaxHighlighting = null;
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });
}
