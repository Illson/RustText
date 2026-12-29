using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;
using PendingClipboardText = RustText.Tests.UsageStatisticsTests.PendingClipboardText;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LogWindowCloseTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task WindowCloseBlocksTypingWhileWaitingForCloseGate() => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "first row\nsecond row\n";
        var path = Path.Combine(profile, "closing.log");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenLogWindowAsync(path);
        var gate = CloseGate(window);
        var gateHeld = await gate.WaitAsync(0);
        Assert.True(gateHeld);

        try
        {
            var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            await InvokeTask(log, "TogglePageEditAsync");
            var page = PageEditor(log);
            page.CaretOffset = page.Document.TextLength;
            page.TextArea.Focus();

            window.Close();

            Assert.True((bool)Field(window, "_closing"));
            window.KeyTextInput("!");
            Assert.False(page.IsEnabled);
            Assert.Equal(original, page.Text);
            Assert.False(log.HasPendingEdit);
        }
        finally
        {
            gate.Release();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
        }

        Assert.Equal(original, await File.ReadAllTextAsync(path));
    });

    [Fact]
    public Task PageEditorOpenedDuringWindowCloseRemainsBlocked() => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "first row\nsecond row\n";
        var path = Path.Combine(profile, "opening-while-closing.log");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenLogWindowAsync(path);
        var gate = CloseGate(window);
        Assert.True(await gate.WaitAsync(0));

        try
        {
            var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            var opening = InvokeTask(log, "TogglePageEditAsync");

            window.Close();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closing"));
            await opening;

            if (typeof(LogView).GetField("_pageEditor", Private)!.GetValue(log) is TextEditor page)
            {
                Assert.False(page.IsEnabled);
                page.CaretOffset = page.Document.TextLength;
                window.KeyTextInput("!");
                Assert.Equal(original, page.Text);
            }
            Assert.False(log.HasPendingEdit);
        }
        finally
        {
            gate.Release();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
        }

        Assert.Equal(original, await File.ReadAllTextAsync(path));
    });

    [Fact]
    public Task CancellingWindowCloseRestoresPageInput() => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "first row\nsecond row\n";
        var path = Path.Combine(profile, "cancel-closing.log");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenLogWindowAsync(path);
        LogView? log = null;
        try
        {
            log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            await InvokeTask(log, "TogglePageEditAsync");
            var page = PageEditor(log);
            page.CaretOffset = page.Document.TextLength;
            page.TextArea.Focus();
            window.KeyTextInput("!");
            Assert.True(log.HasPendingEdit);

            window.Close();
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.Title == "Изменения страницы"));
            Assert.False(page.IsEnabled);
            var dialog = window.OwnedWindows.Single(item => item.Title == "Изменения страницы");
            FindButton(dialog, "Отмена").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => !(bool)Field(window, "_closing"));

            Assert.True(page.IsEnabled);
            page.CaretOffset = page.Document.TextLength;
            page.TextArea.Focus();
            window.KeyTextInput("?");
            Assert.Equal(original + "!?", page.Text);

            log.DiscardPageEdits();
            window.Close();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            log?.DiscardPageEdits();
            if (!(bool)Field(window, "_closed")) await CloseWindowAsync(window);
        }
    });

    private static async Task<(LogView Log, TextEditor Page)> BeginHiddenPasteAsync(
        MainWindow window, string path, string destination, PendingClipboardText transfer, PendingClipboardText? witness = null)
    {
        await File.WriteAllTextAsync(path, "start");
        var asLog = path.EndsWith(".log", StringComparison.Ordinal);
        if (asLog) await InvokeTask(window, "OpenPathAsync", path, true, null);
        else await InvokeTask(window, "OpenSinglePathAsync", path, false, null, true);
        var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
        await log.InitialPageLoad;
        if (asLog) await InvokeTask(log, "TogglePageEditAsync");
        await HeadlessTests.WaitForAsync(() => log.VisiblePageEditor is { } editor && TopLevel.GetTopLevel(editor) == window);
        var page = log.VisiblePageEditor!;
        page.TextArea.Focus();
        page.Select(0, 0);
        await window.Clipboard!.SetDataAsync(transfer);
        window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
        await HeadlessTests.WaitForAsync(() => transfer.Requested);
        if (witness is not null)
        {
            // The second read cannot start until the first paste has released the queue.
            await window.Clipboard.SetDataAsync(witness);
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            Assert.False(witness.Requested);
        }
        Invoke(window, "NewTab", "neighbor");
        await InvokeTask(window, "SwitchWorkspaceAsync", destination);
        Assert.Equal(destination, Field(window, "_workspaceId"));
        Assert.False(log.HasPendingEdit);
        return (log, page);
    }

    [Theory]
    [InlineData("page.txt", false)]
    [InlineData("page.log", true)]
    public Task CloseRevealsHiddenPasteAndKeepsItAfterCancelOrFailedSave(string name, bool failSave) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, name);
            var next = await new WorkspaceCatalogStore(profile).CreateAsync("Other");
            var window = await OpenWindowAsync();
            var transfer = new PendingClipboardText();
            LogView? log = null;
            try
            {
                TextEditor page;
                (log, page) = await BeginHiddenPasteAsync(window, path, next.Id, transfer);
                Invoke(window, "NewTab", "parked");
                var parked = ActiveTab(window);
                transfer.Result.SetResult("Ж🚀");
                await HeadlessTests.WaitForAsync(() => log.HasPendingEdit);
                Assert.Equal("Ж🚀start", page.Text);

                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible || window.OwnedWindows.Count > 0
                    || !(bool)Field(window, "_closing"));
                Assert.True(window.IsVisible && log.HasPendingEdit);
                Assert.Empty(window.OwnedWindows);
                Assert.Same(log, Property(ActiveTab(window), "Log"));
                Assert.Contains("правки страницы", window.FindControl<TextBlock>("StatusText")!.Text);
                Assert.True(page.IsEffectivelyEnabled && page.CanUndo);
                Assert.Equal("start", await File.ReadAllTextAsync(path));

                window.Close();
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
                var prompt = Assert.Single(window.OwnedWindows);
                Assert.Equal("Изменения страницы", prompt.Title);
                Assert.Same(log, Property(ActiveTab(window), "Log"));
                Assert.False(page.IsEnabled);
                using (failSave ? File.OpenRead(path) : null)
                {
                    FindButton(prompt, failSave ? "Сохранить" : "Отмена").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await (Task)Field(window, "_closeAttempt");
                }
                Assert.True(window.IsVisible && log.HasPendingEdit);
                Assert.Equal("start", await File.ReadAllTextAsync(path));
                Assert.Same(window, TopLevel.GetTopLevel(page));
                Assert.True(page.IsEffectivelyEnabled && page.CanUndo);
                page.Undo();
                Assert.Equal("start", page.Text);
                Assert.False(log.HasPendingEdit);
                page.Redo();
                await log.SavePageEditAsync();
                Assert.Equal("Ж🚀start", await File.ReadAllTextAsync(path));
                await InvokeTask(window, "SwitchWorkspaceAsync", next.Id);
                Assert.Same(parked, ActiveTab(window));
                var editor = Assert.IsAssignableFrom<TextEditor>(Property(parked, "Editor"));
                Assert.True(editor.IsEnabled);
                Assert.Equal("parked", editor.Text);
            }
            finally
            {
                transfer.Result.TrySetResult(null);
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                await (Task)Field(window, "_closeAttempt");
                log?.DiscardPageEdits();
                if (window.IsVisible) await CloseWindowAsync(window);
            }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task UpdateChecksHiddenPasteInAnotherWindow(bool automatic) => HeadlessTests.RunAsync(async profile =>
    {
        var next = await new WorkspaceCatalogStore(profile).CreateAsync("Other");
        var window = new MainWindow([]) { StageUpdate = (_, _, _) => throw new Xunit.Sdk.XunitException("Unexpected download") };
        var transfer = new PendingClipboardText();
        MainWindow? owner = null;
        LogView? log = null;
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            Invoke(window, "NewTab", "keep");
            Invoke(window, "NewTab", "move");
            await InvokeTask(window, "OpenTabWindow", ActiveTab(window), null);
            owner = Assert.IsType<MainWindow>(window.FindOtherWindow());
            TextEditor page;
            (log, page) = await BeginHiddenPasteAsync(owner, Path.Combine(profile, "page.log"), next.Id, transfer);
            transfer.Result.SetResult("Ж🚀");
            await HeadlessTests.WaitForAsync(() => log.HasPendingEdit);
            if (automatic)
            {
                var release = AvailableUpdate();
                Invoke(window, "PresentUpdate", release);
                await InvokeTask(window, "HandleUpdateAsync", release, true);
                var hint = Assert.IsType<string>(ToolTip.GetTip(window.FindControl<Button>("UpdateNoticeDetails")!));
                Assert.Contains("сохраните или отмените правки страницы", hint);
            }
            var starts = 0;
            Task Start() { starts++; return Task.CompletedTask; }
            var error = await Assert.ThrowsAsync<IOException>(() => window.RestartForUpdateAsync(Start, automatic));
            Assert.Contains("сохраните или отмените правки страницы", error.Message);
            Assert.Equal(0, starts);
            Assert.True(window.IsVisible && owner.IsVisible);
            if (automatic)
            {
                Assert.Equal(next.Id, Field(owner, "_workspaceId"));
                await InvokeTask(owner, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
                await InvokeTask(owner, "OpenPathAsync", Path.Combine(profile, "page.log"), true, null);
            }
            Assert.Same(log, Property(ActiveTab(owner), "Log"));
            Assert.Equal("Ж🚀start", page.Text);
            Assert.True(page.IsEffectivelyEnabled && page.CanUndo);
            page.Undo();
            await window.RestartForUpdateAsync(Start, automatic);
            Assert.Equal(1, starts);
            Assert.False(owner.IsVisible || window.IsVisible);
        }
        finally
        {
            transfer.Result.TrySetResult(null);
            log?.DiscardPageEdits();
            if (owner?.IsVisible == true) await CloseWindowAsync(owner);
            if (window.IsVisible) await CloseWindowAsync(window);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task HiddenPasteCompletingDuringShutdownIsBlockedUntilFailure(bool update) => HeadlessTests.RunAsync(async profile =>
    {
        var next = await new WorkspaceCatalogStore(profile).CreateAsync("Other");
        var path = Path.Combine(profile, "page.txt");
        var window = await OpenWindowAsync();
        var transfer = new PendingClipboardText();
        var witness = new PendingClipboardText();
        LogView? log = null;
        try
        {
            TextEditor page;
            (log, page) = await BeginHiddenPasteAsync(window, path, next.Id, transfer, witness);
            Invoke(window, "NewTab", "keep");
            await InvokeTask(window, "SaveSessionAsync");
            var root = (string)Property(Property(window, "SessionStorage")!, "RootDirectory")!;
            Assert.StartsWith(profile, root);
            using (File.OpenRead(Path.Combine(root, "session", "latest.json")))
            {
                var gate = (SemaphoreSlim)Property(Field(window, "_workspace"), "SaveGate")!;
                await gate.WaitAsync();
                Task attempt;
                try
                {
                    if (update) attempt = window.RestartForUpdateAsync(
                        () => throw new Xunit.Sdk.XunitException("Unexpected restart"));
                    else
                    {
                        window.Close();
                        attempt = (Task)Field(window, "_closeAttempt");
                    }
                    Assert.True((bool)Field(window, "_closing"));
                    witness.Result.SetResult(null);
                    transfer.Result.SetResult("Ж🚀");
                    await HeadlessTests.WaitForAsync(() => witness.Requested);
                }
                finally { gate.Release(); }
                if (update) Assert.True(await Record.ExceptionAsync(() => attempt) is IOException or UnauthorizedAccessException);
                else
                {
                    await attempt;
                    Assert.Contains("Не удалось записать сессию", window.FindControl<TextBlock>("StatusText")!.Text);
                }
            }
            Assert.Equal("start", page.Text);
            Assert.False(log.HasPendingEdit);
            Assert.True(window.IsEnabled && page.IsEnabled);
            await InvokeTask(window, "SwitchWorkspaceAsync", WorkspaceCatalogStore.DefaultWorkspaceId);
            await InvokeTask(window, "OpenSinglePathAsync", path, false, null, true);
            Assert.Same(page, Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()));
            page.TextArea.Focus();
            await window.Clipboard!.SetTextAsync("retry");
            page.Paste();
            await HeadlessTests.WaitForAsync(() => page.Text == "retrystart");
        }
        finally
        {
            transfer.Result.TrySetResult(null);
            witness.Result.TrySetResult(null);
            log?.DiscardPageEdits();
            if (window.IsVisible) await CloseWindowAsync(window);
        }
    });

    private static UpdateRelease AvailableUpdate() => new("99.0.0", "v99.0.0",
        new Uri("https://github.com/Illson/RustText/releases/tag/v99.0.0"),
        new Uri("https://github.com/Illson/RustText/releases/download/v99.0.0/RustText.NET-win-x64.zip"),
        null, 123, new string('a', 64));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManualUpdateFailureKeepsSessionSaveError(bool download) => HeadlessTests.RunAsync(async profile =>
    {
        var check = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new TaskCompletionSource<StagedUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new MainWindow([])
        {
            FetchUpdateVersion = (_, _) => check.Task,
            StageUpdate = (_, _, _) => stage.Task
        };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            Invoke(window, "NewTab", "first draft");
            await InvokeTask(window, "SaveSessionAsync");
            var directory = (string)Property(Property(window, "SessionStorage")!, "RootDirectory")!;
            var latest = Path.Combine(directory, "session", "latest.json");
            Assert.StartsWith(profile, latest);
            Invoke(window, "NewTab", "second draft");
            if (download) Invoke(window, "PresentUpdate", AvailableUpdate());
            var operation = InvokeTask(window, download ? "OpenUpdateNoticeAsync" : "CheckUpdatesAsync",
                download ? [] : [true]);
            if (download)
            {
                FindButton(Assert.Single(window.OwnedWindows), "Скачать и перезапустить")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => !window.FindControl<Border>("UpdateNotice")!.IsVisible);
            }

            // Fail the checkpoint replacement after the network error has arrived.
            using var block = File.Open(latest, FileMode.Open, FileAccess.Read, FileShare.Read);
            var gate = CloseGate(window);
            await gate.WaitAsync();
            try
            {
                window.Close();
                Assert.True((bool)Field(window, "_closing"));
                var error = new HttpRequestException(HttpRequestError.SecureConnectionError);
                if (download) stage.SetException(error);
                else check.SetException(error);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            finally { gate.Release(); }

            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
            var warning = Assert.Single(window.OwnedWindows);
            Assert.True(FindButton(warning, "Скачать вручную с GitHub").IsEnabled);
            warning.Close();
            await operation;
            Assert.True(window.IsVisible);
            Assert.Contains("Не удалось записать сессию", window.FindControl<TextBlock>("StatusText")!.Text);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (window.IsVisible) await CloseWindowAsync(window);
        }
    });

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public Task ManualUpdateDuringPagePromptAppearsOnlyIfCloseIsCancelled(bool download, bool cancelClose, bool successfulCheck) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "update.log");
            await File.WriteAllTextAsync(path, "first row\n");
            var release = AvailableUpdate();
            var check = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stage = new TaskCompletionSource<StagedUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = await OpenLogWindowAsync(path, new MainWindow([])
            {
                FetchUpdateVersion = (_, _) => check.Task,
                StageUpdate = (_, _, _) => stage.Task,
                LaunchReleasePage = _ => Assert.Fail("Opening the browser requires a click.")
            });
            var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
            try
            {
                await InvokeTask(log, "TogglePageEditAsync");
                PageEditor(log).TextArea.Focus();
                window.KeyTextInput("!");
                Assert.True(log.HasPendingEdit);

                var operation = InvokeTask(window, "CheckUpdatesAsync", true);
                var notice = window.FindControl<Border>("UpdateNotice")!;
                if (download)
                {
                    check.SetResult(new UpdateCheckResult(release.Version, release));
                    await operation;
                    operation = InvokeTask(window, "OpenUpdateNoticeAsync");
                    FindButton(Assert.Single(window.OwnedWindows), "Скачать и перезапустить")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await HeadlessTests.WaitForAsync(() => !notice.IsVisible);
                }

                window.Close();
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.Title == "Изменения страницы"));
                var prompt = Assert.Single(window.OwnedWindows);
                var failure = new HttpRequestException(HttpRequestError.SecureConnectionError);
                if (successfulCheck) check.SetResult(new UpdateCheckResult(release.Version, release));
                else if (download) stage.SetException(failure);
                else check.SetException(failure);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Same(prompt, Assert.Single(window.OwnedWindows));
                FindButton(prompt, cancelClose ? "Отмена" : "Без сохранения").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!cancelClose)
                {
                    await HeadlessTests.WaitForAsync(() => !window.IsVisible);
                    await operation;
                    Assert.Empty(window.OwnedWindows);
                    return;
                }

                await HeadlessTests.WaitForAsync(() => !(bool)Field(window, "_closing")
                    && (operation.IsCompleted || window.OwnedWindows.Count > 0));
                if (successfulCheck)
                {
                    await operation;
                    Assert.True(notice.IsVisible);
                    Assert.NotEqual("Проверка обновлений…", window.FindControl<TextBlock>("StatusText")!.Text);
                    Assert.Empty(window.OwnedWindows);
                    return;
                }
                Assert.Contains("SSL/TLS", window.FindControl<TextBlock>("StatusText")!.Text);
                var error = Assert.Single(window.OwnedWindows);
                Assert.True(FindButton(error, "Скачать вручную с GitHub").IsEnabled);
                error.Close();
                await operation;
                Assert.True(log.HasPendingEdit);
                Assert.Equal(download, notice.IsVisible);
                if (!download)
                {
                    var show = InvokeTask(window, "ShowSettingsPageAsync", true);
                    await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
                    var settings = Assert.Single(window.OwnedWindows);
                    Assert.True(FindButton(settings, "Повторить").IsEnabled);
                    settings.Close();
                    await show;
                }
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                if (window.IsVisible)
                {
                    log.DiscardPageEdits();
                    await CloseWindowAsync(window);
                }
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DeferredLogLoadCannotLosePageInputWhileWindowCloseWaitsForGate(bool closeBeforeClick) => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "first row\nsecond row\n";
        var path = Path.Combine(profile, "deferred-close.log");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWindowAsync();
        var tab = Property(window, "ActiveTab")
            ?? window.GetType().GetMethod("AddTab", Private)!.Invoke(window, new object?[] { null, null, true })!;
        var saved = new SessionTab((long)Property(tab, "Id")!, path, TextEncodingKind.Utf8,
            Log: new LogTabState(Encoding: null, AutoRefresh: false, EditPages: true));
        Invoke(window, "SetDeferred", tab, saved);
        await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => Equals(button.Content, "Загрузить вкладку")));
        var gate = CloseGate(window);
        Assert.True(await gate.WaitAsync(0));

        try
        {
            if (closeBeforeClick)
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closing"));
                FindButton(window, "Загрузить вкладку").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else
            {
                var item = (ContentControl)Property(tab, "Item")!;
                var closedDuringLoad = false;
                item.PropertyChanged += (_, args) =>
                {
                    if (closedDuringLoad || args.Property != ContentControl.ContentProperty
                        || !(bool)Property(tab, "Loading")!) return;
                    Assert.Null(Property(tab, "Log"));
                    closedDuringLoad = true;
                    window.Close();
                };
                FindButton(window, "Загрузить вкладку").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(closedDuringLoad);
            }

            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closing"));
            await HeadlessTests.WaitForAsync(() => Property(tab, "Log") is LogView);
            var log = Assert.IsType<LogView>(Property(tab, "Log"));
            await log.InitialPageLoad;
            var page = PageEditor(log);
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() => page.Bounds.Width > 0 && page.Bounds.Height > 0
                && ReferenceEquals(TopLevel.GetTopLevel(page), window));

            var textArea = page.TextArea;
            var point = textArea.TranslatePoint(new Point(10, 10), window)
                ?? throw new InvalidOperationException("Page editor is not attached to the window.");
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            page.CaretOffset = page.Document.TextLength;
            window.KeyTextInput("!");
            Assert.False(log.HasPendingEdit);
            Assert.Equal(original, page.Text);
            Assert.False(page.IsEnabled);
        }
        finally
        {
            if (Property(tab, "Log") is LogView currentLog) currentLog.DiscardPageEdits();
            if (!(bool)Field(window, "_closing")) window.Close();
            gate.Release();
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
        }

        Assert.Equal(original, await File.ReadAllTextAsync(path));
    });

    private static async Task<MainWindow> OpenLogWindowAsync(string path, MainWindow? window = null)
    {
        window ??= new MainWindow { Width = 900, Height = 700 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        await InvokeTask(window, "OpenPathAsync", path, true, null);
        var log = Assert.IsType<LogView>(Property(ActiveTab(window), "Log"));
        await log.InitialPageLoad;
        return window;
    }

    private static async Task<MainWindow> OpenWindowAsync()
    {
        var window = new MainWindow { Width = 900, Height = 700 };
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        return window;
    }

    private static async Task CloseWindowAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
    }

    private static SemaphoreSlim CloseGate(MainWindow window)
    {
        var workspace = Field(window, "_workspace");
        return (SemaphoreSlim)Property(workspace, "CloseGate")!;
    }

    private static object ActiveTab(MainWindow window) => Property(window, "ActiveTab")!;

    private static TextEditor PageEditor(LogView log) =>
        (TextEditor)typeof(LogView).GetField("_pageEditor", Private)!.GetValue(log)!;

    private static Button FindButton(Window dialog, string caption) => dialog.GetVisualDescendants()
        .OfType<Button>().Single(button => Equals(button.Content, caption));

    private static void Invoke(object owner, string name, params object?[] arguments) =>
        owner.GetType().GetMethod(name, Private | BindingFlags.Public)!.Invoke(owner, arguments);

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static object? Property(object owner, string name) =>
        owner.GetType().GetProperty(name, Private | BindingFlags.Public)!.GetValue(owner);

    private static async Task InvokeTask(object owner, string name, params object?[] arguments)
    {
        var task = (Task)(owner.GetType().GetMethod(name, Private | BindingFlags.Public)!
            .Invoke(owner, arguments) ?? throw new InvalidOperationException($"{name} returned null."));
        await task;
    }
}
