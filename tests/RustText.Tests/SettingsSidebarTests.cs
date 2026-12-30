using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Editor;
using RustText.Demo.Logs;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class SettingsSidebarTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task LegacySettingsKeepVersionsEnabledAndGlobalTogglePreservesExclusions()
    {
        using var profile = new TempDirectory();
        var storage = StorageService.OpenForTesting(profile.Path);
        var path = Path.Combine(profile.Path, "local.txt");
        var other = Path.Combine(profile.Path, "other.txt");
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"untitled_tab_limit\":12}");
        var settings = await storage.LoadSettingsAsync();
        Assert.True(settings.SavesVersionsFor(path));
        Assert.Null(settings.VersionExcludedPaths);
        await storage.SaveSettingsAsync(settings with { FileVersionsEnabled = false, VersionExcludedPaths = [path] });
        settings = await storage.LoadSettingsAsync();
        Assert.False(settings.SavesVersionsFor(other));
        await storage.SaveSettingsAsync(settings with { FileVersionsEnabled = true });
        settings = await storage.LoadSettingsAsync();
        Assert.False(settings.SavesVersionsFor(path.ToUpperInvariant()));
        Assert.True(settings.SavesVersionsFor(other));
    }

    [Fact]
    public Task DisablingFileVersionsStopsSnapshotsButNotSavingOrRestore() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "versions.txt");
        var history = VersionHistory.OpenDefault();
        await File.WriteAllTextAsync(path, "original");
        var original = await history.CaptureAsync(path, TextEncodingKind.Utf8);
        await File.WriteAllTextAsync(path, "before");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionFilesVersions", "SettingsFileVersions", false);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            editor.Document.Text = "after";
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("after", await File.ReadAllTextAsync(path));
            Assert.Equal(original, Assert.Single(await history.ListAsync(path)));
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync(path);
        try
        {
            var show = CallAsync(window, "ShowVersionsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = window.OwnedWindows.Single();
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            list.SelectedIndex = 0;
            await HeadlessTests.WaitForAsync(() => dialog.GetVisualDescendants().OfType<TextBox>()
                .Any(box => box.Text == "original"));
            dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Восстановить в редакторе"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await show;
            Assert.Equal("original", Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()).Text);
            Assert.Equal("after", await File.ReadAllTextAsync(path));
            Assert.Equal(original, Assert.Single(await history.ListAsync(path)));
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionFilesVersions", "SettingsFileVersions", true);
            await CallAsync(window, "SaveAsync", false);
            Assert.Contains(await history.ListAsync(path), version => version.Sha256 != original!.Sha256);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task WindowsAssociationsOpenFromFileSettings() => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var top = window.FindControl<Menu>("TopMenu")!;
            var file = top.Items.OfType<MenuItem>().First();
            Assert.DoesNotContain(file.Items.OfType<MenuItem>(),
                item => Equals(item.Header, Ui.Text("Настроить открытие файлов в Windows…")));
            var tools = top.Items.OfType<MenuItem>().Single(item => item.Classes.Contains("tools-menu"));
            tools.Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var settings = window.OwnedWindows.Single();
            SelectSection(settings, "SettingsSectionFilesVersions");
            var associations = FindControl<Button>(settings, "SettingsFileAssociations");
            associations.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => settings.OwnedWindows.Any(d => d.IsVisible));
            settings.OwnedWindows.Single().Close();
            settings.Close();
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UpdateMenuOpensVersionsWithoutNetworkAndManualCheckCanRetry() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings
        {
            Language = "ru", AutoCheckUpdates = false, AutoCheckUpdatesChoiceMade = true
        });
        var version = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        var response = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var opened = new List<string>();
        var window = new MainWindow([])
        {
            LaunchReleasePage = uri => opened.Add(uri.AbsoluteUri),
            FetchUpdateVersion = (current, _) =>
            {
                Assert.Equal(version, current);
                return ++requests switch
                {
                    1 => response.Task,
                    2 => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS handshake failed"),
                    _ => Task.FromResult(new UpdateCheckResult(current, null))
                };
            }
        };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            var tools = window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>().Single(item => Header(item) == "_Инструменты");
            var group = tools.Items.OfType<MenuItem>().Single(item => Header(item) == "Обновления");
            group.Items.OfType<MenuItem>().Single(item => Header(item) == "Скачать вручную с GitHub")
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            const string page = "https://github.com/Illson/RustText/releases/latest";
            Assert.Equal(page, Assert.Single(opened));
            group.Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            Assert.True(FindControl<ListBoxItem>(dialog, "SettingsSectionUpdates").IsSelected);
            Assert.False(FindControl<CheckBox>(dialog, "SettingsAutoUpdates").IsChecked);
            Assert.Equal(version, FindControl<TextBlock>(dialog, "SettingsInstalledVersion").Text);
            var latest = FindControl<TextBlock>(dialog, "SettingsLatestVersion");
            var status = FindControl<TextBlock>(dialog, "SettingsUpdateStatus");
            var check = FindControl<Button>(dialog, "SettingsCheckUpdates");
            Assert.Equal("—", latest.Text);
            Assert.Equal("Проверка ещё не выполнялась", status.Text);
            Assert.Equal(0, requests);

            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(check.IsEnabled);
            Assert.Equal("Проверка обновлений…", status.Text);
            SelectSection(dialog, "SettingsSectionEditor");
            FindControl<ComboBox>(dialog, "SettingsLanguage").SelectedItem = "English";
            SelectSection(dialog, "SettingsSectionUpdates");
            Assert.Equal("Checking for updates…", status.Text);
            Assert.Equal(1, requests);
            response.SetException(new HttpRequestException("offline"));
            await HeadlessTests.WaitForAsync(() => check.IsEnabled);
            Assert.Equal("Could not check for updates", status.Text);
            Assert.Equal("Retry", check.Content);
            Assert.Equal("—", latest.Text);

            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, requests);
            Assert.Equal("Secure connection error (SSL/TLS)", status.Text);
            Assert.Equal("Retry", check.Content);
            Assert.Equal("—", latest.Text);
            Assert.Empty(dialog.OwnedWindows);
            Assert.Single(opened);
            var manual = FindControl<Button>(dialog, "SettingsManualDownload");
            Assert.Equal("Download manually from GitHub", manual.Content);
            manual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { page, page }, opened);

            check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(3, requests);
            Assert.Equal(version, latest.Text);
            Assert.Equal("You're up to date", status.Text);
            Assert.StartsWith("Last checked", FindControl<TextBlock>(dialog, "SettingsUpdateTime").Text);
            Assert.False(window.FindControl<Border>("UpdateNotice")!.IsVisible);
            dialog.Close();
            await HeadlessTests.WaitForAsync(() => Ui.Language == "ru");
            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            dialog = window.OwnedWindows.OfType<Window>().Single();
            SelectSection(dialog, "SettingsSectionUpdates");
            Assert.Equal("Установлена последняя версия", FindControl<TextBlock>(dialog, "SettingsUpdateStatus").Text);
            Assert.Equal(3, requests);
            dialog.Close();
            await show;
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManualUpdateTlsFailureOffersLatestReleaseAndCopyableUrlIfBrowserFails(bool duringDownload) =>
        HeadlessTests.RunAsync(async _ =>
        {
            var release = new UpdateRelease("99.0.0", "v99.0.0",
                new Uri("https://github.com/Illson/RustText/releases/tag/v99.0.0"),
                new Uri("https://github.com/Illson/RustText/releases/download/v99.0.0/RustText.NET-win-x64.zip"),
                null, 123, new string('a', 64));
            Uri? launched = null;
            var window = new MainWindow([])
            {
                FetchUpdateVersion = (_, _) => duringDownload
                    ? Task.FromResult(new UpdateCheckResult(release.Version, release))
                    : throw new HttpRequestException(HttpRequestError.SecureConnectionError),
                StageUpdate = (_, _, _) => throw new HttpRequestException("TLS", new System.Security.Authentication.AuthenticationException()),
                LaunchReleasePage = uri =>
                {
                    launched = uri;
                    throw new System.ComponentModel.Win32Exception(1155);
                }
            };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                // A modeless tool must not hide a failure from the main menu.
                if (!duringDownload) new Window().Show(window);
                var check = CallAsync(window, "CheckUpdatesAsync", true);
                var notice = window.FindControl<Border>("UpdateNotice")!;
                if (duringDownload)
                {
                    await check;
                    window.FindControl<Button>("UpdateNoticeDetails")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var notes = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                    notes.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Скачать и перезапустить"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>().Any(w =>
                    w.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Ошибка защищённого соединения (SSL/TLS)")));
                var error = window.OwnedWindows.OfType<Window>().Single(w => w.IsDialog);
                Assert.Null(launched);
                error.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Скачать вручную с GitHub"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                const string page = "https://github.com/Illson/RustText/releases/latest";
                Assert.Equal(page, launched?.AbsoluteUri);
                var fallback = Assert.IsType<Window>(Assert.Single(error.OwnedWindows));
                Assert.Contains(fallback.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == page);
                fallback.Close();
                error.Close();
                await check;
                await HeadlessTests.WaitForAsync(() => notice.IsVisible == duringDownload);
                Assert.True(window.IsVisible);
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task KnownUpdateWaitsForRepeatedCheck(bool failure) => HeadlessTests.RunAsync(async _ =>
    {
        var release = new UpdateRelease("99.0.0", "v99.0.0",
            new Uri("https://github.com/Illson/RustText/releases/tag/v99.0.0"),
            new Uri("https://github.com/Illson/RustText/releases/download/v99.0.0/RustText.NET-win-x64.zip"),
            null, 123, new string('a', 64));
        var available = new UpdateCheckResult(release.Version, release);
        var response = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var window = new MainWindow([])
        {
            FetchUpdateVersion = (_, _) => ++checks == 1 ? Task.FromResult(available) : response.Task
        };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await CallAsync(window, "CheckUpdatesAsync", true);
            var details = window.FindControl<Button>("UpdateNoticeDetails")!;
            Assert.True(details.IsEffectivelyVisible && details.IsEnabled);

            var check = CallAsync(window, "CheckUpdatesAsync", true);
            Assert.False(details.IsEnabled);
            var blocked = CallAsync(window, "OpenUpdateNoticeAsync");
            Assert.Empty(window.OwnedWindows);
            await blocked;

            if (failure)
            {
                response.SetException(new HttpRequestException(HttpRequestError.SecureConnectionError));
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
                Assert.False(details.IsEnabled);
                Assert.Single(window.OwnedWindows).Close();
            }
            else response.SetResult(available);
            await check;

            Assert.True(details.IsEffectivelyVisible && details.IsEnabled);
            var open = CallAsync(window, "OpenUpdateNoticeAsync");
            Assert.Single(window.OwnedWindows).Close();
            await open;
        }
        finally
        {
            response.TrySetResult(available);
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManualUpdateFailureWaitsForAnotherDialogAndRespectsWindowClose(bool closeOwner) =>
        HeadlessTests.RunAsync(async _ =>
        {
            var response = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = new MainWindow([]) { FetchUpdateVersion = (_, _) => response.Task };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                var check = CallAsync(window, "CheckUpdatesAsync", true);
                var prompt = CallAsync(window, "PromptAsync", "Переименовать вкладку", "Название", "");
                var rename = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                response.SetException(new HttpRequestException(HttpRequestError.SecureConnectionError));
                var status = window.FindControl<TextBlock>("StatusText")!;
                await HeadlessTests.WaitForAsync(() => status.Text?.Contains("SSL/TLS") == true);
                Assert.Same(rename, Assert.Single(window.OwnedWindows));
                Assert.Empty(rename.OwnedWindows);
                Assert.False(check.IsCompleted);

                if (closeOwner) await CloseAsync(window);
                else rename.Close();
                await prompt;
                await HeadlessTests.WaitForAsync(() => check.IsCompleted || window.OwnedWindows.Count > 0);
                if (!closeOwner)
                {
                    var error = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                    Assert.Contains(error.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Скачать вручную с GitHub"));
                    Assert.Contains(error.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(UpdateService.ArchiveName) == true);
                    error.Close();
                }
                Assert.Empty(window.OwnedWindows);
                await check;
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                if (window.IsVisible) await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ManualUpdateFailureWhileEditingSettings(bool selectUpdates, bool download) =>
        HeadlessTests.RunAsync(async _ =>
        {
            var check = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stage = new TaskCompletionSource<StagedUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = new MainWindow([])
            {
                FetchUpdateVersion = (version, _) => check.Task.IsCompleted
                    ? Task.FromResult(new UpdateCheckResult(version, null)) : check.Task,
                StageUpdate = (_, _, _) => stage.Task
            };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                var operation = CallAsync(window, "CheckUpdatesAsync", true);
                var notice = window.FindControl<Border>("UpdateNotice")!;
                if (download)
                {
                    var release = new UpdateRelease("99.0.0", "v99.0.0",
                        new Uri("https://github.com/Illson/RustText/releases/tag/v99.0.0"),
                        new Uri("https://github.com/Illson/RustText/releases/download/v99.0.0/RustText.NET-win-x64.zip"),
                        null, 123, new string('a', 64));
                    check.SetResult(new UpdateCheckResult(release.Version, release));
                    await operation;
                    operation = CallAsync(window, "OpenUpdateNoticeAsync");
                    var notes = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                    notes.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Скачать и перезапустить"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await HeadlessTests.WaitForAsync(() => !notice.IsVisible);
                }

                var show = CallAsync(window, "ShowSettingsAsync");
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count > 0);
                var settings = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                Assert.True(FindControl<ListBoxItem>(settings, "SettingsSectionEditor").IsSelected);
                var error = new HttpRequestException(HttpRequestError.SecureConnectionError);
                if (download) stage.SetException(error);
                else check.SetException(error);
                await HeadlessTests.WaitForAsync(() => window.FindControl<TextBlock>("StatusText")!.Text?.Contains("SSL/TLS") == true);
                Assert.Same(settings, Assert.Single(window.OwnedWindows));
                Assert.Empty(settings.OwnedWindows);
                if (selectUpdates)
                {
                    SelectSection(settings, "SettingsSectionUpdates");
                    var retry = FindControl<Button>(settings, "SettingsCheckUpdates");
                    if (download) Assert.False(retry.IsEnabled);
                    else
                    {
                        await HeadlessTests.WaitForAsync(() => retry.IsEnabled);
                        var status = FindControl<TextBlock>(settings, "SettingsUpdateStatus");
                        Assert.Contains("SSL/TLS", status.Text);
                        Assert.Equal("Повторить", retry.Content);
                        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal("Установлена последняя версия", status.Text);
                    }
                }

                settings.Close();
                await show;
                await HeadlessTests.WaitForAsync(() => operation.IsCompleted || window.OwnedWindows.Count > 0);
                if (!selectUpdates || download)
                {
                    var fallback = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                    Assert.Contains(fallback.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Скачать вручную с GitHub"));
                    fallback.Close();
                }
                await operation;
                Assert.Empty(window.OwnedWindows);
                Assert.Equal(download, notice.IsVisible);
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(window);
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task InterruptedUpdateResponseOffersManualDownloadOnlyForManualNetworkFailures(
        bool interruptChecksum, bool resetConnection) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var exe = Path.Combine(profile, "rusttext.exe");
            await File.WriteAllTextAsync(exe, "original");
            var archive = new Uri("https://github.com/Illson/RustText/releases/download/v99.0.0/RustText.NET-win-x64.zip");
            var release = new UpdateRelease("99.0.0", "v99.0.0", new Uri("https://github.com/Illson/RustText/releases/tag/v99.0.0"),
                archive, new Uri(archive.AbsoluteUri + ".sha256"), 123, null);
            var handler = new InterruptedResponseHandler(interruptChecksum, resetConnection);
            using var client = new HttpClient(handler);
            var checks = 0;
            var window = new MainWindow([])
            {
                FetchUpdateVersion = (version, token) => ++checks == 1
                    ? UpdateService.CheckVersionAsync(version, client, token)
                    : Task.FromResult(new UpdateCheckResult(release.Version, release)),
                StageUpdate = (update, _, token) => UpdateService.StageAsync(update, exe, client, token),
                LaunchReleasePage = _ => Assert.Fail("Opening the browser requires a click.")
            };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                await CheckFallbackAsync(CallAsync(window, "CheckUpdatesAsync", true));
                await CallAsync(window, "CheckUpdatesAsync", true);
                var notice = window.FindControl<Border>("UpdateNotice")!;
                Assert.True(notice.IsVisible);

                await CallAsync(window, "HandleUpdateAsync", release, true);
                Assert.Equal(2, handler.Interruptions);
                Assert.Empty(window.OwnedWindows);

                var download = CallAsync(window, "OpenUpdateNoticeAsync");
                var notes = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                notes.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Скачать и перезапустить"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await CheckFallbackAsync(download);
                Assert.Equal(3, handler.Interruptions);
                Assert.True(notice.IsVisible);
                Assert.Equal("original", await File.ReadAllTextAsync(exe));
                Assert.Empty(Directory.GetDirectories(profile, ".rusttext-dotnet-update-*"));

                // A missing installation is a local I/O error, even when the network is also unavailable.
                File.Delete(exe);
                await Assert.ThrowsAsync<FileNotFoundException>(() => CallAsync(window, "HandleUpdateAsync", release, true));

                async Task CheckFallbackAsync(Task operation)
                {
                    await HeadlessTests.WaitForAsync(() => operation.IsCompleted || window.OwnedWindows.Count > 0);
                    if (operation.IsCompleted) await operation;
                    var error = Assert.IsType<Window>(Assert.Single(window.OwnedWindows));
                    Assert.Contains(error.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Скачать вручную с GitHub"));
                    error.Close();
                    await operation;
                }
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(window);
            }
        });

    [Fact]
    public async Task ConnectionResetDuringCancellationRemainsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new InterruptedResponseHandler(false, true, cancellation.Cancel));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UpdateService.CheckVersionAsync("1.0.0", client, cancellation.Token));
    }

    private sealed class InterruptedResponseHandler(bool interruptChecksum, bool resetConnection, Action? beforeFailure = null)
        : HttpMessageHandler
    {
        public int Interruptions { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var completeArchive = interruptChecksum && request.RequestUri!.AbsolutePath.EndsWith(".zip", StringComparison.Ordinal);
            if (!completeArchive) Interruptions++;
            HttpContent content = completeArchive ? new ByteArrayContent(new byte[123])
                : new StreamContent(new InterruptedStream(resetConnection, beforeFailure));
            content.Headers.ContentLength = 123;
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }

    private sealed class InterruptedStream(bool resetConnection, Action? beforeFailure) : MemoryStream([42])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return base.ReadAsync(buffer, cancellationToken);
            beforeFailure?.Invoke();
            if (resetConnection) throw new IOException("Connection reset", new SocketException((int)SocketError.ConnectionReset));
            throw new HttpIOException(HttpRequestError.ResponseEnded);
        }
    }

    [Fact]
    public Task UpdateSettingsShowNewReleaseAndRestoreDismissedNoticeOnlyAfterManualCheck() =>
        HeadlessTests.RunAsync(async _ =>
        {
            var release = new UpdateRelease("99.0.0", "v99.0.0",
                new Uri("https://github.com/Illson/RustText/releases/tag/v99.0.0"),
                new Uri("https://github.com/Illson/RustText/releases/download/v99.0.0/RustText.NET-win-x64.zip"),
                null, 123, new string('a', 64));
            var window = new MainWindow([])
            {
                FetchUpdateVersion = (_, _) => Task.FromResult(new UpdateCheckResult(release.Version, release))
            };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
                var banner = window.FindControl<Border>("UpdateNotice")!;
                for (var pass = 0; pass < 2; pass++)
                {
                    var show = CallAsync(window, "ShowSettingsAsync");
                    await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
                    var dialog = window.OwnedWindows.OfType<Window>().Single();
                    SelectSection(dialog, "SettingsSectionUpdates");
                    Assert.False(banner.IsVisible);
                    var hint = FindControl<TextBlock>(dialog, "SettingsUpdateHint");
                    Assert.False(hint.IsVisible);
                    FindControl<Button>(dialog, "SettingsCheckUpdates").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("Доступна новая версия", FindControl<TextBlock>(dialog, "SettingsUpdateStatus").Text);
                    Assert.Equal(release.Version, FindControl<TextBlock>(dialog, "SettingsLatestVersion").Text);
                    Assert.True(hint.IsVisible);
                    Assert.True(banner.IsVisible);
                    Assert.Empty(dialog.OwnedWindows);
                    dialog.Width = dialog.MinWidth;
                    await HeadlessTests.WaitForAsync(() => dialog.Bounds.Width == dialog.MinWidth);
                    dialog.UpdateLayout();
                    foreach (var id in new[] { "SettingsUpdateHistory", "SettingsManualDownload" })
                    {
                        var button = FindControl<Button>(dialog, id);
                        var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), dialog)!.Value.X;
                        Assert.InRange(right, 1, dialog.ClientSize.Width);
                    }
                    dialog.Close();
                    await show;
                    window.FindControl<Button>("UpdateNoticeDismiss")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(window);
            }
        });

    [Fact]
    public Task RetriedSettingsReadAppliesSavedLanguageToTheOpenWindow() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { Language = "en" });
        var culture = CultureInfo.CurrentUICulture;
        var language = Ui.Language;
        MainWindow? window = null;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru-RU");
            using (File.Open(Path.Combine(storage.RootDirectory, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var startup = typeof(Program).GetMethod("InitializeLanguage", BindingFlags.Static | BindingFlags.NonPublic)!;
                Assert.Null(startup.Invoke(null, [storage]));
                Assert.Equal("ru", Ui.Language);
            }

            window = await OpenWorkspaceAsync();
            Assert.Equal("en", Ui.Language);
            Assert.Contains(window.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>(), item => Header(item) == "_Tools");
            Assert.Equal("Find in text", ((TextBox)Field(window, "_searchInput")).PlaceholderText);
        }
        finally
        {
            if (window is { IsVisible: true }) await CloseAsync(window);
            CultureInfo.CurrentUICulture = culture;
            Ui.Initialize(language);
        }
    });

    [Theory]
    [InlineData(false, false, "Untitled")]
    [InlineData(true, false, "Без имени")]
    [InlineData(false, true, "Без имени")]
    public Task LanguagePreviewUpdatesSearchTitlesWithoutReplacingResults(
        bool confirmBeforeSearch, bool confirmAfterSearch, string expectedTitle) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { Language = "ru" });
        var window = await OpenWorkspaceAsync();
        try
        {
            typeof(MainWindow).GetMethod("NewTab", Private)!.Invoke(window, ["\nneedle Без имени"]);
            var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
            var label = (TextBlock)tab.GetType().GetProperty("Label")!.GetValue(tab)!;
            async Task ConfirmTitleAsync()
            {
                var rename = CallAsync(window, "RenameTabAsync", tab);
                var prompt = Assert.Single(window.OwnedWindows);
                await HeadlessTests.WaitForAsync(() => prompt.GetVisualDescendants().OfType<TextBox>().Any());
                Assert.Equal("Без имени", Assert.Single(prompt.GetVisualDescendants().OfType<TextBox>()).Text);
                prompt.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "OK"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await rename;
            }

            if (confirmBeforeSearch) await ConfirmTitleAsync();
            typeof(MainWindow).GetMethod("OpenSearchPanel", Private)!.Invoke(window, [false]);
            ((TextBox)Field(window, "_searchInput")).Text = "needle";
            await CallAsync(window, "FindAsync");
            var results = (ListBox)Field(window, "_searchResults");
            var item = Assert.Single(results.Items.OfType<ListBoxItem>());
            results.SelectedItem = item;
            Assert.Equal("Без имени · 2: needle Без имени", item.Content);
            if (confirmAfterSearch) await ConfirmTitleAsync();

            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            FindControl<ComboBox>(dialog, "SettingsLanguage").SelectedItem = "English";
            Assert.Same(item, results.SelectedItem);
            Assert.Equal(expectedTitle, label.Text);
            Assert.Equal($"{expectedTitle} · 2: needle Без имени", item.Content);
            dialog.Close();
            await show;
            Assert.Same(item, results.SelectedItem);
            Assert.Equal("Без имени · 2: needle Без имени", item.Content);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (window.IsVisible) await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Theory]
    [InlineData(false, "Имя рабочего пространства должно содержать от 1 до 80 печатных символов.",
        "Workspace names must contain 1 to 80 printable characters.")]
    [InlineData(true, "Укажите один видимый символ или эмодзи.", "Enter one visible character or emoji.")]
    public Task WorkspaceValidationFollowsLanguagePreviewAndCancellation(
        bool invalidSymbol, string russian, string english) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { Language = "ru" });
        var space = await new WorkspaceCatalogStore(profile).CreateAsync("Second");
        var window = await OpenWorkspaceAsync();
        MainWindow? other = null;
        try
        {
            await CallAsync(window, "OpenWorkspaceWindowAsync", space.Id);
            other = window.FindOtherWindow()!;
            await HeadlessTests.WaitForAsync(() => (bool)Field(other, "_restoreFinished"));
            var create = CallAsync(other, "ShowCreateWorkspaceAsync");
            await HeadlessTests.WaitForAsync(() => other.OwnedWindows.Any(d => d.IsVisible));
            var prompt = Assert.Single(other.OwnedWindows);
            if (invalidSymbol)
            {
                FindControl<TextBox>(prompt, "WorkspaceNameInput").Text = "Project";
                FindControl<TextBox>(prompt, "WorkspaceSymbolInput").Text = "AB";
            }
            prompt.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Создать"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var error = Assert.Single(prompt.GetVisualDescendants().OfType<TextBlock>(),
                label => label.IsVisible && label.Text?.StartsWith(russian, StringComparison.Ordinal) == true);
            Assert.Equal(russian, error.Text);

            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var settings = Assert.Single(window.OwnedWindows);
            FindControl<ComboBox>(settings, "SettingsLanguage").SelectedItem = "English";
            Assert.Equal(english, error.Text);
            settings.Close();
            await show;
            Assert.Equal(russian, error.Text);
            prompt.Close();
            await create;
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (other is { IsVisible: true })
            {
                foreach (var dialog in other.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(other);
            }
            if (window.IsVisible) await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Theory]
    [InlineData(null, null, "Имя рабочего пространства должно содержать от 1 до 80 печатных символов.",
        "Workspace names must contain 1 to 80 printable characters.")]
    [InlineData("AB", null, "Укажите один видимый символ или эмодзи.", "Enter one visible character or emoji.")]
    [InlineData(null, "#GG1122", "Цвет должен быть задан в формате #RRGGBB.", "Use the #RRGGBB color format.")]
    public Task WorkspaceValidationStatusFollowsLanguagePreviewAndCancellation(
        string? symbol, string? color, string russian, string english) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { Language = "ru" });
        var catalog = new WorkspaceCatalogStore(profile);
        var space = await catalog.CreateAsync("Project");
        var window = await OpenWorkspaceAsync();
        try
        {
            Func<Task> command = symbol is null && color is null
                ? () => catalog.RenameAsync(space.Id, " ")
                : () => catalog.CreateAsync("Copy", symbol: symbol, color: color);
            await CallAsync(window, "GuardAsync", command);
            var status = window.FindControl<TextBlock>("StatusText")!;
            Assert.Equal(russian, status.Text);

            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var settings = Assert.Single(window.OwnedWindows);
            FindControl<ComboBox>(settings, "SettingsLanguage").SelectedItem = "English";
            Assert.Equal(english, status.Text);
            settings.Close();
            await show;
            Assert.Equal(russian, status.Text);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (window.IsVisible) await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Fact]
    public Task DefaultWorkspaceRemainsDistinctFromUserNameDuringLanguagePreview() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var user = await new WorkspaceCatalogStore(profile).CreateAsync("Default");
        await storage.SaveSettingsAsync(new UserSettings
        {
            Language = "ru", WorkspaceStartupMode = WorkspaceStartupMode.Specific, StartupWorkspaceId = user.Id
        });
        var window = await OpenWorkspaceAsync();
        try
        {
            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            SelectSection(dialog, "SettingsSectionWorkspaces");
            var spaces = FindControl<ComboBox>(dialog, "SettingsStartupWorkspace");
            var selected = Assert.IsType<WorkspaceEntry>(spaces.SelectedItem);
            Assert.Equal(user.Id, selected.Id);
            SelectSection(dialog, "SettingsSectionEditor");
            FindControl<ComboBox>(dialog, "SettingsLanguage").SelectedItem = "English";
            SelectSection(dialog, "SettingsSectionWorkspaces");
            Assert.Same(selected, spaces.SelectedItem);
            await WaitForCaptionAsync("Default");
            spaces.SelectedItem = spaces.Items.OfType<WorkspaceEntry>()
                .Single(item => item.Id == WorkspaceCatalogStore.DefaultWorkspaceId);
            await WaitForCaptionAsync("Default · RustText");
            dialog.Close();
            await show;
            Assert.Equal("ru", Ui.Language);
            Assert.Equal(user.Id, (await storage.LoadSettingsAsync()).StartupWorkspaceId);
            Assert.Equal("Default", selected.Name);

            Task WaitForCaptionAsync(string caption) => HeadlessTests.WaitForAsync(() =>
                spaces.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == caption));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (window.IsVisible) await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Fact]
    public Task LanguageChangesImmediatelyAndCanBeSavedCancelledOrReset() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var window = await OpenWorkspaceAsync();
        try
        {
            await ChooseLanguageAsync("Как в Windows", "English", "SettingsSave");
            var saved = await storage.LoadSettingsAsync();
            Assert.Equal("en", saved.Language);
            var menu = window.FindControl<Menu>("TopMenu")!;
            Assert.Contains(menu.Items.OfType<MenuItem>(), item => Header(item) == "_Tools");
            Assert.Equal("Close window", AutomationProperties.GetName(window.FindControl<Button>("CaptionClose")!));
            Assert.Equal("Line 42", Ui.Format($"Строка {42}"));
            Assert.Equal("Default", WorkspaceCatalog.CreateDefault().Workspaces.Single().DisplayName);
            Assert.Equal("По умолчанию", WorkspaceCatalog.CreateDefault().Workspaces.Single().Name);
            await ChooseLanguageAsync("English", "Русский", "SettingsCancel");
            Assert.Contains(menu.Items.OfType<MenuItem>(), item => Header(item) == "_Tools");
            Assert.Equal("en", (await storage.LoadSettingsAsync()).Language);
            await ChooseLanguageAsync("English", "Same as Windows", "SettingsSave");
            Assert.Equal(Ui.Resolve(null, CultureInfo.CurrentUICulture), Ui.Language);
            Assert.Null((await storage.LoadSettingsAsync()).Language);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (window.IsVisible) await CloseAsync(window);
            Ui.Initialize("ru");
        }

        async Task ChooseLanguageAsync(string before, string after, string button)
        {
            var showSettings = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>().Any(d => d.IsVisible));
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            var language = FindControl<ComboBox>(dialog, "SettingsLanguage");
            Assert.Equal(before, language.SelectedItem);
            Assert.Equal([Ui.Text("Как в Windows"), "Русский", "English"], language.Items.Cast<string>().Take(3));
            language.SelectedItem = after;
            if (after != "Same as Windows")
            {
                var english = after == "English";
                Assert.Equal(english ? "Settings" : "Настройки", dialog.Title);
                Assert.Equal(dialog.Title, FindControl<TextBlock>(dialog, "DialogChromeTitle").Text);
                Assert.Equal(english ? "Save" : "Сохранить", FindControl<Button>(dialog, "SettingsSave").Content);
                Assert.Equal(english ? "Show toolbar" : "Показывать панель инструментов",
                    FindControl<CheckBox>(dialog, "SettingsShowToolbar").Content);
                Assert.Equal(english ? "Show spaces and tabs" : "Показывать пробелы и табуляцию",
                    FindControl<CheckBox>(dialog, "SettingsShowWhitespace").Content);
                Assert.Equal(english ? "Only in selected text" : "Только в выделенном тексте",
                    FindControl<CheckBox>(dialog, "SettingsWhitespaceOnlyInSelection").Content);
                Assert.Equal(english ? "File history" : "История файлов", window.FindControl<TextBlock>("StatusText")!.Text);
                Assert.Equal(english ? "Find in text" : "Найти в тексте", ((TextBox)Field(window, "_searchInput")).PlaceholderText);
                SelectSection(dialog, "SettingsSectionDraftArchive");
                Assert.Equal(english ? "5 hours" : "5 часов", FindControl<ComboBox>(dialog, "DraftArchiveAfterPreset").SelectedItem);
            }
            FindControl<Button>(dialog, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;
        }
    });

    [Fact]
    public Task PasswordRetryUsesCurrentLanguageAndPreservesTheLiteralHint() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { Language = "ru" });
        var window = await OpenWorkspaceAsync();
        try
        {
            const string original = "Неверный пароль или зашифрованный файл повреждён.";
            var error = Ui.Text(original);
            var apply = typeof(MainWindow).GetMethod("ApplyLanguage", Private)!;
            apply.Invoke(window, ["en"]);
            var retry = CallAsync(window, "AskEncryptionPasswordAsync", false, original, error);
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            var labels = dialog.GetVisualDescendants().OfType<TextBlock>().ToArray();
            var warning = Assert.Single(labels, block => block.Text == "Wrong password or damaged encrypted file.");
            Assert.Contains(labels, block => block.Text?.EndsWith("\n" + original, StringComparison.Ordinal) == true);
            apply.Invoke(window, ["ru"]);
            Assert.Equal(original, warning.Text);
            dialog.Close();
            await retry;
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Fact]
    public Task LanguagePreviewKeepsDocumentsSearchAndPendingSettingsAcrossWindows() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { Language = "ru", ShowToolbar = true });
        var space = await new WorkspaceCatalogStore(profile).CreateAsync("Сохранить");
        var path = Path.Combine(profile, "Сохранить");
        await File.WriteAllTextAsync(path, "Сохранить");
        var window = await OpenWorkspaceAsync(path);
        MainWindow? other = null;
        try
        {
            await CallAsync(window, "OpenWorkspaceWindowAsync", space.Id);
            other = window.FindOtherWindow()!;
            await HeadlessTests.WaitForAsync(() => (bool)Field(other, "_restoreFinished"));
            var editor = window.GetVisualDescendants().OfType<TextEditor>().Single();
            editor.Document.Insert(editor.Document.TextLength, "!");
            editor.Select(0, 9);
            ClickToolbar(window, FindControl<Button>(window, "ToolbarFind"));
            var search = (TextBox)Field(window, "_searchInput");
            Assert.Equal("Сохранить", search.Text);

            var ask = CallAsync(other, "AskEncryptionPasswordAsync", true, "", null);
            await HeadlessTests.WaitForAsync(() => other.OwnedWindows.Any(d => d.IsVisible));
            var confirm = other.OwnedWindows.OfType<Window>().Single();
            var warning = Assert.Single(confirm.GetVisualDescendants().OfType<TextBlock>(),
                label => label.Text?.Contains("черновики будут удалены", StringComparison.Ordinal) == true);
            var originalWarning = warning.Text;
            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Any(d => d.IsVisible));
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            var size = FindControl<TextBox>(dialog, "SettingsFontSize");
            size.Text = "23";
            await CallAsync(other, "ShowSettingsPageAsync", true);
            Assert.True(FindControl<ListBoxItem>(dialog, "SettingsSectionUpdates").IsSelected);
            SelectSection(dialog, "SettingsSectionEditor");
            Assert.Equal("23", FindControl<TextBox>(dialog, "SettingsFontSize").Text);
            var language = FindControl<ComboBox>(dialog, "SettingsLanguage");
            language.SelectedItem = "Deutsch";
            language.SelectedItem = "English";
            Assert.Contains("drafts will be removed from history", warning.Text);
            Assert.EndsWith("Do not include secrets.", warning.Text);
            Assert.Equal("23", size.Text);
            Assert.Equal("Save (Ctrl+S)", ToolTip.GetTip(FindControl<Button>(window, "ToolbarSave")));
            Assert.Contains(other.FindControl<Menu>("TopMenu")!.Items.OfType<MenuItem>(), item => Header(item) == "_Tools");
            Assert.Equal("Workspaces · Сохранить", AutomationProperties.GetName(other.FindControl<MenuItem>("WorkspaceMenuButton")!));
            Assert.Equal("Сохранить — RustText", window.Title);
            Assert.Equal("ru", (await storage.LoadSettingsAsync()).Language);
            dialog.Close();
            await show;

            Assert.Equal(originalWarning, warning.Text);
            confirm.Close();
            await ask;
            AssertToolsMenuEntries(other);
            Assert.Equal("Сохранить (Ctrl+S)", ToolTip.GetTip(FindControl<Button>(window, "ToolbarSave")));
            Assert.Equal("Сохранить", search.Text);
            Assert.Same(editor, window.GetVisualDescendants().OfType<TextEditor>().Single());
            Assert.Equal("Сохранить!", editor.Text);
            editor.Undo();
            Assert.Equal("Сохранить", editor.Text);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            if (other is { IsVisible: true })
            {
                foreach (var dialog in other.OwnedWindows.ToArray()) dialog.Close();
                await CloseAsync(other);
            }
            if (window.IsVisible) await CloseAsync(window);
            Ui.Initialize("ru");
        }
    });

    [Fact]
    public Task SettingsSidebarKeepsDraftEditsAcrossSectionsAndSavesOnce() => HeadlessTests.RunAsync(async profile =>
    {
        var namedWorkspace = await new WorkspaceCatalogStore(profile).CreateAsync("Project logs");
        var window = await OpenWorkspaceAsync();
        try
        {
            AssertToolsMenuEntries(window);

            var showSettings = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
            var dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");

            Assert.True(FindControl<ListBoxItem>(dialog, "SettingsSectionEditor").IsSelected);

            SelectSection(dialog, "SettingsSectionDraftArchive");
            var archivePreset = FindControl<ComboBox>(dialog, "DraftArchiveAfterPreset");
            Assert.Equal(1, archivePreset.SelectedIndex);
            archivePreset.SelectedIndex = 5;
            var retentionPreset = FindControl<ComboBox>(dialog, "DraftArchiveRetentionPreset");
            Assert.Equal(2, retentionPreset.SelectedIndex);
            retentionPreset.SelectedIndex = 5;
            var archiveCount = FindControl<TextBox>(dialog, "DraftArchiveAfterCount");
            var archiveUnit = FindControl<ComboBox>(dialog, "DraftArchiveAfterUnit");
            var retentionCount = FindControl<TextBox>(dialog, "DraftArchiveRetentionCount");
            var retentionUnit = FindControl<ComboBox>(dialog, "DraftArchiveRetentionUnit");
            Assert.True(archiveCount.IsVisible);
            Assert.True(archiveUnit.IsVisible);
            Assert.True(retentionCount.IsVisible);
            Assert.True(retentionUnit.IsVisible);
            archiveCount.Text = "12";
            archiveUnit.SelectedIndex = 0;
            retentionCount.Text = "3";
            retentionUnit.SelectedIndex = 1;

            SelectSection(dialog, "SettingsSectionWorkspaces");
            var startupMode = FindControl<ComboBox>(dialog, "SettingsWorkspaceStartupMode");
            startupMode.SelectedIndex = 1;
            var startupWorkspace = FindControl<ComboBox>(dialog, "SettingsStartupWorkspace");
            startupWorkspace.SelectedItem = startupWorkspace.Items.OfType<WorkspaceEntry>()
                .Single(entry => entry.Name == namedWorkspace.Name);

            SelectSection(dialog, "SettingsSectionDraftArchive");
            Assert.Equal("12", FindControl<TextBox>(dialog, "DraftArchiveAfterCount").Text);
            Assert.Equal(0, FindControl<ComboBox>(dialog, "DraftArchiveAfterUnit").SelectedIndex);
            Assert.Equal("3", FindControl<TextBox>(dialog, "DraftArchiveRetentionCount").Text);
            Assert.Equal(1, FindControl<ComboBox>(dialog, "DraftArchiveRetentionUnit").SelectedIndex);

            SelectSection(dialog, "SettingsSectionEditor");
            var fontSize = FindControl<TextBox>(dialog, "SettingsFontSize");
            fontSize.Text = "19";

            SelectSection(dialog, "SettingsSectionTabs");
            FindControl<TextBox>(dialog, "SettingsMaxTabRows").Text = "4";
            var closeTabOnDoubleClick = FindControl<CheckBox>(dialog, "SettingsCloseTabOnDoubleClick");
            Assert.True(closeTabOnDoubleClick.IsChecked);
            closeTabOnDoubleClick.IsChecked = false;

            SelectSection(dialog, "SettingsSectionUpdates");
            var autoUpdates = FindControl<CheckBox>(dialog, "SettingsAutoUpdates");
            var mirror = FindControl<CheckBox>(dialog, "SettingsUseUpdateMirror");
            Assert.True(mirror.IsChecked);
            mirror.IsChecked = false;
            var expectedAutoUpdates = autoUpdates.IsChecked != true;
            autoUpdates.IsChecked = expectedAutoUpdates;

            SelectSection(dialog, "SettingsSectionFilesVersions");
            var largeFiles = FindControl<ComboBox>(dialog, "SettingsLargeFiles");
            largeFiles.SelectedIndex = 1;

            FindControl<Button>(dialog, "SettingsSave")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;

            var saved = await StorageService.OpenForTesting(profile).LoadSettingsAsync();
            Assert.Equal(19, saved.FontSize);
            Assert.Equal(4, saved.MaxTabRows);
            Assert.False(saved.CloseTabOnDoubleClick);
            Assert.Equal(expectedAutoUpdates, saved.AutoCheckUpdates);
            Assert.False(saved.UseUpdateMirror);
            Assert.True(saved.OpenLargeFilesAsLog);
            Assert.Equal(WorkspaceStartupMode.Specific, saved.WorkspaceStartupMode);
            Assert.Equal(namedWorkspace.Id, saved.StartupWorkspaceId);
            Assert.Equal(12, saved.ArchiveClosedDraftAfterMinutes);
            Assert.Equal(21, saved.ArchivedDraftRetentionDays);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task DraftTabSettingDefaultsOnExplainsUndoAndPersists() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"untitled_tab_limit\":12}");
        var window = await OpenWorkspaceAsync();
        try
        {
            var showSettings = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
            var dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");
            SelectSection(dialog, "SettingsSectionDraftArchive");
            var flag = FindControl<CheckBox>(dialog, "SettingsDraftOnExternalRefresh");
            Assert.True(flag.IsChecked);
            var hint = Assert.IsType<string>(ToolTip.GetTip(flag));
            Assert.Contains("Ctrl+Z", hint);
            Assert.Contains("Ctrl+Y", hint);
            Assert.Contains("вкладку-черновик", hint);
            flag.IsChecked = false;
            FindControl<Button>(dialog, "SettingsSave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;
            Assert.False((await storage.LoadSettingsAsync()).CreateDraftOnExternalRefresh);

            var reopened = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
            dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");
            SelectSection(dialog, "SettingsSectionDraftArchive");
            Assert.False(FindControl<CheckBox>(dialog, "SettingsDraftOnExternalRefresh").IsChecked);
            dialog.Close();
            await reopened;
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(null, true)]
    [InlineData(2, false)]
    public Task TabRowSettingAcceptsOneOrUnlimited(int? savedLimit, bool enableUnlimited) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        if (savedLimit is { } value)
            await storage.SaveSettingsAsync(new UserSettings { MaxTabRows = value });
        else
            await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"untitled_tab_limit\":12}");
        var window = await OpenWorkspaceAsync();
        try
        {
            var showSettings = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
            var dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");
            SelectSection(dialog, "SettingsSectionTabs");
            var limit = FindControl<TextBox>(dialog, "SettingsMaxTabRows");
            var unlimited = FindControl<CheckBox>(dialog, "SettingsUnlimitedTabRows");
            var save = FindControl<Button>(dialog, "SettingsSave");
            Assert.Equal((savedLimit ?? 1).ToString(CultureInfo.CurrentCulture), limit.Text);
            Assert.True(limit.IsEnabled);
            Assert.Same(limit.Parent, unlimited.Parent);
            Assert.True(Grid.GetColumn(unlimited) > Grid.GetColumn(limit));

            limit.Text = "0";
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dialog.IsVisible);
            Assert.Equal(savedLimit ?? 1, (await storage.LoadSettingsAsync()).MaxTabRows);

            if (!enableUnlimited) limit.Text = "1";
            unlimited.IsChecked = enableUnlimited;
            Assert.Equal(!enableUnlimited, limit.IsEnabled);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;
            Assert.Equal(enableUnlimited ? 0 : 1, (await storage.LoadSettingsAsync()).MaxTabRows);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(null, -1)]
    [InlineData(-1, 0)]
    [InlineData(42, 200)]
    public Task WorkspaceHistorySettingAcceptsCountsOrUnlimited(int? savedLimit, int newLimit) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        if (savedLimit is { } value)
            await storage.SaveSettingsAsync(new UserSettings { WorkspaceHistoryLimit = value });
        var window = await OpenWorkspaceAsync();
        try
        {
            var showSettings = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
            var dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");
            SelectSection(dialog, "SettingsSectionWorkspaces");
            var limit = FindControl<TextBox>(dialog, "SettingsWorkspaceHistoryLimit");
            var unlimited = FindControl<CheckBox>(dialog, "SettingsUnlimitedWorkspaceHistory");
            var save = FindControl<Button>(dialog, "SettingsSave");
            Assert.Equal(savedLimit >= 0 ? savedLimit.Value.ToString(CultureInfo.CurrentCulture) : "10", limit.Text);
            Assert.Equal(savedLimit == -1, unlimited.IsChecked);
            Assert.Equal(savedLimit != -1, limit.IsEnabled);

            unlimited.IsChecked = false;
            limit.Text = "201";
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dialog.IsVisible);
            Assert.Equal(savedLimit ?? 10, (await storage.LoadSettingsAsync()).WorkspaceHistoryLimit);

            unlimited.IsChecked = newLimit == -1;
            Assert.Equal(newLimit >= 0, limit.IsEnabled);
            if (newLimit >= 0) limit.Text = newLimit.ToString(CultureInfo.CurrentCulture);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;
            Assert.Equal(newLimit, (await storage.LoadSettingsAsync()).WorkspaceHistoryLimit);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task SettingsSidebarCancelDiscardsPendingChanges() => HeadlessTests.RunAsync(async profile =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            var storage = StorageService.OpenForTesting(profile);
            var original = await storage.LoadSettingsAsync();
            var showSettings = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
                .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
            var dialog = window.OwnedWindows.OfType<Window>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");

            SelectSection(dialog, "SettingsSectionEditor");
            FindControl<TextBox>(dialog, "SettingsFontSize").Text = "21";
            FindControl<CheckBox>(dialog, "SettingsShowToolbar").IsChecked = true;
            var selection = FindControl<CheckBox>(dialog, "SettingsWhitespaceOnlyInSelection");
            Assert.False(selection.IsEnabled);
            FindControl<CheckBox>(dialog, "SettingsShowWhitespace").IsChecked = true;
            Assert.True(selection.IsEnabled);
            selection.IsChecked = true;
            FindControl<Button>(dialog, "SettingsCancel")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;

            var saved = await storage.LoadSettingsAsync();
            Assert.Equal(original.FontSize, saved.FontSize);
            Assert.False(saved.ShowToolbar);
            Assert.False(saved.ShowWhitespace);
            Assert.False(saved.WhitespaceOnlyInSelection);
            Assert.False(Toolbar(window).IsVisible);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task WhitespaceMarkersFollowSelectedRangesWithoutEditingTheDocument() => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "a b\tc d\ne\tf";
        var path = Path.Combine(profile, "whitespace.txt");
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            var view = editor.TextArea.TextView;
            var overlay = Assert.Single(view.Layers.OfType<EditorSelection>());
            (int Dots, int Arrows) Markers()
            {
                window.UpdateLayout();
                view.EnsureVisualLines();
                var drawing = new DrawingGroup();
                using (var context = drawing.Open()) overlay.Render(context);
                var shapes = drawing.Children.OfType<GeometryDrawing>().ToArray();
                return (shapes.Count(shape => (shape.Brush as ISolidColorBrush)?.Color == FocusTheme.Muted.Color && shape.GetBounds().Width > 0),
                    shapes.Count(shape => (shape.Pen?.Brush as ISolidColorBrush)?.Color == FocusTheme.Muted.Color && shape.GetBounds().Width > 0) / 3);
            }

            Assert.Equal((0, 0), Markers());
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsShowWhitespace", enabled: true);
            Assert.Equal(WhitespaceMode.All, window.GetValue(WhitespaceMarkers.ModeProperty));
            Assert.Equal((2, 2), Markers());
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsWhitespaceOnlyInSelection", enabled: true);
            Assert.Equal((0, 0), Markers());
            editor.Select(1, 2);
            Assert.Equal((1, 0), Markers());
            editor.Select(3, 1);
            Assert.Equal((0, 1), Markers());
            Assert.Equal("\t", editor.SelectedText);
            var multi = Assert.Single(view.BackgroundRenderers.OfType<MultiCaretEditing>());
            multi.SelectMatches([new(2, 1), new(5, 5), new(9, 10)]);
            Assert.Equal((1, 1), Markers());
            editor.TextArea.ClearSelection();
            Assert.Equal((0, 0), Markers());
            Assert.Equal(text, editor.Text);
            Assert.False(editor.CanUndo);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task WhitespaceSettingsPersistBothFlagsAndKeepTheSelectionPreferenceWhenDisabled() => HeadlessTests.RunAsync(async _ =>
    {
        var window = await OpenWorkspaceAsync();
        try
        {
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsShowWhitespace", enabled: true);
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsWhitespaceOnlyInSelection", enabled: true);
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsShowWhitespace", enabled: false);
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsShowWhitespace", enabled: true);
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsWhitespaceOnlyInSelection", enabled: false);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ToolbarVisibilityIsSavedAndAppliedAcrossWindows() => HeadlessTests.RunAsync(async profile =>
    {
        var space = await new WorkspaceCatalogStore(profile).CreateAsync("Toolbar workspace");
        var storage = StorageService.OpenForTesting(profile);
        var window = await OpenWorkspaceAsync();
        MainWindow? other = null;
        try
        {
            await CallAsync(window, "OpenWorkspaceWindowAsync", space.Id);
            other = window.FindOtherWindow()!;
            await HeadlessTests.WaitForAsync(() => (bool)Field(other, "_restoreFinished"));
            Assert.False(Toolbar(window).IsVisible);
            Assert.False(Toolbar(other).IsVisible);
            var originalTop = WorkspaceTop(window);

            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsShowToolbar", enabled: true);
            Assert.True(Toolbar(window).IsVisible);
            Assert.True(Toolbar(other).IsVisible);
            Assert.True(WorkspaceTop(window) > originalTop);
            Assert.True((await storage.LoadSettingsAsync()).ShowToolbar);

            await CloseAsync(other);
            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            Assert.True(Toolbar(window).IsVisible);
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionEditor", "SettingsShowToolbar", enabled: false);
            Assert.False(Toolbar(window).IsVisible);
            Assert.Equal(originalTop, WorkspaceTop(window));
            Assert.False((await storage.LoadSettingsAsync()).ShowToolbar);
        }
        finally
        {
            if (other is { IsVisible: true }) await CloseAsync(other);
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Fact]
    public Task ToolbarSplitCommandsAreIndependentOfTabSplitButtonVisibility() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"show_toolbar\":true}");
        var path = Path.Combine(profile, "split.txt");
        await File.WriteAllTextAsync(path, "example");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            window.Width = window.MinWidth;
            AssertTabSplitButtons(window, visible: true);

            ClickToolbar(window, FindControl<Button>(window, "ToolbarSplitAcross"));
            var across = Assert.Single(window.GetVisualDescendants().OfType<GridSplitter>());
            Assert.Equal(GridResizeDirection.Columns, across.ResizeDirection);

            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionTabs", "SettingsShowTabSplitButtons", enabled: false);
            AssertTabSplitButtons(window, visible: false);

            ClickToolbar(window, FindControl<Button>(window, "ToolbarSplitBelow"));
            var below = Assert.Single(window.GetVisualDescendants().OfType<GridSplitter>(),
                splitter => splitter.ResizeDirection == GridResizeDirection.Rows);
            Assert.Equal(2, Grid.GetColumn(Assert.IsAssignableFrom<Grid>(below.Parent)));
            AssertTabSplitButtons(window, visible: false);

            await CallAsync(window, "ShowHomeAsync");
            var splitAcross = FindControl<Button>(window, "ToolbarSplitAcross");
            var splitBelow = FindControl<Button>(window, "ToolbarSplitBelow");
            Assert.False(splitAcross.IsEnabled);
            Assert.False(splitBelow.IsEnabled);
            window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "К вкладкам"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(splitAcross.IsEnabled);
            Assert.True(splitBelow.IsEnabled);

            await CloseAsync(window);
            window = await OpenWorkspaceAsync();
            AssertTabSplitButtons(window, visible: false);
            await ChangeSettingsCheckBoxAsync(window, "SettingsSectionTabs", "SettingsShowTabSplitButtons", enabled: true);
            AssertTabSplitButtons(window, visible: true);
        }
        finally
        {
            if (window.IsVisible) await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("ToolbarSplitAcross", "ToolbarSplitBelow")]
    [InlineData("ToolbarSplitBelow", "ToolbarSplitAcross")]
    public Task RepeatedToolbarSplitsFillTheWorkspace(string firstSplit, string repeatedSplit) =>
        HeadlessTests.RunAsync(async profile =>
        {
            await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
            var path = Path.Combine(profile, "split.txt");
            await File.WriteAllTextAsync(path, "example");
            var window = await OpenWorkspaceAsync(path);
            try
            {
                ClickToolbar(window, FindControl<Button>(window, firstSplit));
                var button = FindControl<Button>(window, repeatedSplit);
                ClickToolbar(window, button);
                ClickToolbar(window, button);
                window.UpdateLayout();

                Assert.Equal(4, window.GetVisualDescendants().OfType<WorkspaceTabs>().Count());
                var splitters = window.GetVisualDescendants().OfType<GridSplitter>().ToArray();
                Assert.Equal(3, splitters.Length);
                foreach (var splitter in splitters)
                {
                    var split = Assert.IsAssignableFrom<Grid>(splitter.Parent);
                    var first = split.Children[0].Bounds;
                    var second = split.Children[2].Bounds;
                    var divider = splitter.Bounds;
                    var vertical = splitter.ResizeDirection == GridResizeDirection.Rows;
                    Assert.Equal(default, first.TopLeft);
                    Assert.True(first.Width > 0 && first.Height > 0);
                    Assert.True(second.Width > 0 && second.Height > 0);
                    // Avalonia can round adjacent bounds independently.
                    Assert.InRange(vertical ? divider.Top - first.Bottom : divider.Left - first.Right, -1, 1);
                    Assert.InRange(vertical ? second.Top - divider.Bottom : second.Left - divider.Right, -1, 1);
                    Assert.InRange(vertical ? split.Bounds.Height - second.Bottom : split.Bounds.Width - second.Right, -1, 1);
                }
            }
            finally { await CloseAsync(window); }
        });

    [Theory]
    [InlineData("ToolbarSplitAcross")]
    [InlineData("ToolbarSplitBelow")]
    public Task ToolbarSplitKeepsTypingInTheMovedEditor(string command) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
        var first = Path.Combine(profile, "first.txt");
        var second = Path.Combine(profile, "second.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        var window = await OpenWorkspaceAsync(first, second);
        try
        {
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal("second", editor.Text);
            editor.CaretOffset = editor.Text.Length;
            Assert.True(editor.TextArea.Focus());

            var button = FindControl<Button>(window, command);
            window.UpdateLayout();
            await HeadlessTests.WaitForAsync(() =>
                button.TranslatePoint(new Rect(button.Bounds.Size).Center, window) is { } point
                && window.InputHitTest(point) is Visual hit && (hit == button || button.IsVisualAncestorOf(hit)));
            ClickToolbar(window, button);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

            Assert.Single(window.GetVisualDescendants().OfType<GridSplitter>());
            Assert.Same(editor.TextArea, window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("!");
            Assert.Equal("second!", editor.Text);
            Assert.Contains(window.GetVisualDescendants().OfType<TextEditor>(), other => other.Text == "first");
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task ToolbarCommandsUseTheActiveDocument() => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
        var path = Path.Combine(profile, "toolbar.txt");
        await File.WriteAllTextAsync(path, "example");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            window.Width = window.MinWidth;
            var editor = window.GetVisualDescendants().OfType<TextEditor>().Single();
            var undo = FindControl<Button>(window, "ToolbarUndo");
            var redo = FindControl<Button>(window, "ToolbarRedo");
            var cut = FindControl<Button>(window, "ToolbarCut");
            Assert.False(undo.IsEnabled);
            Assert.False(cut.IsEnabled);

            editor.Select(0, 3);
            Assert.True(cut.IsEnabled);
            ClickToolbar(window, cut);
            Assert.Equal("mple", editor.Text);
            Assert.Equal("exa", await window.Clipboard!.TryGetTextAsync());
            ClickToolbar(window, FindControl<Button>(window, "ToolbarPaste"));
            await HeadlessTests.WaitForAsync(() => editor.Text == "example");
            Assert.Same(editor.TextArea, window.FocusManager!.GetFocusedElement());

            ClickToolbar(window, undo);
            Assert.Equal("mple", editor.Text);
            Assert.True(redo.IsEnabled);
            ClickToolbar(window, redo);
            Assert.Equal("example", editor.Text);

            var wrap = FindControl<ToggleButton>(window, "ToolbarWordWrap");
            var wrapped = editor.WordWrap;
            Assert.Equal(wrapped, wrap.IsChecked);
            ClickToolbar(window, wrap);
            Assert.Equal(!wrapped, wrap.IsChecked);
            Assert.Equal(!wrapped, editor.WordWrap);
            var fontSize = editor.FontSize;
            ClickToolbar(window, FindControl<Button>(window, "ToolbarZoomIn"));
            Assert.Equal(fontSize + 1, editor.FontSize);

            editor.Document.Insert(editor.Document.TextLength, "!");
            editor.CaretOffset = 3;
            ClickToolbar(window, FindControl<Button>(window, "ToolbarSave"));
            var status = window.FindControl<TextBlock>("StatusText")!;
            await HeadlessTests.WaitForAsync(() => status.Text == $"Сохранено · {path}");
            Assert.Equal("example!", await File.ReadAllTextAsync(path));
            Assert.Same(editor.TextArea, window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("typing ");
            Assert.Equal("exatyping mple!", editor.Text);
            editor.Undo();

            editor.Select(0, 3);
            ClickToolbar(window, FindControl<Button>(window, "ToolbarFind"));
            var search = Assert.IsType<TextBox>(Field(window, "_searchInput"));
            Assert.Equal("exa", search.Text);
            Assert.True(search.IsFocused);

            ClickToolbar(window, FindControl<Button>(window, "ToolbarNew"));
            Assert.False(undo.IsEnabled);
            Assert.False(redo.IsEnabled);
            ClickToolbar(window, FindControl<Button>(window, "ToolbarClose"));
            await HeadlessTests.WaitForAsync(() => undo.IsEnabled);

            var logPath = Path.Combine(profile, "toolbar.log");
            await File.WriteAllTextAsync(logPath, "[INFO] example");
            await CallAsync(window, "OpenPathAsync", logPath, true, null);
            window.UpdateLayout();
            var log = Assert.Single(window.GetVisualDescendants().OfType<LogView>());
            await log.InitialPageLoad;
            log.VisibleLogText.Focus();
            log.VisibleLogText.SelectionStart = 0;
            log.VisibleLogText.SelectionEnd = 6;
            Assert.False(cut.IsEnabled);
            Assert.False(FindControl<Button>(window, "ToolbarPaste").IsEnabled);
            Assert.False(FindControl<Button>(window, "ToolbarSave").IsEnabled);
            ClickToolbar(window, FindControl<Button>(window, "ToolbarCopy"));
            Assert.Equal("[INFO]", await window.Clipboard!.TryGetTextAsync());
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData("ToolbarZoomIn")]
    [InlineData("ToolbarWordWrap")]
    public Task ToolbarMouseCommandsKeepTypingFocus(string automationId) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
        var path = Path.Combine(profile, "focus.txt");
        await File.WriteAllTextAsync(path, "example");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            editor.Document.Insert(editor.Document.TextLength, "!");
            editor.CaretOffset = 3;
            Assert.True(editor.TextArea.Focus());

            ClickToolbar(window, FindControl<Button>(window, automationId));
            Assert.Same(editor.TextArea, window.FocusManager!.GetFocusedElement());
            window.KeyTextInput("typing ");
            Assert.Equal("exatyping mple!", editor.Text);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ToolbarCloseReturnsKeyboardFocusToTheNextDocument(bool useKeyboard) => HeadlessTests.RunAsync(async profile =>
    {
        await StorageService.OpenForTesting(profile).SaveSettingsAsync(new UserSettings { ShowToolbar = true });
        var paths = new[] { "first.txt", "second.txt", "third.txt" }.Select(name => Path.Combine(profile, name)).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, Path.GetFileName(path));
        var window = await OpenWorkspaceAsync(paths);
        try
        {
            var tabs = Assert.Single(window.GetVisualDescendants().OfType<WorkspaceTabs>());
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal("third.txt", editor.Text);
            Assert.True(editor.TextArea.Focus());
            var close = FindControl<Button>(window, "ToolbarClose");
            window.UpdateLayout();
            if (useKeyboard)
            {
                Assert.True(FindControl<Button>(window, "ToolbarSaveAs").Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "");
                window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "");
                Assert.True(close.IsFocused);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            }
            else
            {
                ClickToolbar(window, close);
            }
            await HeadlessTests.WaitForAsync(() => tabs.Items.Count == 2);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

            var next = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal("second.txt", next.Text);
            Assert.Same(next.TextArea, window.FocusManager!.GetFocusedElement());
            var expected = next.Text.Insert(next.CaretOffset, " ");
            window.KeyTextInput(" ");
            Assert.Equal(expected, next.Text);
            Assert.Equal(2, tabs.Items.Count);
        }
        finally { await CloseAsync(window); }
    });

    private static void ClickToolbar(MainWindow window, Button button)
    {
        Assert.True(button.IsEffectivelyEnabled);
        window.UpdateLayout();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        Assert.True(window.ClientSize.Width > point.X);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void AssertTabSplitButtons(MainWindow window, bool visible)
    {
        var groups = window.GetVisualDescendants().OfType<WorkspaceTabs>().ToArray();
        Assert.NotEmpty(groups);
        foreach (var tabs in groups)
        {
            var buttons = Assert.IsAssignableFrom<Panel>(tabs.HeaderActions).Children.OfType<Button>();
            foreach (var glyph in new[] { "│", "─" })
                Assert.Equal(visible, Assert.Single(buttons, button => Equals(button.Content, glyph)).IsVisible);
            Assert.DoesNotContain(buttons, button => AutomationProperties.GetName(button) == "Найти");
        }
    }

    private static async Task ChangeSettingsCheckBoxAsync(MainWindow window, string section, string id, bool enabled)
    {
        var showSettings = CallAsync(window, "ShowSettingsAsync");
        await HeadlessTests.WaitForAsync(() => window.OwnedWindows.OfType<Window>()
            .Any(dialog => AutomationProperties.GetAutomationId(dialog) == "SettingsDialog"));
        var dialog = window.OwnedWindows.OfType<Window>()
            .Single(item => AutomationProperties.GetAutomationId(item) == "SettingsDialog");
        try
        {
            SelectSection(dialog, section);
            var flag = FindControl<CheckBox>(dialog, id);
            Assert.Equal(!enabled, flag.IsChecked);
            flag.IsChecked = enabled;
            FindControl<Button>(dialog, "SettingsSave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showSettings;
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    private static Border Toolbar(MainWindow window) => window.FindControl<Border>("ToolbarHost")!;

    private static double WorkspaceTop(MainWindow window)
    {
        window.UpdateLayout();
        return window.FindControl<ContentControl>("WorkspaceHost")!.Bounds.Top;
    }

    private static void AssertToolsMenuEntries(MainWindow window)
    {
        var menu = window.FindControl<Menu>("TopMenu")!;
        var tools = menu.Items.OfType<MenuItem>().Single(item => Header(item) == "_Инструменты");
        var rootEntries = tools.Items.OfType<MenuItem>().Select(Header).ToArray();
        var history = tools.Items.OfType<MenuItem>().Single(item => Header(item) == "История и черновики");
        var historyEntries = history.Items.OfType<MenuItem>().Select(Header).ToArray();

        Assert.Equal(1, rootEntries.Count(label => label == "Настройки…"));
        Assert.Equal(1, historyEntries.Count(label => label == "Архив черновиков…"));
        Assert.DoesNotContain("Архив черновиков…", rootEntries);
        Assert.DoesNotContain("Черновики и архив…", historyEntries);
    }

    private static void SelectSection(Window dialog, string automationId)
    {
        var section = FindControl<ListBoxItem>(dialog, automationId);
        section.IsSelected = true;
        Assert.True(section.IsSelected);
    }

    private static T FindControl<T>(Window window, string automationId) where T : Control =>
        window.GetVisualDescendants().OfType<T>()
            .Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    private static string Header(MenuItem item) => item.Header switch
    {
        TextBlock text => text.Text ?? string.Empty,
        _ => Convert.ToString(item.Header, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static async Task<MainWindow> OpenWorkspaceAsync(params string[] paths)
    {
        var window = new MainWindow(paths);
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }

    private static Task CallAsync(MainWindow window, string name, params object?[] args) =>
        (Task)typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args)!;

    private static object Field(MainWindow window, string name) =>
        typeof(MainWindow).GetField(name, Private)!.GetValue(window)!;
}
