using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HeadlessCollection
{
    public const string Name = "Avalonia headless";
}

public static class HeadlessTests
{
    internal static void AssertCaretPixels(Window window, TextEditor editor, bool visible = true, Rect? position = null)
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

    // Headless framebuffers may use BGRA or RGBA.
    internal static bool PixelMatches(nint buffer, int offset, Color color)
    {
        var first = Marshal.ReadByte(buffer, offset);
        var green = Marshal.ReadByte(buffer, offset + 1);
        var third = Marshal.ReadByte(buffer, offset + 2);
        return green == color.G && ((first == color.R && third == color.B) || (first == color.B && third == color.R));
    }

    internal static ContextMenu TabCommands(TabItem item)
    {
        item.RaiseEvent(new ContextRequestedEventArgs());
        var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
        Assert.True(menu.IsOpen);
        menu.Close();
        return menu;
    }

    internal static int[] FindColorRows(Control control, int x, Color color)
    {
        var size = new PixelSize((int)control.Bounds.Width, (int)control.Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size);
        using var pixels = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frame = pixels.Lock();
        bitmap.Render(control);
        bitmap.CopyPixels(frame);
        var packed = color.B | color.G << 8 | color.R << 16 | color.A << 24;
        return Enumerable.Range(0, size.Height).Where(y =>
            Marshal.ReadInt32(frame.Address + y * frame.RowBytes + x * 4) == packed).ToArray();
    }

    public static async Task RunAsync(Func<string, Task> action)
    {
        using var folder = new TempDirectory();
        var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessAppBuilder));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            await session.Dispatch(async () =>
            {
                // Avalonia caches these decorations globally, but each headless session owns a new UI thread.
                TextDecorations.Underline[0] = new TextDecoration { Location = TextDecorationLocation.Underline };
                TextDecorations.Strikethrough[0] = new TextDecoration { Location = TextDecorationLocation.Strikethrough };
                const string variable = "RUSTTEXT_PROFILE_DIR";
                var previous = Environment.GetEnvironmentVariable(variable);
                Environment.SetEnvironmentVariable(variable, folder.Path);
                try
                {
                    await action(folder.Path);
                    return true;
                }
                finally
                {
                    Environment.SetEnvironmentVariable(variable, previous);
                }
            }, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            // Dispose waits for the dispatcher thread to finish. Dispatch
            // may complete on that thread, so give teardown a different one.
            await Task.Run(session.Dispose).ConfigureAwait(false);
        }
    }

    public static async Task WaitForAsync(Func<bool> condition, TimeSpan? waitTimeout = null)
    {
        using var timeout = new CancellationTokenSource(waitTimeout ?? TimeSpan.FromSeconds(8));
        while (!condition())
        {
            await Task.Delay(15, timeout.Token);
        }
    }

    internal static async Task<Point> VisibleTabHeaderPointAsync(Window window, TabItem tab)
    {
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        tab.BringIntoView();
        window.UpdateLayout();
        Point HeaderPoint() => tab.TranslatePoint(new Point(tab.Bounds.Width / 2, 7), window)!.Value;
        await WaitForAsync(() => window.InputHitTest(HeaderPoint()) is Visual hit
            && (hit == tab || tab.IsVisualAncestorOf(hit)));
        return HeaderPoint();
    }
}

public sealed class HeadlessAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RustText.Demo.App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("rusttext-tests-").FullName;

    public void Dispose()
    {
        // Session writes and terminated shells can briefly retain file handles on Windows.
        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException error) when (error.HResult == sharingViolation && attempt < 100)
            {
                Thread.Sleep(50);
            }
        }
    }
}

public sealed class TempDirectoryTests
{
    [Fact]
    public async Task DisposeWaitsForTransientLockedFiles()
    {
        var directory = new TempDirectory();
        var file = File.Create(System.IO.Path.Combine(directory.Path, "pending"));
        var release = Task.Run(async () =>
        {
            await Task.Delay(750);
            file.Dispose();
        });
        try
        {
            directory.Dispose();
            Assert.False(Directory.Exists(directory.Path));
        }
        finally
        {
            await release;
            if (Directory.Exists(directory.Path)) directory.Dispose();
        }
    }
}

public sealed class DeniedFolderWrite : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly FileSystemAccessRule _rule;
    private bool _restored;

    public DeniedFolderWrite(string path)
    {
        _directory = new DirectoryInfo(path);
        var security = _directory.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        _rule = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        security.AddAccessRule(_rule);
        _directory.SetAccessControl(security);
    }

    public void Restore()
    {
        if (_restored) return;
        var security = _directory.GetAccessControl();
        security.RemoveAccessRule(_rule);
        _directory.SetAccessControl(security);
        _restored = true;
    }

    public void Dispose() => Restore();
}
