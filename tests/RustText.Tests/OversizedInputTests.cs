using System.Reflection;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using System.Diagnostics;
using Xunit.Abstractions;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class OversizedInputTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(2048, 96, false, 0)]
    [InlineData(2048, 4096, false, 0)]
    [InlineData(2049, 4096, false, 0)]
    [InlineData(2049, 4096, true, 0)]
    [InlineData(2049, 4096, true, 1)]
    [InlineData(2048, 4096, false, 64)]
    [InlineData(2049, 7950, true, 1)]
    [InlineData(2049, 7951, true, 1)]
    [InlineData(2049, 7951, false, 64)]
    public Task PasteAndRedoKeepTheCaretInTheViewport(int rows, int added, bool shortcut, int wrappedTail) =>
        CheckPasteViewportAsync(rows, added, shortcut, wrappedTail, unwrappedTailWidth: 0);

    [Theory]
    [InlineData(4095, 200)]
    [InlineData(4096, 200)]
    [InlineData(4095, 900)]
    [InlineData(4096, 900)]
    public Task PasteAndRedoKeepTheCaretInTheViewportWithoutWrap(int added, int tailWidth) =>
        CheckPasteViewportAsync(5904, added, true, 0, tailWidth);

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task PasteAtWrapBoundaryDrawsTheWholeCaret(int extra) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            var original = string.Concat(Enumerable.Repeat("xyz\n", 2000));
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", original);
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(window), "Editor"));
            editor.WordWrap = true;
            var view = editor.TextArea.TextView;
            await HeadlessTests.WaitForAsync(() => editor.TextArea.Focus());
            window.UpdateLayout();
            const int columns = 128;
            var width = Math.Ceiling(view.WideSpaceWidth * columns) + extra;
            window.Width = window.ClientSize.Width + width - view.Bounds.Width;
            await HeadlessTests.WaitForAsync(() => view.Bounds.Width == width);
            editor.CaretOffset = original.Length;
            editor.TextArea.Caret.BringCaretToView();
            window.UpdateLayout();

            var insert = string.Concat(Enumerable.Repeat("abc\n", 4096)) + new string('x', columns);
            await window.Clipboard!.SetTextAsync(insert);
            editor.Paste();
            await HeadlessTests.WaitForAsync(() => editor.LineCount == 6097);
            CheckEnd();
            Assert.True(editor.Undo());
            Assert.Equal(original, editor.Text);
            Assert.True(editor.Redo());
            CheckEnd();

            void CheckEnd()
            {
                window.UpdateLayout();
                Assert.Equal(original + insert, editor.Text);
                Assert.Equal(editor.Text.Length, editor.CaretOffset);
                Assert.Equal(0, view.ScrollOffset.X);
                Assert.Equal(extra < 0 ? 2 : 1, view.GetVisualLine(editor.LineCount).TextLines.Count);
                var caret = editor.TextArea.Caret.CalculateCaretRectangle().Translate(-view.ScrollOffset);
                // The last two pixels must be painted inside the clip when the row fits exactly.
                HeadlessTests.AssertCaretPixels(window, editor, position: extra is 0 or 1 ? caret.WithX(width - 2) : caret);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(9999)]
    [InlineData(10_000)]
    public Task UndoReplacingAllRowsShowsTheWholeCaretAtLineEnd(int rows) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            var original = string.Concat(Enumerable.Repeat("old\n", rows - 1)) + new string('x', 874);
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", original);
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(window), "Editor"));
            editor.WordWrap = false;
            await HeadlessTests.WaitForAsync(() => editor.TextArea.Focus());
            window.UpdateLayout();
            editor.SelectAll();
            editor.TextArea.Caret.BringCaretToView();
            window.UpdateLayout();
            var viewer = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            viewer.Offset = viewer.ScrollBarMaximum;
            HeadlessTests.AssertCaretPixels(window, editor);

            var replacement = string.Concat(Enumerable.Repeat("mix Ж😀\n", 5000)) + "short";
            await window.Clipboard!.SetTextAsync(replacement);
            editor.Paste();
            await HeadlessTests.WaitForAsync(() => editor.LineCount == 5001);
            Assert.Equal(replacement, editor.Text);
            HeadlessTests.AssertCaretPixels(window, editor);
            Assert.True(editor.Undo());
            Assert.Equal(original, editor.Text);
            Assert.Equal(original.Length, editor.CaretOffset);
            HeadlessTests.AssertCaretPixels(window, editor);
        }
        finally { await CloseAsync(window); }
    });

    private Task CheckPasteViewportAsync(int rows, int added, bool shortcut, int wrappedTail, int unwrappedTailWidth) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            var text = string.Join('\n', Enumerable.Repeat(new string('x', 450), rows));
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", text);
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(window), "Editor"));
            editor.WordWrap = unwrappedTailWidth == 0;
            var view = editor.TextArea.TextView;
            var caret = editor.TextArea.Caret;
            await HeadlessTests.WaitForAsync(() => editor.TextArea.Focus());
            window.UpdateLayout();
            var viewer = Assert.Single(editor.GetVisualDescendants().OfType<ScrollViewer>());
            // Start at the top without wrapping so the old vertical range already suffices.
            var start = editor.WordWrap ? editor.Document.GetLineByNumber(1235).Offset + 141 : 0;
            editor.CaretOffset = start;
            // Measuring the first wrapped rows changes their estimated heights.
            for (var pass = 0; editor.WordWrap && pass < 3; pass++)
            {
                viewer.Offset = new Vector(0, view.GetVisualTopByDocumentLine(caret.Line) - 215);
                window.UpdateLayout();
            }
            Assert.True(await CaretVisibleAsync());

            var originalWidth = view.Bounds.Width;
            var originalMaximum = viewer.ScrollBarMaximum;
            // Fill one row exactly before the line numbers grow from four to five digits.
            var gutterCase = rows + added is 9999 or 10_000;
            var tailWidth = gutterCase ? (int)(originalWidth / view.WideSpaceWidth) : 450;
            var insert = string.Concat(Enumerable.Repeat("mix Ж😀\n", added - wrappedTail))
                + string.Concat(Enumerable.Repeat(new string('a', tailWidth) + "\n", wrappedTail))
                + new string('b', unwrappedTailWidth);
            var expected = text.Insert(start, insert);
            await window.Clipboard!.SetTextAsync(insert);
            if (shortcut)
            {
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            }
            else editor.Paste();
            await HeadlessTests.WaitForAsync(() => editor.LineCount == rows + added);
            var pasted = await CaretVisibleAsync();
            if (!editor.WordWrap) HeadlessTests.AssertCaretPixels(window, editor);
            if (gutterCase)
            {
                var expanded = rows + added == 10_000;
                Assert.Equal(expanded, view.Bounds.Width < originalWidth);
                if (editor.WordWrap && pasted) Assert.Equal(expanded ? 2 : 1, view.GetVisualLine(caret.Line - 1).TextLines.Count);
            }
            if (!editor.WordWrap)
            {
                Assert.True(view.ScrollOffset.Y < originalMaximum.Y);
                Assert.Equal(unwrappedTailWidth > 450, caret.CalculateCaretRectangle().Right - view.Bounds.Width > originalMaximum.X);
            }
            Assert.Equal(expected, editor.Text);
            Assert.Equal(start + insert.Length, editor.CaretOffset);

            Assert.True(editor.Undo());
            var undone = await CaretVisibleAsync();
            Assert.Equal(text, editor.Text);
            Assert.Equal(start, editor.CaretOffset);
            Assert.True(editor.Redo());
            var redone = await CaretVisibleAsync();
            if (!editor.WordWrap) HeadlessTests.AssertCaretPixels(window, editor);
            Assert.Equal(expected, editor.Text);
            Assert.Equal(start + insert.Length, editor.CaretOffset);
            Assert.Equal(insert, await window.Clipboard!.TryGetTextAsync());
            Assert.True(pasted && undone && redone, $"Caret visible: paste={pasted}, undo={undone}, redo={redone}");

            // A scroll after the command but before the next layout must win.
            Assert.True(editor.Undo());
            Assert.True(await CaretVisibleAsync());
            Assert.True(editor.Redo());
            viewer.Offset = default;
            Assert.False(await CaretVisibleAsync());
            Assert.Equal(default(Vector), view.ScrollOffset);

            async Task<bool> CaretVisibleAsync()
            {
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                view.EnsureVisualLines();
                Assert.True(editor.TextArea.IsKeyboardFocusWithin);
                Assert.Equal(viewer.Offset.X, view.ScrollOffset.X, 3);
                Assert.Equal(viewer.Offset.Y, view.ScrollOffset.Y, 3);
                output.WriteLine($"Caret {caret.Line}:{caret.Column}; visible {view.VisualLines[0].FirstDocumentLine.LineNumber}" +
                    $"..{view.VisualLines[^1].LastDocumentLine.LineNumber}; offset={view.ScrollOffset}; view={view.Bounds.Size}");
                return view.VisualLines.Contains(view.GetVisualLine(caret.Line))
                    && new Rect(view.Bounds.Size).Contains(caret.CalculateCaretRectangle().Center - view.ScrollOffset);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(51_000, 8)]
    [InlineData(115_000, 80)]
    public Task CtrlVPastesIntoOrdinaryEditorAndClosedDraftRestoresInFull(int rows, int width) => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", "prefix suffix");
            var tab = ActiveTab(window);
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(tab, "Editor"));
            await HeadlessTests.WaitForAsync(() => editor.TextArea.Focus());
            editor.CaretOffset = 7;
            var row = new string('я', width);
            var paste = string.Concat(Enumerable.Repeat(row + "\r\n", rows)) + "конец";
            var expected = "prefix " + paste.Replace("\r\n", "\n") + "suffix";
            await window.Clipboard!.SetTextAsync(paste);
            var timer = Stopwatch.StartNew();
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => editor.LineCount == rows + 1);
            output.WriteLine($"Ctrl+V, {rows} rows: {timer.ElapsedMilliseconds} ms");
            Assert.Same(editor, Property(tab, "Editor"));
            Assert.Null(Property(tab, "Log"));
            Assert.Equal(expected, editor.Text);
            window.KeyTextInput("!");
            Assert.Equal(expected.Insert(expected.Length - 6, "!"), editor.Text);
            editor.Undo();
            Assert.Equal(expected, editor.Text);
            editor.Undo();
            Assert.Equal("prefix suffix", editor.Text);
            editor.Redo();
            await (Task)Invoke(window, "CloseTabAsync", tab)!;
            Assert.DoesNotContain(tab, Tabs(window));
            await (Task)Invoke(window, "RestoreLastClosedAsync")!;
            var restored = Assert.IsAssignableFrom<TextEditor>(Property(ActiveTab(window), "Editor"));
            Assert.Equal(expected, restored.Text);
            restored.SelectAll();
            restored.TextArea.PerformTextInput("снова");
            Assert.Equal("снова", restored.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task GeneratorWrapsLongTemplatesAndInsertsExamplesAtTheSelection() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGenerator");
            var dialog = Assert.Single(window.OwnedWindows);
            await HeadlessTests.WaitForAsync(() => dialog.IsActive);
            dialog.UpdateLayout();
            var template = dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.AcceptsReturn);
            Assert.True(string.IsNullOrEmpty(template.Text));
            Assert.True(template.IsFocused);

            var initial = template.Bounds;
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            await HeadlessTests.WaitForAsync(() => dialog.ClientSize == new Size(dialog.MinWidth, dialog.MinHeight));
            var prefix = new string('x', 4096);
            template.Text = prefix + "old!";
            template.SelectionStart = prefix.Length;
            template.SelectionEnd = prefix.Length + 3;
            dialog.UpdateLayout();
            Assert.True(template.Bounds.Height < initial.Height && template.Bounds.Width < initial.Width);
            var scroll = Assert.Single(template.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
            Assert.True(scroll.Extent.Width <= scroll.Viewport.Width);

            Insert("{int_from_1}");
            Insert("{guid}");
            Insert("{rand_string_8}");
            Assert.True(template.IsFocused);
            Assert.Equal(prefix + "{int_from_1}{guid}{rand_string_8}!", template.Text);
            template.Undo();
            Assert.Equal(prefix + "{int_from_1}{guid}!", template.Text);

            void Insert(string token)
            {
                var label = dialog.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == token);
                var point = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), dialog)!.Value;
                dialog.MouseDown(point, MouseButton.Left);
                dialog.MouseUp(point, MouseButton.Left);
            }
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task GeneratorOpensAFullUntitledTabWithoutSaving(bool returnToEditor) => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGroups");
            Invoke(window, "NewTab", "исходный текст");
            var original = ActiveTab(window);
            var tabCount = Tabs(window).Count();
            Invoke(window, "ShowGenerator");
            var dialog = Assert.Single(window.OwnedWindows);
            try
            {
                await HeadlessTests.WaitForAsync(() => dialog.IsActive);
                dialog.UpdateLayout();
                const int rows = 100_000;
                var prefix = new string('x', 90);
                var inputs = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
                inputs.Single(box => box.AcceptsReturn).Text = prefix + "{int_from_1}";
                inputs.Single(box => Equals(box.PlaceholderText, "Количество строк")).Text = "100000";
                var generate = dialog.GetVisualDescendants().OfType<Button>()
                    .Single(button => Equals(button.Content, "В новую вкладку"));
                generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (returnToEditor)
                {
                    typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(dialog, null);
                    window.Activate();
                }
                await HeadlessTests.WaitForAsync(() => generate.IsEnabled);

                Assert.Equal(tabCount + 1, Tabs(window).Count());
                var generated = Assert.Single(Tabs(window), tab => !ReferenceEquals(tab, original));
                var expectedActive = returnToEditor ? original : generated;
                Assert.Same(expectedActive, ActiveTab(window));
                Assert.Null(Property(generated, "Path"));
                Assert.True(Assert.IsType<bool>(Property(generated, "Dirty")));
                var editor = Assert.IsAssignableFrom<TextEditor>(Property(generated, "Editor"));
                Assert.Equal(rows, editor.LineCount);
                Assert.StartsWith(prefix + "1\n", editor.Text);
                Assert.EndsWith(prefix + "100000", editor.Text);
                Assert.Equal("исходный текст", Assert.IsAssignableFrom<TextEditor>(Property(original, "Editor")).Text);
                inputs.Single(box => box.AcceptsReturn).Text = "";
                inputs.Single(box => Equals(box.PlaceholderText, "Количество строк")).Text = "2147483649";
                generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => generate.IsEnabled);
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), box => box.Text?.Contains("не помещается") == true);
                Assert.Equal(tabCount + 1, Tabs(window).Count());
                Assert.Same(expectedActive, ActiveTab(window));
            }
            finally { dialog.Close(); }
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task GeneratorValidationFollowsLanguageChanges() => HeadlessTests.RunAsync(async _ =>
    {
        var originalLanguage = Ui.Language;
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGenerator");
            var dialog = Assert.Single(window.OwnedWindows);
            try
            {
                dialog.UpdateLayout();
                var controls = dialog.GetVisualDescendants().ToArray();
                controls.OfType<TextBox>().Single(box => Equals(box.PlaceholderText, "Количество строк")).Text = "0";
                controls.OfType<Button>().Single(button => Equals(button.Content, "В новую вкладку"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var status = controls.OfType<TextBlock>().Single(box => box.Text?.StartsWith("Укажите количество строк") == true);
                var hints = controls.OfType<TextBlock>().Single(box => box.Text == "Вставить в шаблон");
                Invoke(window, "ApplyLanguage", "en");
                Assert.Equal("Insert into template", hints.Text);
                Assert.Equal("Enter a positive line count.", status.Text);
                Invoke(window, "ApplyLanguage", "ru");
                Assert.Equal("Вставить в шаблон", hints.Text);
                Assert.Equal("Укажите количество строк больше нуля.", status.Text);
            }
            finally { dialog.Close(); }
        }
        finally
        {
            Ui.Initialize(originalLanguage);
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ClosingOwnerCancelsGenerationBeforeTheToolCloses() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGenerator");
            var tool = Assert.Single(window.OwnedWindows);
            tool.UpdateLayout();
            tool.GetVisualDescendants().OfType<TextBox>().Single(box => box.AcceptsReturn).Text = "{guid}";
            tool.GetVisualDescendants().OfType<TextBox>().Single(box => Equals(box.PlaceholderText, "Количество строк")).Text = "500000";
            var generate = tool.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "В новую вкладку"));
            var cancel = tool.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Отменить"));
            Assert.False(cancel.IsEffectivelyVisible);
            generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(generate.IsEnabled);
            Assert.True(cancel.IsEffectivelyVisible);

            await CloseAsync(window);
            Assert.False(tool.IsVisible);
            Assert.Empty(Tabs(window));
        }
        finally { if (window.IsVisible) await CloseAsync(window); }
    });

    [Theory]
    [InlineData("", 2_147_483_649L)]
    [InlineData("{guid}", 40_000_000)]
    [InlineData("{rand_string_9223372036854775807}", 1)]
    [InlineData("{int_from_-99999999}", 150_000_000)]
    public async Task ImpossibleTextIsRejectedBeforeWriting(string template, long rows)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var generator = new LineGenerator(template, rows);
        await Assert.ThrowsAsync<InvalidDataException>(() => generator.GenerateTextAsync(null, timeout.Token));
    }

    [Fact]
    public Task FailedEditorAttachmentPreservesTheActiveDocument() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "NewTab", "исходный текст");
            var original = ActiveTab(window);
            var count = Tabs(window).Count();
            var group = (TabControl)Property(Property(original, "Group")!, "Tabs")!;
            var items = group.Items.Count;
            void FailDuringAttachment(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.NewItems?[0] is TabItem item)
                    item.PropertyChanged += (_, change) =>
                    {
                        if (change.Property == ContentControl.ContentProperty && item.Content is Grid) throw new OutOfMemoryException();
                    };
            }
            group.Items.CollectionChanged += FailDuringAttachment;
            try
            {
                var error = Assert.Throws<TargetInvocationException>(() => Invoke(window, "NewTab", "результат"));
                Assert.IsType<OutOfMemoryException>(error.InnerException);
            }
            finally { group.Items.CollectionChanged -= FailDuringAttachment; }
            Assert.Equal(count, Tabs(window).Count());
            Assert.Equal(items, group.Items.Count);
            Assert.Same(original, ActiveTab(window));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ManualDraftLogModeKeepsEditsAcrossCloseAndReturnToEditor() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            Invoke(window, "ShowGroups");
            const string row = "draft row\n";
            var original = string.Concat(Enumerable.Repeat(row, 51_000));
            Invoke(window, "NewTab", original);
            var tab = ActiveTab(window);
            var item = Assert.IsType<TabItem>(Property(tab, "Item"));
            var toggle = HeadlessTests.TabCommands(item).Items.OfType<MenuItem>().Single(menu => Equals(menu.Header, "Режим лога"));
            toggle.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => Property(tab, "Loading") is false && Property(tab, "Log") is LogView);
            var log = Assert.IsType<LogView>(Property(tab, "Log"));
            await log.InitialPageLoad;
            Assert.True(log.IsReadOnly);
            await (Task)typeof(LogView).GetMethod("TogglePageEditAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(log, null)!;
            var page = log.GetVisualDescendants().OfType<TextEditor>().Single();
            var suffix = original[page.Text.Length..];
            page.SelectAll();
            page.TextArea.PerformTextInput("новая строка");
            var bulk = string.Concat(Enumerable.Repeat("ж\n", 115_000));
            await window.Clipboard!.SetTextAsync(bulk);
            page.CaretOffset = page.Document.TextLength;
            page.TextArea.Focus();
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            window.KeyRelease(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => page.LineCount == 115_001);
            page.SelectAll();
            page.Document.Remove(0, page.Document.TextLength);
            window.KeyTextInput("после очистки");
            Assert.Equal("после очистки", page.Text);
            page.Document.Remove(0, page.Document.TextLength);
            Assert.True(log.HasPendingEdit);
            await (Task)Invoke(window, "CloseTabAsync", tab)!;
            Assert.DoesNotContain(tab, Tabs(window));
            await (Task)Invoke(window, "RestoreLastClosedAsync")!;
            var restored = ActiveTab(window);
            Assert.True(Assert.IsType<LogView>(Property(restored, "Log")).IsReadOnly);
            await (Task)Invoke(window, "ToggleLogModeAsync", restored)!;
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(restored, "Editor"));
            Assert.Equal(suffix, editor.Text);
            editor.TextArea.PerformTextInput("после");
            Assert.Contains("после", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    private static async Task<MainWindow> OpenWorkspaceAsync()
    {
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }

    private static IEnumerable<object> Tabs(MainWindow window) =>
        ((System.Collections.IDictionary)Field(window, "_tabs")!).Values.Cast<object>();
    private static object ActiveTab(MainWindow window) => typeof(MainWindow)
        .GetProperty("ActiveTab", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
    private static object? Field(MainWindow window, string name) => typeof(MainWindow)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
    private static object? Property(object target, string name) => target.GetType()
        .GetProperty(name, BindingFlags.Instance | BindingFlags.Public)!.GetValue(target);
    private static object? Invoke(MainWindow window, string name, params object?[] args) => typeof(MainWindow)
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);
}
