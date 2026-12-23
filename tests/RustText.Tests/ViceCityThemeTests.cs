using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ViceCityThemeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task ExistingWindowRepaintsViceCityAndRestoresFocus() => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow([]) { Width = 1080, Height = 700 };
        Window? dialog = null;
        window.Show();
        await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
        try
        {
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(window,
                ["Русский текст для выделения\nВторая строка документа"]);
            var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
            var editor = (TextEditor)tab.GetType().GetProperty("Editor")!.GetValue(tab)!;
            var document = editor.Document;
            editor.Select(0, 7);
            var selectedText = editor.SelectedText;
            var dragArea = window.FindControl<Border>("TitleDragArea")!;
            var palm = window.FindControl<Avalonia.Controls.Shapes.Path>("TitlePalm")!;
            var button = new Button { Content = "Отключить проверку", Margin = new Thickness(16) };
            dialog = MainWindow.Dialog("Проверка темы", button);
            dialog.Show(window);

            await HeadlessTests.WaitForAsync(() => dragArea.Bounds.Width > 100
                && editor.TextArea.TextView.VisualLinesValid && button.Bounds.Width > 0);
            var focusPixels = HeaderPixels(window, dragArea);
            var focusCaret = Assert.IsAssignableFrom<ISolidColorBrush>(editor.TextArea.CaretBrush).Color;
            var focusButton = ButtonColors(button);
            Assert.Equal(focusPixels.Left, focusPixels.Right);
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(palm.Fill).Color.A);

            FocusTheme.Apply(AppTheme.ViceCity);
            await HeadlessTests.WaitForAsync(() =>
            {
                var pixels = HeaderPixels(window, dragArea);
                return pixels.Left != pixels.Right && pixels != focusPixels;
            });

            Assert.False(palm.IsHitTestVisible);
            Assert.NotEqual(0, Assert.IsAssignableFrom<ISolidColorBrush>(palm.Fill).Color.A);
            Assert.Same(FocusTheme.EditorCaret, editor.TextArea.CaretBrush);
            Assert.NotEqual(focusCaret, Assert.IsAssignableFrom<ISolidColorBrush>(editor.TextArea.CaretBrush).Color);
            var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(editor.TextArea.SelectionForeground).Color;
            var background = Assert.IsAssignableFrom<ISolidColorBrush>(editor.TextArea.SelectionBrush).Color;
            Assert.True(Contrast(foreground, background) >= 4.5, "Selected text must remain readable in Vice City.");
            Assert.Same(document, editor.Document);
            Assert.Equal(selectedText, editor.SelectedText);
            var viceButton = ButtonColors(button);
            Assert.NotEqual(focusButton.Background, viceButton.Background);
            Assert.NotEqual(focusButton.Foreground, viceButton.Foreground);
            Assert.Equal(focusButton.Border, viceButton.Border);
            Assert.Equal(0, viceButton.Border.A);

            FocusTheme.Apply(AppTheme.Focus);
            await HeadlessTests.WaitForAsync(() => HeaderPixels(window, dragArea) == focusPixels);
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(palm.Fill).Color.A);
            Assert.Equal(focusCaret, Assert.IsAssignableFrom<ISolidColorBrush>(editor.TextArea.CaretBrush).Color);
            Assert.Equal(selectedText, editor.SelectedText);
            Assert.Equal(focusButton, ButtonColors(button));
        }
        finally
        {
            dialog?.Close();
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
        }
    });

    [Fact]
    public Task EditorDrawsTheThickCaretAndOutlinedSelectionWithAndWithoutFocus() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "caret.txt");
            await File.WriteAllTextAsync(path, "Строка      для проверки\nСтрока    два");
            var window = new MainWindow([path]) { Width = 1080, Height = 700 };
            window.Show();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            try
            {
                var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
                var editor = (TextEditor)tab.GetType().GetProperty("Editor")!.GetValue(tab)!;
                var area = editor.TextArea;
                var view = area.TextView;
                window.UpdateLayout();
                await HeadlessTests.WaitForAsync(() => view.VisualLinesValid);
                area.Focus();
                Assert.True(area.IsKeyboardFocusWithin);

                foreach (var theme in Enum.GetValues<AppTheme>())
                {
                    FocusTheme.Apply(theme);
                    editor.Select(0, 0);
                    editor.CaretOffset = editor.Text.Length;
                    Assert.True(Contrast(FocusTheme.EditorCaret.Color, FocusTheme.Editor.Color) >= 3);
                    AssertCaretPixels(window, editor);

                    editor.Select(0, 12);
                    Assert.Same(FocusTheme.EditorSelection, area.SelectionBrush);
                    Assert.Same(FocusTheme.EditorSelectionOutline, area.SelectionBorder);
                    Assert.Equal(3, area.SelectionCornerRadius);
                    Assert.True(Contrast(FocusTheme.Text.Color, FocusTheme.EditorSelection.Color) >= 4.5);
                    AssertSelectionPixels(window, editor, line: 1, column: 10);
                }

                editor.Select(0, editor.Document.GetOffset(2, 11));
                AssertSelectionPixels(window, editor, line: 2, column: 9);
                var selectedText = editor.SelectedText;
                window.FindControl<Button>("CaptionMinimize")!.Focus();
                Assert.False(area.IsKeyboardFocusWithin);
                AssertCaretPixels(window, editor, visible: false);
                Assert.Same(FocusTheme.InactiveEditorSelection, area.SelectionBrush);
                Assert.Same(FocusTheme.InactiveEditorSelectionOutline, area.SelectionBorder);
                Assert.True(Contrast(FocusTheme.Text.Color, FocusTheme.InactiveEditorSelection.Color) >= 4.5);
                Assert.Equal(selectedText, editor.SelectedText);
                AssertSelectionPixels(window, editor, line: 2, column: 9);
            }
            finally
            {
                FocusTheme.Apply(AppTheme.Focus);
                window.Close();
                await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
            }
        });

    [Fact]
    public Task SelectionAndCurrentMatchKeepSyntaxContrastInEveryTheme() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { WordWrap = true, FontSize = 12 });
        var path = Path.Combine(profile, "probe.ps1");
        await File.WriteAllTextAsync(path, "# needle\nWrite-Output needle");
        var window = new MainWindow([path]) { Width = 900, Height = 500 };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_restoreFinished"));
            var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
            var editor = (TextEditor)tab.GetType().GetProperty("Editor")!.GetValue(tab)!;
            var area = editor.TextArea;
            var view = area.TextView;
            window.Activate();
            area.Focus();
            await HeadlessTests.WaitForAsync(() => view.VisualLinesValid && view.VisualLines.Count > 0);
            var searchInput = (TextBox)typeof(MainWindow).GetField("_searchInput", Private)!.GetValue(window)!;
            Color ColorAt(int offset)
            {
                var element = view.VisualLines[0].Elements.Single(e => e.RelativeTextOffset <= offset
                    && offset < e.RelativeTextOffset + e.DocumentLength);
                return BrushColor(element.TextRunProperties.ForegroundBrush);
            }
            foreach (var theme in Enum.GetValues<AppTheme>())
            {
                FocusTheme.Apply(theme);
                window.UpdateLayout();
                view.EnsureVisualLines();
                await HeadlessTests.WaitForAsync(() => ColorAt(2) == FocusTheme.Muted.Color);

                editor.Select(2, 6);
                window.UpdateLayout();
                view.EnsureVisualLines();
                Assert.Equal("needle", editor.SelectedText);
                var selected = ColorAt(2);
                Assert.Equal(FocusTheme.Muted.Color, selected);
                Assert.True(Contrast(selected, BrushColor(area.SelectionBrush)) >= 4.5,
                    $"Selected syntax must stay readable in {theme}.");

                area.Focus();
                window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
                searchInput.Text = "needle";
                await HeadlessTests.WaitForAsync(() => editor.SelectedText == "needle" && area.Classes.Contains("search-current"));
                window.UpdateLayout();
                view.EnsureVisualLines();
                var current = ColorAt(2);
                Assert.Equal(FocusTheme.Muted.Color, current);
                Assert.True(Contrast(current, BrushColor(area.SelectionBrush)) >= 4.5,
                    $"Current search match must stay readable in {theme}.");
                typeof(MainWindow).GetMethod("CloseSearchPanel", Private)!.Invoke(window, null);
            }
        }
        finally
        {
            FocusTheme.Apply(AppTheme.Focus);
            window.Close();
            await HeadlessTests.WaitForAsync(() => Field<bool>(window, "_closed"));
        }

        static Color BrushColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
    });

    [Fact]
    public Task ThemeSyntaxColorsKeepContrastOnSelectionAndCurrentMatch() => HeadlessTests.RunAsync(_ =>
    {
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            FocusTheme.Apply(theme);
            var foregrounds = new[]
            {
                FocusTheme.Text, FocusTheme.Muted, FocusTheme.JsonKey, FocusTheme.JsonString,
                FocusTheme.JsonNumber, FocusTheme.JsonLiteral, FocusTheme.Link, FocusTheme.Success,
                FocusTheme.Warning, FocusTheme.Danger, FocusTheme.Accent
            };
            var backgrounds = new[] { FocusTheme.EditorSelection, FocusTheme.InactiveEditorSelection, FocusTheme.CurrentMatch };
            foreach (var foreground in foregrounds)
                foreach (var background in backgrounds)
                    Assert.True(Contrast(foreground.Color, background.Color) >= 4.5,
                        $"{theme}: {foreground.Color} on {background.Color}");
        }
        FocusTheme.Apply(AppTheme.Focus);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(true, 1.25, false)]
    [InlineData(false, 1.25, false)]
    [InlineData(true, 1.75, true)]
    [InlineData(false, 1.5, true)]
    public Task SelectionFillContinuesAcrossAdjacentRows(bool wrap, double scaling, bool backward) => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor
        {
            Text = wrap ? "first line\r\n" + string.Concat(Enumerable.Repeat("before   deliberately-long-word ", 8)) + "\r\nlast line"
                : "left                 right\r\nleft                 right",
            WordWrap = wrap,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 16,
            Background = FocusTheme.Editor
        };
        var window = new Window { Content = editor, Width = 300, Height = 500 };
        window.SetRenderScaling(scaling);
        window.Show();
        try
        {
            var area = editor.TextArea;
            area.Focus();
            area.Selection = backward ? Selection.Create(area, editor.Document.TextLength, 0)
                : Selection.Create(area, 0, editor.Document.TextLength);
            window.UpdateLayout();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var view = area.TextView;
            var line = view.VisualLines[1];
            // Sample the wrap padding or the spaces between words, away from the outer outline.
            var x = wrap ? view.Bounds.Width - 10 : view.GetVisualPosition(new TextViewPosition(1, 10), VisualYPosition.LineTop).X;
            var y = wrap ? line.GetTextLineVisualYPosition(line.TextLines[1], VisualYPosition.LineTop) : line.VisualTop;
            var origin = view.TranslatePoint(default, window)!.Value - view.ScrollOffset;
            var column = (int)Math.Round((origin.X + x) * scaling);
            var seam = (int)Math.Round((origin.Y + y) * scaling);
            var fill = Assert.IsAssignableFrom<ISolidColorBrush>(area.SelectionBrush).Color;
            const int rows = 5, stride = 4;
            var buffer = Marshal.AllocHGlobal(rows * stride);
            try
            {
                frame.CopyPixels(new PixelRect(column, seam - 2, 1, rows), buffer, rows * stride, stride);
                for (var row = 0; row < rows; row++)
                    Assert.True(PixelMatches(buffer, row * stride, fill), $"Selection fill breaks at row {seam - 2 + row}.");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(0, 19, 1)]
    [InlineData(1, 5, 2)]
    public Task BidirectionalSelectionKeepsVisualGaps(int start, int length, int expectedFigures) => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = "abc אבג 123 דהו xyz", FontSize = 18 };
        var window = new Window { Content = editor, Width = 480, Height = 180 };
        window.Show();
        try
        {
            var area = editor.TextArea;
            var view = area.TextView;
            await HeadlessTests.WaitForAsync(() => view.Layers.OfType<EditorSelection>().Any());
            editor.Select(start, length);
            window.UpdateLayout();
            view.EnsureVisualLines();
            var layer = Assert.Single(view.Layers.OfType<EditorSelection>());
            var geometry = Assert.IsType<PathGeometry>(typeof(EditorSelection).GetMethod("CreateGeometry", Private)!.Invoke(layer, null));
            Assert.Equal(expectedFigures, geometry.Figures!.Count);
            var rects = BackgroundGeometryBuilder.GetRectsForSegment(view, Assert.Single(area.Selection.Segments))
                .OrderBy(rect => rect.Left).ToArray();
            foreach (var rect in rects)
                Assert.True(geometry.FillContains(rect.Center));
            for (var index = 1; index < rects.Length; index++)
            {
                var left = rects[index - 1].Right;
                var right = rects[index].Left;
                if (right - left > 1)
                    Assert.False(geometry.FillContains(new Point((left + right) / 2, rects[index].Center.Y)));
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(1, 48)]
    [InlineData(1.25, 16)]
    [InlineData(1.75, 16)]
    public Task BidiFragmentsMeetTheSelectedRowBelowWithoutInternalBorders(double scale, int spaces) => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = "abc אבג 123 דהו xyz\n" + new string(' ', spaces), FontSize = 18 };
        var window = new Window { Content = editor, Width = 600, Height = 180 };
        window.SetRenderScaling(scale);
        window.Show();
        try
        {
            var area = editor.TextArea;
            var view = area.TextView;
            await HeadlessTests.WaitForAsync(() => view.Layers.OfType<EditorSelection>().Any());
            editor.Select(5, editor.Document.TextLength - 5);
            window.UpdateLayout();
            view.EnsureVisualLines();
            var rects = BackgroundGeometryBuilder.GetRectsForSegment(view, Assert.Single(area.Selection.Segments)).ToArray();
            var layer = Assert.Single(view.Layers.OfType<EditorSelection>());
            var geometry = Assert.IsAssignableFrom<Geometry>(typeof(EditorSelection).GetMethod("CreateGeometry", Private)!.Invoke(layer, null));
            var lower = rects[^1];
            var upper = rects.Where(r => r.Top == rects[0].Top).ToArray();
            if (spaces == 16) Assert.True(lower.Right < upper[^1].Left);
            foreach (var rect in upper)
            {
                var middleOfSeam = new Point(rect.Center.X, rect.Bottom);
                if (rect.Center.X + 2 < lower.Right)
                {
                    Assert.True(geometry.FillContains(middleOfSeam));
                    Assert.False(geometry.StrokeContains(area.SelectionBorder, middleOfSeam));
                }
                else if (rect.Left > lower.Right)
                {
                    Assert.False(geometry.FillContains(middleOfSeam + new Vector(0, 3)));
                    Assert.True(geometry.StrokeContains(new Pen(Brushes.Black, 2), middleOfSeam));
                }
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RectangularSelectionIncludesVirtualColumnsOnAnEmptyRow() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = "abcdefghij\n\nabcdefghij", FontFamily = new FontFamily("Consolas, monospace") };
        var window = new Window { Content = editor, Width = 420, Height = 200 };
        window.SetRenderScaling(1.5);
        window.Show();
        try
        {
            var area = editor.TextArea;
            var view = area.TextView;
            await HeadlessTests.WaitForAsync(() => view.Layers.OfType<EditorSelection>().Any());
            area.Selection = new RectangleSelection(area, new TextViewPosition(1, 3), new TextViewPosition(3, 8));
            window.UpdateLayout();
            view.EnsureVisualLines();
            var layer = Assert.Single(view.Layers.OfType<EditorSelection>());
            var geometry = Assert.IsAssignableFrom<Geometry>(typeof(EditorSelection)
                .GetMethod("CreateGeometry", Private)!.Invoke(layer, null));
            var middleY = view.GetVisualPosition(new TextViewPosition(2, 1), VisualYPosition.LineMiddle).Y;
            double X(int column) => view.GetVisualPosition(new TextViewPosition(1, column), VisualYPosition.LineMiddle).X;
            Assert.True(geometry.FillContains(new Point(X(5), middleY)));
            Assert.False(geometry.FillContains(new Point(X(1), middleY)));
            Assert.False(geometry.FillContains(new Point(X(10), middleY)));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CollapsedSecondaryCaretsHaveNoSelectionFill() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = "0123456789 abcdef" };
        var window = new Window { Content = editor, Width = 480, Height = 160 };
        window.Show();
        try
        {
            var area = editor.TextArea;
            var view = area.TextView;
            await HeadlessTests.WaitForAsync(() => view.Layers.OfType<EditorSelection>().Any());
            using var multi = new MultiCaretEditing(area, _ => true, _ => { });
            multi.SelectMatches([new(1, 1), new(8, 8)]);
            window.UpdateLayout();
            view.EnsureVisualLines();
            var layer = Assert.Single(view.Layers.OfType<EditorSelection>());
            var createGeometry = typeof(EditorSelection).GetMethod("CreateGeometry", Private)!;
            Assert.Equal(2, MultiCaretEditing.Count(area));
            Assert.Null(createGeometry.Invoke(layer, null));

            multi.SelectMatches([new(1, 1), new(8, 10)]);
            view.EnsureVisualLines();
            var mixed = Assert.IsAssignableFrom<Geometry>(createGeometry.Invoke(layer, null));
            editor.Select(8, 2);
            view.EnsureVisualLines();
            var selected = Assert.IsAssignableFrom<Geometry>(createGeometry.Invoke(layer, null));
            Assert.Equal(selected.Bounds, mixed.Bounds);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SingleRowSelectionKeepsItsOuterBorderAtFractionalScale() => HeadlessTests.RunAsync(async _ =>
    {
        var editor = new TextEditor { Text = "one selected line" };
        var window = new Window { Content = editor, Width = 400, Height = 180 };
        window.SetRenderScaling(1.25);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => editor.TextArea.TextView.Layers.OfType<EditorSelection>().Any());
            editor.TextArea.SelectionBorder = new Pen(Brushes.Black, 1);
            editor.Select(1, 7);
            window.UpdateLayout();
            var area = editor.TextArea;
            var view = area.TextView;
            view.EnsureVisualLines();
            var reference = new BackgroundGeometryBuilder
            {
                AlignToWholePixels = true, BorderThickness = area.SelectionBorder!.Thickness,
                CornerRadius = area.SelectionCornerRadius
            };
            reference.AddSegment(view, Assert.Single(area.Selection.Segments));
            var layer = Assert.Single(view.Layers.OfType<EditorSelection>());
            var geometry = (Geometry)typeof(EditorSelection).GetMethod("CreateGeometry", Private)!.Invoke(layer, null)!;
            Assert.Equal(reference.CreateGeometry()!.Bounds.Bottom, geometry.Bounds.Bottom, 6);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RoutedTypingMovesThePaintedCaretButPasteSnaps() => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = "start", Background = FocusTheme.Editor };
        var area = editor.TextArea;
        var clock = new ManualClock();
        EditorCaret.Attach(area, clock);
        var layer = Assert.Single(area.TextView.Layers.OfType<EditorCaret>());
        var window = new Window { Content = editor, Width = 640, Height = 400 };
        window.Show();
        try
        {
            area.Focus();
            editor.CaretOffset = editor.Text.Length;
            AssertCaretPixels(window, editor);
            var start = area.Caret.CalculateCaretRectangle().Translate(-area.TextView.ScrollOffset);

            window.KeyTextInput("   ");
            Assert.Equal("start   ", editor.Text);
            Assert.Equal(8, editor.CaretOffset);
            AssertCaretPixels(window, editor, visible: layer.MotionEnabled, position: start);
            AssertCaretPixels(window, editor, visible: !layer.MotionEnabled);

            clock.Ticks += TimeSpan.FromMilliseconds(100).Ticks;
            layer.InvalidateVisual();
            AssertCaretPixels(window, editor);

            // The page editor's clipboard path calls this overload, not the routed input event.
            area.PerformTextInput("  ");
            Assert.Equal(10, editor.CaretOffset);
            AssertCaretPixels(window, editor);

            area.OverstrikeMode = true;
            AssertCaretPixels(window, editor, visible: false);
            area.OverstrikeMode = false;
            AssertCaretPixels(window, editor);

            var smooth = layer.MotionEnabled;
            window.SetValue(EditorCaret.SmoothProperty, false);
            Assert.False(layer.MotionEnabled);
            window.KeyTextInput("x");
            AssertCaretPixels(window, editor);
            window.SetValue(EditorCaret.SmoothProperty, true);
            Assert.Equal(smooth, layer.MotionEnabled);

            var timeout = Field<double>(layer, "_blinkTimeout");
            if (double.IsFinite(timeout))
            {
                clock.Ticks += TimeSpan.FromMilliseconds(timeout + 1).Ticks;
                layer.InvalidateVisual();
                AssertCaretPixels(window, editor);
                Assert.False(Field<Avalonia.Threading.DispatcherTimer?>(layer, "_timer")?.IsEnabled == true);
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    private sealed class ManualClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public Task RemovingFocusedEditorReleasesItsCursorAndDocument() => HeadlessTests.RunAsync(async _ =>
    {
        var window = new Window { Width = 640, Height = 400 };
        window.Show();
        try
        {
            var (layer, document) = OpenAndRemove(window);
            await HeadlessTests.WaitForAsync(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return !layer.IsAlive && !document.IsAlive;
            });
        }
        finally { window.Close(); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference, WeakReference) OpenAndRemove(Window window)
        {
            var editor = new TextEditor { Text = new string('a', 100_000) };
            EditorCaret.Attach(editor.TextArea);
            window.Content = editor;
            editor.TextArea.Focus();
            using var frame = window.CaptureRenderedFrame();
            var refs = (new WeakReference(Assert.Single(editor.TextArea.TextView.Layers.OfType<EditorCaret>())),
                new WeakReference(editor.Document));
            window.Content = new Button();
            using var next = window.CaptureRenderedFrame();
            return refs;
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NavigationBeforePaintAndColumnTypingSnap(bool column) => HeadlessTests.RunAsync(_ =>
    {
        var editor = new TextEditor { Text = "abc\nabc\nabc", Background = FocusTheme.Editor };
        var area = editor.TextArea;
        var clock = new ManualClock();
        EditorCaret.Attach(area, clock);
        var window = new Window { Content = editor, Width = 640, Height = 400 };
        window.Show();
        try
        {
            area.Focus();
            editor.CaretOffset = column ? 9 : 2;
            if (column)
                area.Selection = new RectangleSelection(area, new TextViewPosition(1, 2), new TextViewPosition(3, 2));
            AssertCaretPixels(window, editor);
            if (!column) editor.CaretOffset = 0;
            // Deliver navigation and input before another frame can paint the new position.
            area.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "x" });
            Assert.Equal(column ? "axbc\naxbc\naxbc" : "xabc\nabc\nabc", editor.Text);
            AssertCaretPixels(window, editor);
            if (column)
            {
                var layer = Assert.Single(area.TextView.Layers.OfType<EditorCaret>());
                clock.Ticks += TimeSpan.FromMilliseconds(Field<double>(layer, "_blinkInterval")).Ticks;
                layer.InvalidateVisual();
                AssertCaretPixels(window, editor);
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    private static void AssertCaretPixels(Window window, TextEditor editor, bool visible = true, Rect? position = null)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var area = editor.TextArea;
        var view = area.TextView;
        var caret = position ?? area.Caret.CalculateCaretRectangle().Translate(-view.ScrollOffset);
        var origin = view.TranslatePoint(default, window)!.Value;
        var scale = window.RenderScaling;
        var x = (int)Math.Round(origin.X * scale) + (int)Math.Round(caret.X * scale);
        var y = (int)Math.Round((origin.Y + caret.Y + caret.Height / 2) * scale);
        var buffer = Marshal.AllocHGlobal(8);
        try
        {
            frame.CopyPixels(new PixelRect(x, y, 2, 1), buffer, 8, 8);
            for (var offset = 0; offset < 8; offset += 4)
            {
                Assert.Equal(visible, PixelMatches(buffer, offset, FocusTheme.EditorCaret.Color));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void AssertSelectionPixels(MainWindow window, TextEditor editor, int line, int column)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var area = editor.TextArea;
        var view = area.TextView;
        var origin = view.TranslatePoint(default, window)!.Value - view.ScrollOffset;
        var position = new TextViewPosition(line, column);
        var top = view.GetVisualPosition(position, VisualYPosition.LineTop) + origin;
        var bottom = view.GetVisualPosition(position, VisualYPosition.LineBottom) + origin;
        var scale = window.RenderScaling;
        var x = (int)Math.Round(top.X * scale);
        var y = (int)Math.Floor(top.Y * scale);
        var rows = (int)Math.Ceiling(bottom.Y * scale) - y;
        const int stride = 4;
        var buffer = Marshal.AllocHGlobal(rows * stride);
        try
        {
            frame.CopyPixels(new PixelRect(x, y, 1, rows), buffer, rows * stride, stride);
            var outline = Assert.IsAssignableFrom<ISolidColorBrush>(area.SelectionBorder.Brush).Color;
            var fill = Assert.IsAssignableFrom<ISolidColorBrush>(area.SelectionBrush).Color;
            var offsets = Enumerable.Range(0, rows).Select(row => row * stride);
            Assert.Contains(offsets, offset => PixelMatches(buffer, offset, outline));
            Assert.Contains(offsets, offset => PixelMatches(buffer, offset, fill));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Headless framebuffers may use BGRA or RGBA.
    private static bool PixelMatches(nint buffer, int offset, Color color)
    {
        var first = Marshal.ReadByte(buffer, offset);
        var green = Marshal.ReadByte(buffer, offset + 1);
        var third = Marshal.ReadByte(buffer, offset + 2);
        return green == color.G && ((first == color.R && third == color.B) || (first == color.B && third == color.R));
    }

    private static (Color Background, Color Foreground, Color Border) ButtonColors(Button button) =>
        (Assert.IsAssignableFrom<ISolidColorBrush>(button.Background).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(button.Foreground).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(button.BorderBrush).Color);

    private static (int Left, int Right) HeaderPixels(MainWindow window, Border dragArea)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var origin = dragArea.TranslatePoint(default, window)!.Value;
        var y = (int)((origin.Y + 3) * window.RenderScaling);
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            // Compare raw pixels so the assertion works with RGBA and BGRA framebuffers.
            int Read(double x)
            {
                var position = (int)((origin.X + x) * window.RenderScaling);
                frame.CopyPixels(new PixelRect(position, y, 1, 1), buffer, 4, 4);
                return Marshal.ReadInt32(buffer);
            }
            return (Read(8), Read(dragArea.Bounds.Width - 12));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static double Contrast(Color first, Color second)
    {
        static double Channel(byte value)
        {
            var channel = value / 255d;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color) =>
            0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;
}
