using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(Key.Enter, PhysicalKey.Enter, false)]
    [InlineData(Key.Enter, PhysicalKey.Enter, true)]
    [InlineData(Key.Space, PhysicalKey.Space, false)]
    public Task MarkdownSourceKeyboardFocus(Key key, PhysicalKey physical, bool search) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "note.md");
        await File.WriteAllTextAsync(path, "# Title");
        var window = await StartAsync(path);
        try
        {
            var tab = Tab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            var mode = Read<Button>(tab, "MarkdownButton");
            await HeadlessTests.WaitForAsync(() => window.IsActive && editor.Text == "# Title");
            await CallAsync(window, "ToggleMarkdownAsync", tab);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(Read<Control>(tab, "MarkdownPreview").IsKeyboardFocusWithin);

            // Release outside the button to give it keyboard focus without switching modes.
            Point Center() => mode.TranslatePoint(new Point(mode.Bounds.Width / 2, mode.Bounds.Height / 2), window)!.Value;
            await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center()) is Visual hit
                && (hit == mode || mode.IsVisualAncestorOf(hit)));
            window.MouseMove(Center());
            window.MouseDown(Center(), MouseButton.Left);
            window.MouseMove(new Point(5, 5), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(5, 5), MouseButton.Left);
            Assert.False(editor.IsVisible);
            Assert.Same(mode, window.FocusManager!.GetFocusedElement());

            window.KeyPress(key, RawInputModifiers.None, physical, null);
            Assert.Equal(key == Key.Enter, editor.IsVisible);
            if (search)
            {
                // Headless KeyPress would drain the pending Loaded work first.
                var target = Assert.IsAssignableFrom<InputElement>(window.FocusManager.GetFocusedElement());
                var find = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, PhysicalKey = PhysicalKey.F, KeyModifiers = KeyModifiers.Control
                };
                target.RaiseEvent(find);
                Assert.True(find.Handled);
            }
            window.KeyRelease(key, RawInputModifiers.None, physical, null);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            Assert.True(editor.IsEffectivelyVisible);
            var focused = window.FocusManager.GetFocusedElement();
            window.KeyTextInput("Z");
            if (search)
            {
                Assert.Equal("Z", Assert.IsType<TextBox>(focused).Text);
                Assert.Equal("# Title", editor.Text);
                return;
            }
            var text = editor.Text;
            Press(window, Key.S, PhysicalKey.S);
            await HeadlessTests.WaitForAsync(() => !Read<bool>(tab, "Dirty") && !Read<bool>(tab, "Saving"));
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.True(ReferenceEquals(editor.TextArea, focused),
                $"Focus={focused}, MarkdownMode={ReferenceEquals(mode, focused)}, text={text}, bytes={Convert.ToHexString(bytes)}");
            Assert.Equal("Z# Title", text);
            Assert.Equal("Z# Title"u8.ToArray(), bytes);
        }
        finally { await CloseAsync(window); }
    });
}
