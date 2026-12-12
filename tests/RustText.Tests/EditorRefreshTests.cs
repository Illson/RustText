using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class EditorRefreshTests
{
    [Fact]
    public Task ReplacedBytesWithIdenticalMetadataPreserveBomAndSplitCrLf() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "before.txt");
        var replacement = path + ".tmp";
        var firstLine = new string('x', OpenedFileText.ByteBlockSize - 4);
        await File.WriteAllTextAsync(path, firstLine + "\r\nold\rtail\n", Encoding.UTF8);
        var previous = await DocumentFiles.GetStampAsync(path);
        await File.WriteAllTextAsync(replacement, firstLine + "\r\nnew\rtail\n", Encoding.UTF8);
        File.SetLastWriteTimeUtc(replacement, previous.LastWriteUtc);
        File.Move(replacement, path, overwrite: true);

        var loaded = await OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, default);

        Assert.Equal(previous.Length, loaded.Stamp.Length);
        Assert.Equal(previous.LastWriteUtc, loaded.Stamp.LastWriteUtc);
        Assert.NotEqual(previous.Sha256, loaded.Stamp.Sha256);
        Assert.Equal(await DocumentFiles.GetStampAsync(path), loaded.Stamp);
        Assert.Equal(firstLine + "\nnew\ntail\n", loaded.Document!.Text);
        Assert.Equal(TextEncodingKind.Utf8Bom, loaded.Format!.Encoding);
        Assert.Equal(LineEndingKind.Mixed, loaded.Format.Ending);
        Assert.Equal([LineEndingKind.CrLf, LineEndingKind.Cr, LineEndingKind.Lf], loaded.Format.MixedEndings!);

        var same = await OpenedFileText.ReadRefreshAsync(path, null, loaded.Stamp, true, Thread.CurrentThread, default);
        Assert.Equal(loaded.Stamp, same.Stamp);
        Assert.Null(same.Document);
        Assert.Null(same.Format);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PageModeUsesNormalizedLineAndDocumentLengths(bool singleLine, bool exceedsLimit)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "limits.txt");
        await File.WriteAllTextAsync(path, "before");
        var previous = await DocumentFiles.GetStampAsync(path);
        var text = singleLine
            ? new string('x', OpenedFileText.MaxEditorLineLength)
            : string.Concat(Enumerable.Repeat(new string('x', 8191) + "\r\n", TextOperations.MaximumEditorCharacters / 8192));
        await File.WriteAllTextAsync(path, exceedsLimit ? text + "!" : text);

        var loaded = await OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, default);

        Assert.Equal(await DocumentFiles.GetStampAsync(path), loaded.Stamp);
        Assert.Equal(exceedsLimit, loaded.Document is null);
        Assert.Equal(exceedsLimit, loaded.Format is null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD0)]
    public async Task OversizedTextStillRejectsInvalidSuffixes(byte invalid)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "invalid.txt");
        await File.WriteAllTextAsync(path, "before");
        var previous = await DocumentFiles.GetStampAsync(path);
        var bytes = new byte[2 * OpenedFileText.ByteBlockSize + 1];
        Array.Fill(bytes, (byte)'x');
        bytes[^1] = invalid;
        await File.WriteAllBytesAsync(path, bytes);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenedFileText.ReadRefreshAsync(path, null, previous, true, Thread.CurrentThread, new CancellationToken(true)));
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private static SemaphoreSlim DocumentGate => (SemaphoreSlim)typeof(OpenedFileText)
        .GetField("LargeDocumentGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    [Fact]
    public async Task RefreshReleasesTheFileBeforeWaitingForDocumentConstruction()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "queued.txt");
        await File.WriteAllTextAsync(path, "old");
        var previous = await DocumentFiles.GetStampAsync(path);
        await File.WriteAllTextAsync(path, "new");
        var modified = File.GetLastWriteTimeUtc(path);
        var gate = DocumentGate;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = Thread.CurrentThread;
        Task<EditorRefresh> refresh;
        await gate.WaitAsync();
        try
        {
            refresh = OpenedFileText.ReadRefreshAsync(path, null, previous, true, file =>
            {
                var build = file.BuildDocumentAsync(owner, default);
                queued.SetResult();
                return build;
            }, default);
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(refresh.IsCompleted);
            using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None))
                writer.Write("end"u8);
            File.SetLastWriteTimeUtc(path, modified);
        }
        finally { gate.Release(); }

        await Assert.ThrowsAsync<IOException>(() => refresh);
    }

    [Fact]
    public Task SharedViewsJoinOnePendingRefreshAndKeepWatching() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            Assert.Same(Editor(one).Document, Editor(two).Document);
            var watch = Property(one, "FileWatch");
            var peer = Property(two, "FileWatch");

            // Hold model construction so that both views definitely observe the same in-flight read.
            var gate = DocumentGate;
            var refresh = typeof(MainWindow).GetMethod("RefreshEditorFileAsync", Hidden)!;
            Task<bool> a, b;
            await gate.WaitAsync();
            try
            {
                File.WriteAllText(path, "changed");
                a = (Task<bool>)refresh.Invoke(first, [one, watch, 0])!;
                b = (Task<bool>)refresh.Invoke(second, [two, peer, 0])!;
                Assert.NotNull(Property(watch, "Pending"));
                Assert.Same(Property(watch, "Pending"), Property(peer, "Pending"));
            }
            finally { gate.Release(); }

            Assert.False(await a);
            Assert.False(await b);
            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal("changed", Editor(one).Text);
            Assert.Same(watch, Property(one, "FileWatch"));
            Assert.Same(peer, Property(two, "FileWatch"));
            await File.WriteAllTextAsync(path, "next");
            await HeadlessTests.WaitForAsync(() => Editor(one).Text == "next");
            Assert.Same(Editor(one).Document, Editor(two).Document);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task JoiningAStaleViewInANewEncodingRechecksTheLatestBytes(bool autoRefresh) =>
        WithStaleViewAsync(async (first, one, two, path) =>
        {
            if (autoRefresh)
            {
                typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!.Invoke(first, [one, true]);
                await HeadlessTests.WaitForAsync(() => Editor(one).Text == "newer");
            }
            else
            {
                await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;
                Assert.Null(Property(one, "FileWatch"));
                Assert.Null(Property(two, "FileWatch"));
            }

            Assert.Equal("newer", Editor(one).Text);
            Assert.Same(Editor(one).Document, Editor(two).Document);
            Assert.Equal(await DocumentFiles.GetStampAsync(path), Property(one, "Stamp"));
            Assert.Equal(Property(one, "Stamp"), Property(two, "Stamp"));
        });

    [Fact]
    public Task ReloadInANewEncodingPreservesUnsavedEditsInTheSharedView() =>
        WithStaleViewAsync(async (first, one, two, _) =>
        {
            var document = Editor(two).Document;
            document.Insert(0, "!");
            var stamp = Property(two, "Stamp");

            await (Task)typeof(MainWindow).GetMethod("ReloadAsync", Hidden)!.Invoke(first, [one, null])!;

            Assert.Same(document, Editor(one).Document);
            Assert.Same(document, Editor(two).Document);
            Assert.Equal("!older", document.Text);
            Assert.True((bool)Property(one, "Dirty"));
            Assert.True((bool)Property(two, "Dirty"));
            Assert.Equal(stamp, Property(one, "Stamp"));
        });

    private static Task WithStaleViewAsync(Func<MainWindow, object, object, string, Task> test) =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Hidden)!;
            refresh.Invoke(first, [one, false]);
            await File.WriteAllTextAsync(path, "older", Encoding.Unicode);
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            refresh.Invoke(second, [two, false]);
            Assert.Equal("older", Editor(two).Text);
            await File.WriteAllTextAsync(path, "newer", Encoding.Unicode);
            await test(first, one, two, path);
        });

    [Fact]
    public Task ReloadCannotDetachASharedEditorWhileSaveAsIsPickingATarget() =>
        WithTwoWindowsAsync(async (first, second, path, one) =>
        {
            await second.ReceivePathsAsync([path], activate: false);
            var two = Property(second, "ActiveTab");
            var editor = Editor(two);
            Assert.Same(Editor(one).Document, editor.Document);
            var target = path + ".copy";
            await File.WriteAllTextAsync(target, "previous");
            var selected = await second.StorageProvider.TryGetFileFromPathAsync(target);
            Assert.NotNull(selected);
            var picker = DispatchProxy.Create<IStorageProvider, PendingPicker>();
            var chosen = ((PendingPicker)(object)picker).Chosen;
            typeof(TopLevel).GetField("_storageProvider", Hidden)!.SetValue(second, picker);
            var loaded = await OpenedFileText.ReadForPreparationAsync(path, null, default, useBlocks: true);
            var pending = new TaskCompletionSource<OpenedFileText>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reload = (Task)typeof(MainWindow).GetMethod("ApplyEditorReloadAsync", Hidden)!
                .Invoke(first, [one, Editor(one), pending.Task, true])!;
            var saving = (Task)typeof(MainWindow).GetMethod("SaveAsync", Hidden)!.Invoke(second, [true])!;
            try
            {
                Assert.True((bool)Property(two, "Saving"));
                pending.SetResult(loaded);
                await reload;
                Assert.Same(editor, Editor(two));
                Assert.Equal("original", editor.Text);
            }
            finally
            {
                chosen.SetResult(selected);
                await saving;
            }
            Assert.Equal("original", await File.ReadAllTextAsync(target));
            Assert.Equal("original", Editor(two).Text);
            Assert.NotSame(Editor(one).Document, Editor(two).Document);
            Editor(two).Document.Insert(0, "!");
            Assert.Equal("original", Editor(one).Text);
            Assert.Equal("!original", Editor(two).Text);
        });

    public class PendingPicker : DispatchProxy
    {
        public TaskCompletionSource<IStorageFile?> Chosen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(IStorageProvider.SaveFilePickerAsync) ? Chosen.Task
                : throw new NotSupportedException(method?.Name);
    }

    private static Task WithTwoWindowsAsync(Func<MainWindow, MainWindow, string, object, Task> test) => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Second");
        var path = Path.Combine(profile, "watch.txt");
        await File.WriteAllTextAsync(path, "original");
        var first = new MainWindow();
        MainWindow? second = null;
        first.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => Flag(first, "_restoreFinished"));
            await first.ReceivePathsAsync([path], activate: false);
            await (Task)typeof(MainWindow).GetMethod("OpenWorkspaceWindowAsync", Hidden)!.Invoke(first, [workspace.Id])!;
            second = Assert.IsType<MainWindow>(typeof(MainWindow).GetMethod("FindOtherWindow", Hidden)!.Invoke(first, null));
            await HeadlessTests.WaitForAsync(() => Flag(second, "_restoreFinished"));
            await test(first, second, path, Property(first, "ActiveTab"));
        }
        finally
        {
            if (second is not null) await CloseAsync(second);
            await CloseAsync(first);
        }

    });

    private static bool Flag(MainWindow window, string name) =>
        (bool)typeof(MainWindow).GetField(name, Hidden)!.GetValue(window)!;

    private static object Property(object owner, string name) =>
        owner.GetType().GetProperty(name, Hidden | BindingFlags.Public)!.GetValue(owner)!;

    private static TextEditor Editor(object tab) => (TextEditor)Property(tab, "Editor");

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => Flag(window, "_closed"));
    }
}
