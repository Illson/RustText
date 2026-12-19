using System.Reflection;
using Avalonia.Controls;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ConcurrentPageSaveTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task PageSaveUsesTheCooperativeLockAndPreservesEditsOnConflict() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "shared.log");
        var original = "original page\nsecond row\n";
        await File.WriteAllTextAsync(path, original);
        var originalBytes = await File.ReadAllBytesAsync(path);
        var originalStamp = await DocumentFiles.GetStampAsync(path);
        var log = new LogView(path, state: new LogTabState(AutoRefresh: false));
        var window = new Window { Width = 900, Height = 700, Content = log };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Page(log) is not null);
            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            editor.Text = "edited page\nsecond row\n";
            Assert.True(log.HasPendingEdit);

            using (DocumentFiles.AcquireSaveLock(path))
            {
                await log.SavePageEditAsync();
                Assert.True(log.HasPendingEdit);
                Assert.Equal("edited page\nsecond row\n", editor.Text);
                Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
                Assert.Contains("занят", log.StatusText, StringComparison.OrdinalIgnoreCase);
            }

            const string normalSaveText = "normal save from another profile\n";
            var normalSave = DocumentFiles.SaveAsync(path, normalSaveText, TextEncodingKind.Utf8,
                LineEndingKind.Lf, originalStamp);
            await log.SavePageEditAsync();
            var normalError = await Record.ExceptionAsync(() => normalSave);
            if (log.HasPendingEdit)
            {
                Assert.Null(normalError);
                Assert.Equal("edited page\nsecond row\n", editor.Text);
                Assert.Equal(normalSaveText, await File.ReadAllTextAsync(path));
                await log.SavePageEditAsync();
                Assert.True(log.HasPendingEdit);
                Assert.Contains("изменился", log.StatusText, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(normalSaveText, await File.ReadAllTextAsync(path));
            }
            else
            {
                Assert.IsType<IOException>(normalError);
                Assert.Equal("edited page\nsecond row\n", await File.ReadAllTextAsync(path));
            }
            Assert.Empty(Directory.EnumerateFiles(profile, ".rusttext-page-*.pending"));
            Assert.Empty(Directory.EnumerateFiles(profile, ".rusttext-save-*.lock"));
        }
        finally
        {
            log.Dispose();
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PageSaveOffersProtectedWriteAfterAccessDenied(bool accept) => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Path.Combine(profile, "protected");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "protected.log");
        var original = "old row\n";
        // Keep enough rows outside the first page to detect an accidental whole-file replacement.
        original += string.Concat(Enumerable.Repeat("next row\n", 500));
        await File.WriteAllTextAsync(path, original);
        using var denied = new DeniedFolderWrite(folder);
        var calls = 0;
        var log = new LogView(path, state: new LogTabState(AutoRefresh: false))
        {
            CanOfferProtectedPageSave = _ => true,
            SaveProtectedPage = async (target, prepare, token) =>
            {
                calls++;
                Assert.Equal(path, target);
                if (!accept) return false;
                var request = await prepare(token);
                Assert.NotNull(request.Page);
                Assert.NotNull(request.Expected);
                Assert.True(request.Page!.To < request.Expected!.Length);
                denied.Restore();
                await DocumentFiles.SaveRangeAsync(request.Path, request.Page!.From, request.Page.To, request.Payload, request.Expected!, token);
                return true;
            }
        };
        var window = new Window { Width = 900, Height = 700, Content = log };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Page(log) is not null);
            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            editor.Text = "new row\n" + editor.Text["old row\n".Length..];
            await log.SavePageEditAsync();
            Assert.Equal(1, calls);
            Assert.Equal(!accept, log.HasPendingEdit);
            Assert.Equal(accept ? "new row\n" + original["old row\n".Length..] : original, await File.ReadAllTextAsync(path));
        }
        finally
        {
            denied.Restore();
            log.Dispose();
            window.Close();
        }
    });

    [Fact]
    public Task PageSaveReadOnlyFileDoesNotOfferProtectedWrite() => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Path.Combine(profile, "readonly-protected");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "readonly.log");
        var original = "old row\n";
        await File.WriteAllTextAsync(path, original);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        using var denied = new DeniedFolderWrite(folder);
        var calls = 0;
        var log = new LogView(path, state: new LogTabState(AutoRefresh: false))
        {
            CanOfferProtectedPageSave = _ => true,
            SaveProtectedPage = (target, prepare, token) =>
            {
                calls++;
                return Task.FromResult(false);
            }
        };
        var window = new Window { Width = 900, Height = 700, Content = log };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Page(log) is not null);
            await InvokeTask(log, "TogglePageEditAsync");
            var editor = PageEditor(log);
            editor.Text = "new row\n" + editor.Text["old row\n".Length..];

            await log.SavePageEditAsync();
            Assert.Equal(0, calls);
            Assert.True(log.HasPendingEdit);
            Assert.Contains(Ui.Text("У файла установлен атрибут «Только чтение». Снимите его или сохраните копию."), log.StatusText);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            denied.Restore();
            File.SetAttributes(path, FileAttributes.Normal);
            log.Dispose();
            window.Close();
        }
    });

    [Fact]
    public async Task ProtectedSaveAllowsNewFilesWithoutOverwritingAndPreservesReadOnly()
    {
        using var root = new TempDirectory();
        var path = Path.Combine(root.Path, "protected.txt");
        var stamp = await ElevatedDocumentSave.SaveValidatedAsync(new(path, null, [1, 2, 3]), CancellationToken.None);
        Assert.Equal(3, stamp.Length);
        await Assert.ThrowsAsync<IOException>(() =>
            ElevatedDocumentSave.SaveValidatedAsync(new(path, null, [4]), CancellationToken.None));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
        stamp = await ElevatedDocumentSave.SaveValidatedAsync(new(path, stamp, [4, 5]), CancellationToken.None);
        Assert.Equal(2, stamp.Length);
        Assert.Equal(new byte[] { 4, 5 }, await File.ReadAllBytesAsync(path));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var refusal = await Assert.ThrowsAsync<IOException>(() =>
                ElevatedDocumentSave.SaveValidatedAsync(new(path, stamp, [4]), CancellationToken.None));
            Assert.Contains(Ui.Text("У файла установлен атрибут «Только чтение». Снимите его или сохраните копию."), refusal.Message);
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(new byte[] { 4, 5 }, await File.ReadAllBytesAsync(path));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void AccessDeniedRecognizesWin32AndWrappedErrors()
    {
        Assert.True(DocumentFiles.IsWriteAccessDenied(new IOException("denied", unchecked((int)0x80070005))));
        Assert.True(DocumentFiles.IsWriteAccessDenied(new IOException("wrapped", new UnauthorizedAccessException())));
        Assert.False(DocumentFiles.IsWriteAccessDenied(new IOException("sharing violation", unchecked((int)0x80070020))));
    }

    private static LogPage? Page(LogView log) => (LogPage?)Field(log, "_page");
    private static TextEditor PageEditor(LogView log) => (TextEditor)Field(log, "_pageEditor");
    private static object Field(object owner, string name) => owner.GetType().GetField(name, Private)!.GetValue(owner)!;
    private static Task InvokeTask(object owner, string name, params object?[] arguments) =>
        (Task)(owner.GetType().GetMethod(name, Private)!.Invoke(owner, arguments)
            ?? throw new InvalidOperationException($"{name} returned null."));
}
