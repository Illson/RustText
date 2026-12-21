using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Highlighting;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SlowHighlightingTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Skip = "Открыть без подсветки";
    private const string Wait = "Подождать";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SlowHighlightingOffersAChoiceAndPreservesEdits(bool skip) =>
        WithScriptAsync(async (window, editor, release) =>
        {
            var document = editor.Document;
            var text = document.Text;
            if (skip) Assert.IsType<Grid>(editor.Parent).Width = 240;
            document.Insert(0, "# ");
            await HeadlessTests.WaitForAsync(() => FirstColor(editor) == FocusTheme.Muted.Color);

            var slow = new DelayedDefinition(editor.SyntaxHighlighting!, release);
            var elapsed = Stopwatch.StartNew();
            editor.SyntaxHighlighting = slow;
            editor.TextArea.TextView.EnsureVisualLines();
            Assert.Null(VisibleButton(window, Skip));
            Assert.Null(VisibleButton(window, Wait));
            await HeadlessTests.WaitForAsync(() => slow.Started.IsCompleted);
            Assert.Equal("# " + text, editor.Text);
            Assert.False(editor.IsReadOnly);

            await HeadlessTests.WaitForAsync(() => VisibleButton(window, Skip) is not null);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(3) - TimeSpan.FromMilliseconds(50));
            Assert.NotNull(VisibleButton(window, Wait));
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), label =>
                label.IsEffectivelyVisible && label.Text == Ui.Text("Подсветка синтаксиса занимает больше 3 секунд."));
            window.UpdateLayout();
            var button = VisibleButton(window, skip ? Skip : Wait)!;
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.Null(VisibleButton(window, Skip));
            Assert.Null(VisibleButton(window, Wait));
            Assert.True(editor.TextArea.IsKeyboardFocusWithin);
            Assert.Same(document, editor.Document);
            Assert.Equal("# " + text, editor.Text);
            if (skip) Assert.Null(editor.SyntaxHighlighting);
            else Assert.Same(slow, editor.SyntaxHighlighting);

            release.Set();
            await slow.Resumed.WaitAsync(TimeSpan.FromSeconds(8));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            if (!skip) await HeadlessTests.WaitForAsync(() => FirstColor(editor) == FocusTheme.Muted.Color);
            Assert.Same(document, editor.Document);
            editor.Undo();
            Assert.Equal(text, editor.Text);
            if (skip)
            {
                Assert.Null(editor.SyntaxHighlighting);
                Assert.Equal(FocusTheme.Text.Color, FirstColor(editor));
            }
            else
            {
                await HeadlessTests.WaitForAsync(() => FirstColor(editor) == FocusTheme.Link.Color);
            }
            Assert.Null(VisibleButton(window, Skip));
        });

    [Fact]
    public Task EditingDuringHighlightingDiscardsTheOldResult() =>
        WithScriptAsync(async (window, editor, release) =>
        {
            var slow = new DelayedDefinition(editor.SyntaxHighlighting!, release);
            editor.SyntaxHighlighting = slow;
            editor.TextArea.TextView.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => slow.Started.IsCompleted);
            editor.Document.Insert(0, "# ");
            try
            {
                await HeadlessTests.WaitForAsync(() => FirstColor(editor) == FocusTheme.Muted.Color);
                release.Set();
                await slow.Resumed.WaitAsync(TimeSpan.FromSeconds(8));
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                Assert.Equal(FocusTheme.Muted.Color, FirstColor(editor));
                Assert.Null(VisibleButton(window, Skip));
            }
            finally { editor.Undo(); }
        });

    [Fact]
    public Task ClosingTheTabDoesNotWaitForHighlighting() =>
        WithScriptAsync(async (window, editor, release) =>
        {
            var slow = new DelayedDefinition(editor.SyntaxHighlighting!, release);
            editor.SyntaxHighlighting = slow;
            editor.TextArea.TextView.EnsureVisualLines();
            await HeadlessTests.WaitForAsync(() => slow.Started.IsCompleted);
            var active = typeof(MainWindow).GetProperty("ActiveTab", Flags)!.GetValue(window);
            var close = (Task)typeof(MainWindow).GetMethod("CloseTabAsync", Flags)!.Invoke(window, [active])!;
            await close.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(slow.Resumed.IsCompleted);
            Assert.DoesNotContain(editor, window.GetVisualDescendants());
            release.Set();
            await slow.Resumed.WaitAsync(TimeSpan.FromSeconds(8));
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.Null(VisibleButton(window, Skip));
        });

    private static Task WithScriptAsync(Func<MainWindow, DocumentEditor, ManualResetEventSlim, Task> check) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "slow.ps1");
            await File.WriteAllTextAsync(path, "Get-Item -Path $path\n" + string.Concat(Enumerable.Repeat("# comment\n", 1024)));
            using var release = new ManualResetEventSlim();
            var window = new MainWindow([path]);
            window.Show();
            try
            {
                var ready = typeof(MainWindow).GetField("_restoreFinished", Flags)!;
                await HeadlessTests.WaitForAsync(() => ready.GetValue(window) is true);
                var editor = Assert.Single(window.GetVisualDescendants().OfType<DocumentEditor>());
                await HeadlessTests.WaitForAsync(() => FirstColor(editor) == FocusTheme.Link.Color);
                await check(window, editor, release);
            }
            finally
            {
                release.Set();
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        });

    private static Button? VisibleButton(MainWindow window, string caption) =>
        window.GetVisualDescendants().OfType<Button>().SingleOrDefault(button =>
            button.IsEffectivelyVisible && Equals(button.Content, Ui.Text(caption)));

    private static Color FirstColor(DocumentEditor editor)
    {
        var view = editor.TextArea.TextView;
        view.EnsureVisualLines();
        var element = view.GetOrConstructVisualLine(editor.Document.Lines[0]).Elements.First();
        return Assert.IsAssignableFrom<ISolidColorBrush>(element.TextRunProperties.ForegroundBrush).Color;
    }

    internal sealed class DelayedDefinition(IHighlightingDefinition source, ManualResetEventSlim release)
        : IHighlightingDefinition
    {
        private readonly int _uiThread = Environment.CurrentManagedThreadId;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => _started.Task;
        public Task Resumed => _resumed.Task;
        public string Name => source.Name;
        public HighlightingRuleSet MainRuleSet
        {
            get
            {
                if (Environment.CurrentManagedThreadId != _uiThread && _started.TrySetResult())
                {
                    if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                    _resumed.SetResult();
                }
                return source.MainRuleSet;
            }
        }
        public HighlightingRuleSet GetNamedRuleSet(string name) => source.GetNamedRuleSet(name);
        public HighlightingColor GetNamedColor(string name) => source.GetNamedColor(name);
        public IEnumerable<HighlightingColor> NamedHighlightingColors => source.NamedHighlightingColors;
        public IDictionary<string, string> Properties => source.Properties;
    }
}
