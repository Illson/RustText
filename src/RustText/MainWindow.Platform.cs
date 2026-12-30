using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Authentication;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

public partial class MainWindow
{
    private UpdateRelease? _availableUpdate;
    internal Func<string, CancellationToken, Task<UpdateCheckResult>>? FetchUpdateVersion { get; init; }
    internal Func<UpdateRelease, string, CancellationToken, Task<StagedUpdate>>? StageUpdate { get; init; }

    private bool UseUpdateMirror() => Settings.UseUpdateMirror;

    private static string CurrentUpdateVersion => typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
    private static string ExecutablePath => Environment.ProcessPath ?? throw new IOException(Ui.Text("Путь программы недоступен."));
    internal static TimeSpan AutomaticUpdateCheckInterval => TimeSpan.FromHours(1);

    internal static bool ShouldRunAutomaticUpdateCheck(bool enabled, bool isWindows, string? profileOverride) =>
        enabled && isWindows && string.IsNullOrWhiteSpace(profileOverride);

    internal static bool ShouldPresentBackgroundUpdate(UpdateRelease? release, string? dismissedVersion) =>
        release is not null && release.Version != dismissedVersion;

    internal static bool ShouldInstallBackgroundUpdate(bool manual, bool isWindowsServer, string version, string? rolledBackVersion) =>
        !manual && isWindowsServer && version != rolledBackVersion;

    private bool AutomaticUpdateChecksEnabled => ShouldRunAutomaticUpdateCheck(
        Settings.AutoCheckUpdates, OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("RUSTTEXT_PROFILE_DIR"));

    private void SynchronizeAutomaticUpdateTimer(bool runImmediately, bool forceImmediateCheck = false)
    {
        var timer = _workspace.AutomaticUpdateTimer;
        if (!AutomaticUpdateChecksEnabled)
        {
            timer?.Stop();
            _workspace.AutomaticUpdateTimer = null;
            return;
        }

        if (timer is null)
        {
            var workspace = _workspace;
            timer = new DispatcherTimer { Interval = AutomaticUpdateCheckInterval };
            timer.Tick += (_, _) =>
            {
                var owner = workspace.Windows
                    .Where(window => !window._closed && !window._closing && window._restoreFinished)
                    .OrderBy(window => window._windowId == WorkspaceCatalogStore.PrimaryWindowId ? 0 : 1)
                    .FirstOrDefault();
                if (owner is null)
                {
                    return;
                }

                owner.Run(() => owner.CheckUpdatesAsync(manual: false));
            };
            _workspace.AutomaticUpdateTimer = timer;
            timer.Start();
        }

        if (runImmediately && (forceImmediateCheck || !_workspace.AutomaticUpdateStartupCheckAttempted))
        {
            _workspace.AutomaticUpdateStartupCheckAttempted = true;
            Run(() => CheckUpdatesAsync(manual: false));
        }
    }

    private void ShowKnownUpdate()
    {
        var release = _workspace.KnownUpdate;
        UpdateNoticePresent(ShouldPresentBackgroundUpdate(release, _workspace.DismissedUpdateVersion) ? release : null);
    }

    private async Task RegisterAssociationsAsync(Window owner)
    {
        if (!OperatingSystem.IsWindows()) return;

        var extensions = await ChooseFileAssociationsAsync(owner, FileAssociations.ReadSelectedExtensions());
        if (extensions is null) return;
        FileAssociations.RegisterAndOpenDefaultAppsSettings(ExecutablePath, extensions, Settings.Language);
        SetStatus(Ui.Text("Выберите приложение по умолчанию в параметрах Windows."));
    }

    internal static async Task<IReadOnlySet<string>?> ChooseFileAssociationsAsync(Window owner, IReadOnlySet<string> selected)
    {
        var choices = FileAssociations.SupportedExtensions.Select(extension =>
            (Extension: extension, Control: new CheckBox { Content = extension, IsChecked = selected.Contains(extension) })).ToArray();
        var list = new WrapPanel { ItemSpacing = 12 };
        foreach (var (_, control) in choices) list.Children.Add(control);
        var body = DialogPanel(new TextBlock
        {
            Text = Ui.Combine(
                Ui.Text("Отметьте форматы, для которых хотите назначить RustText. Подтвердите выбор в параметрах Windows. "),
                Ui.Text("Эта команда регистрирует запущенную копию RustText. Если RustText уже назначен, Windows будет открывать файлы в этой копии. "),
                Ui.Text("Снятие галочки не меняет уже назначенное приложение; RustText остаётся в меню «Открыть с помощью».")),
            TextWrapping = TextWrapping.Wrap
        }, list);
        var dialog = Dialog(Ui.Text("Открытие файлов в Windows"), body, 490);
        body.Children.Add(Row(FocusButton(Button(Ui.Text("Отмена"), () => dialog.Close(false))),
            FocusButton(Button(Ui.Text("Сохранить и открыть параметры"), () => dialog.Close(true)), primary: true)));

        return await dialog.ShowDialog<bool>(owner)
            ? choices.Where(choice => choice.Control.IsChecked == true).Select(choice => choice.Extension)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
    }

    private void RevealTab(WorkTab tab)
    {
        if (tab.Path is { } path)
        {
            Run(() => ExplorerReveal.SelectFileAsync(path));
        }
    }

    private VersionHistory VersionStore() => VersionHistory.OpenDefault(Settings.VersionFileLimitBytes, Settings.VersionTotalLimitBytes);

    private async Task CaptureVersionIfEnabledAsync(string path, TextEncodingKind? encoding, FileStamp expectedStamp,
        CancellationToken token)
    {
        // Read committed settings after any queued writes from other windows, without holding
        // the settings gate while reading the source file. Failed writes leave the previous settings in effect.
        var settings = await ReadCommittedSettingsAsync(token);
        if (!settings.SavesVersionsFor(path)) return;
        var store = VersionHistory.OpenDefault(settings.VersionFileLimitBytes, settings.VersionTotalLimitBytes);
        await store.CaptureExpectedAsync(path, encoding, expectedStamp, token);
    }

    private async Task<string?> CaptureVersionAsync(string path, TextEncodingKind? encoding, FileStamp expectedStamp)
    {
        try
        {
            await CaptureVersionIfEnabledAsync(path, encoding, expectedStamp, _lifetime.Token);
            return null;
        }
        catch (Exception error) when (IsUserError(error))
        {
            return error.Message;
        }
    }

    private Task ShowVersionsAsync() => ShowTabVersionsAsync(ActiveTab);

    private bool CanShowVersions(WorkTab tab) => IsOpenTab(tab) && !tab.IsTransient
        && !tab.Loading && !tab.CheckingSession && !tab.Saving && !tab.Closing && tab.Path is not null && tab.Editor is not null;

    private async Task ShowTabVersionsAsync(WorkTab? active)
    {
        if (active is not { Path: { } path, Editor: { } editor } || !CanShowVersions(active)) return;

        var versions = VersionStore();
        var items = await versions.ListAsync(path, _lifetime.Token);
        if (!CanShowVersions(active) || !SamePath(path, active.Path) || !ReferenceEquals(active.Editor, editor)) return;
        var list = new ListBox { MinHeight = 110, MaxHeight = 230 };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var dialogToken = lifetime.Token;
        using var versionGate = new SemaphoreSlim(1);
        var pendingActions = new List<Task>();
        // Keep only nearby snapshots. The file and history limits can be much larger than the visible list.
        var cache = new Dictionary<VersionSnapshot, LoadedVersion>();
        var recentSnapshots = new List<VersionSnapshot>(3);
        for (var index = 0; index < items.Count; index++)
        {
            var version = items[index];
            var when = DateTimeOffset.FromUnixTimeMilliseconds(version.CapturedMillis).LocalDateTime;
            var source = version.IsLegacy ? " · Rust" : string.Empty;
            var encoding = version.Encoding is { } value ? $" · {value}" : Ui.Text(" · кодировка неизвестна");
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
            var title = new TextBlock
            {
                Text = Ui.Format($"{when:g} · {version.Bytes:N0} байт{encoding}{source}"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var added = new TextBlock { Foreground = FocusTheme.Success, Text = "—" };
            var removed = new TextBlock { Foreground = FocusTheme.Danger, Text = "—" };
            Grid.SetColumn(added, 1);
            Grid.SetColumn(removed, 2);
            row.Children.Add(title);
            row.Children.Add(added);
            row.Children.Add(removed);
            var item = new ListBoxItem
            {
                Content = row, Tag = version, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
            };
            if (index + 1 < items.Count && version.Encoding.HasValue && items[index + 1].Encoding.HasValue)
            {
                var previous = items[index + 1];
                var computed = false;
                CancellationTokenSource? visible = null;
                item.AttachedToVisualTree += (_, _) => RunDialogAction(async () =>
                {
                    if (computed || visible is not null) return;
                    using var pending = CancellationTokenSource.CreateLinkedTokenSource(dialogToken);
                    visible = pending;
                    try
                    {
                        var counts = await CountChangesAsync(version, previous, pending.Token);
                        if (pending.IsCancellationRequested) return;
                        computed = true;
                        if (counts is not { } change) return;
                        var approximation = change.Exact ? "" : "≈";
                        added.Text = $"{approximation}+{LineNumbers.Format(change.Added)}";
                        removed.Text = $"{approximation}−{LineNumbers.Format(change.Removed)}";
                        AutomationProperties.SetName(added, Ui.Format($"Добавлено строк: {change.Added:N0}"));
                        AutomationProperties.SetName(removed, Ui.Format($"Удалено строк: {change.Removed:N0}"));
                    }
                    catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
                    catch (Exception error) when (IsUserError(error))
                    {
                        ToolTip.SetTip(row, error.Message);
                        computed = true;
                    }
                    finally
                    {
                        if (ReferenceEquals(visible, pending)) visible = null;
                    }
                });
                item.DetachedFromVisualTree += (_, _) =>
                {
                    visible?.Cancel();
                    visible = null;
                };
            }
            list.Items.Add(item);
        }

        var preview = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, MinHeight = 220, MaxHeight = 360,
            PlaceholderText = Ui.Text("Выберите снимок"), FontFamily = editor.FontFamily
        };
        var hexHint = new TextBlock
        {
            Text = Ui.Text("Кодировка снимка неизвестна. Первые байты в HEX:\n\n"),
            TextWrapping = TextWrapping.Wrap, IsVisible = false
        };
        var compare = new CheckBox { Content = Ui.Text("Подсветить отличия от текущего текста"), IsEnabled = false };
        var diffLegend = new TextBlock
        {
            Text = Ui.Text("«+» — только в текущем тексте, «−» — только в версии. Номер у «−» взят из версии, остальные — из текущего текста."),
            TextWrapping = TextWrapping.Wrap, IsVisible = false
        };
        var diffPreview = new TextBlock { FontFamily = editor.FontFamily, TextWrapping = TextWrapping.Wrap };
        var diffScroll = new ScrollViewer
        {
            Content = diffPreview, MinHeight = 220, MaxHeight = 360, Focusable = true, IsVisible = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        string? displayedDiffText = null;
        void RefreshVersionPreview()
        {
            var showDiff = compare.IsChecked == true && displayedDiffText is not null;
            preview.IsVisible = !showDiff;
            diffLegend.IsVisible = showDiff;
            diffScroll.IsVisible = showDiff;
            if (showDiff)
            {
                RenderVersionDiff(diffPreview, VersionDiff.Compare(editor.Text, displayedDiffText!));
                diffScroll.ScrollToHome();
            }
        }
        compare.IsCheckedChanged += (_, _) => RefreshVersionPreview();
        var body = DialogPanel(new TextBlock { Text = path, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
            list, compare, diffLegend, hexHint, preview, diffScroll);
        var dialog = Dialog(Ui.Text("Версии файла"), body, 760);
        dialog.Closed += (_, _) => lifetime.Cancel();
        var restoreButton = Button(Ui.Text("Восстановить в редакторе"), () => RunDialogAction(RestoreVersionAsync));
        restoreButton.IsEnabled = false;
        list.SelectionChanged += (_, _) => RunDialogAction(async () =>
        {
            restoreButton.IsEnabled = compare.IsEnabled = false;
            displayedDiffText = null;
            hexHint.IsVisible = false;
            preview.Text = null;
            RefreshVersionPreview();
            if (list.SelectedItem is not ListBoxItem { Tag: VersionSnapshot selected } item) return;
            await versionGate.WaitAsync(dialogToken);
            LoadedVersion loaded;
            try { loaded = await ReadVersionAsync(selected, dialogToken); }
            finally { versionGate.Release(); }
            if (dialogToken.IsCancellationRequested || !ReferenceEquals(list.SelectedItem, item)) return;
            preview.Text = loaded.Format is { Ending: not LineEndingKind.Lf } previewFormat
                ? DocumentFiles.RestoreLineEndingMap(loaded.Text, previewFormat.Ending, loaded.Endings)
                : loaded.Text;
            if (loaded.Format is not null)
            {
                displayedDiffText = loaded.Text;
                restoreButton.IsEnabled = compare.IsEnabled = true;
                RefreshVersionPreview();
                return;
            }
            compare.IsChecked = false;
            hexHint.IsVisible = true;
        });

        void RunDialogAction(Func<Task> action)
        {
            if (dialogToken.IsCancellationRequested) return;
            pendingActions.RemoveAll(task => task.IsCompleted);
            pendingActions.Add(GuardAsync(async () =>
            {
                try { await action(); }
                catch (OperationCanceledException) when (dialogToken.IsCancellationRequested) { }
            }));
        }

        // All reads and cache changes run under versionGate.
        async Task<LoadedVersion> ReadVersionAsync(VersionSnapshot version, CancellationToken token)
        {
            if (!cache.TryGetValue(version, out var loaded))
            {
                var bytes = await versions.ReadAsync(path, version, token);
                loaded = await Task.Run(() =>
                {
                    if (version.Encoding is { } encoding)
                    {
                        try
                        {
                            var snapshot = DocumentFiles.DecodeSnapshot(bytes, encoding);
                            return new LoadedVersion(snapshot.Text,
                                EditorFileFormat.From(snapshot.Encoding, snapshot.Ending, snapshot.Endings), snapshot.Endings);
                        }
                        catch (InvalidDataException) { }
                    }
                    return new LoadedVersion(Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 256))), null);
                }, token);
                cache.Add(version, loaded);
            }
            recentSnapshots.Remove(version);
            recentSnapshots.Add(version);
            if (recentSnapshots.Count > 3)
            {
                cache.Remove(recentSnapshots[0]);
                recentSnapshots.RemoveAt(0);
            }
            return loaded;
        }

        async Task<(int Added, int Removed, bool Exact)?> CountChangesAsync(VersionSnapshot version, VersionSnapshot previous,
            CancellationToken token)
        {
            await versionGate.WaitAsync(token);
            LoadedVersion current, older;
            try
            {
                current = await ReadVersionAsync(version, token);
                older = await ReadVersionAsync(previous, token);
            }
            finally { versionGate.Release(); }
            if (current.Format is null || older.Format is null) return null;
            return await Task.Run(() =>
            {
                VersionDiff.Compare(current.Text, older.Text, out var counts);
                return counts;
            }, token);
        }

        async Task RestoreVersionAsync()
        {
            if (list.SelectedItem is ListBoxItem { Tag: VersionSnapshot selected } && CanShowVersions(active))
            {
                await versionGate.WaitAsync(dialogToken);
                LoadedVersion loaded;
                try { loaded = await ReadVersionAsync(selected, dialogToken); }
                finally { versionGate.Release(); }
                if (loaded.Format is not { } format)
                    throw new IOException(Ui.Text("Кодировка старой версии неизвестна. Выберите другую версию."));
                var revision = active.Revision;
                var expected = active.Stamp ?? throw new IOException(Ui.Text("Перечитайте исходный файл перед восстановлением."));
                if (await DocumentFiles.GetStampAsync(path, dialogToken) != expected)
                {
                    throw new IOException(Ui.Text("Исходный файл изменился на диске. Откройте его заново."));
                }

                await versionGate.WaitAsync(dialogToken);
                try
                {
                    await CaptureVersionIfEnabledAsync(path, active.DiskEncoding ?? active.Encoding, expected, dialogToken);
                }
                finally { versionGate.Release(); }
                if (await DocumentFiles.GetStampAsync(path, dialogToken) != expected || active.Revision != revision)
                {
                    throw new IOException(Ui.Text("Файл или текст изменились во время восстановления."));
                }

                if (dialogToken.IsCancellationRequested || !CanShowVersions(active) ||
                    !SamePath(path, active.Path) || !ReferenceEquals(active.Editor, editor)) return;
                DocumentFormatHistory.For(editor.Document, active.Format).Restore(loaded.Text, format);
                dialog.Close();
                SetStatus(Ui.Text("Версия восстановлена в редакторе. Ctrl+S сохранит её на диск."));
            }
        }
        body.Children.Add(Row(FocusButton(restoreButton, primary: true), FocusButton(Button(Ui.Text("Лимиты…"), () => Run(ShowSettingsAsync)))));
        try { await dialog.ShowDialog(this); }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(pendingActions);
        }
    }

    private sealed record LoadedVersion(string Text, EditorFileFormat? Format, ImmutableArray<LineEndingKind> Endings = default);

    private static void RenderVersionDiff(TextBlock target, IReadOnlyList<VersionDiffLine> lines)
    {
        var numberWidth = LineNumbers.Format(lines.Max(line => line.LineNumber ?? 0)).Length;
        (string Text, IBrush Foreground) FormatLine(VersionDiffLine line)
        {
            var (marker, foreground) = line.Kind switch
            {
                VersionDiffKind.Added => ("+ ", FocusTheme.Success),
                VersionDiffKind.Removed => ("− ", FocusTheme.Danger),
                VersionDiffKind.Info => ("· ", FocusTheme.Warning),
                _ => ("  ", FocusTheme.Muted)
            };
            var text = line.LineNumber is { } number
                ? $"{marker}{LineNumbers.Format(number).PadLeft(numberWidth)} │ {line.Text}"
                : Ui.Combine(marker, line.Text);
            return (text, foreground);
        }

        var inlines = target.Inlines ??= new InlineCollection();
        inlines.Clear();
        foreach (var line in lines)
        {
            var (text, foreground) = FormatLine(line);
            inlines.Add(new Run(text) { Foreground = foreground });
            inlines.Add(new LineBreak());
        }
    }

    private async Task SaveDraftCopyAsync(string sourcePath)
    {
        using var item = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Ui.Text("Сохранить копию черновика"), SuggestedFileName = Ui.Text("черновик.txt"), FileTypeChoices = [TextFiles]
        });
        if (item?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        EncryptedTabFile.EnsurePlaintextTarget(path);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".rusttext-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var input = File.OpenRead(sourcePath))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await input.CopyToAsync(output, _lifetime.Token);
                await output.FlushAsync(_lifetime.Token);
                output.Flush(true);
            }

            _lifetime.Token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            SetStatus(Ui.Format($"Копия сохранена · {path}"));
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static bool IsUpdateConnectionError(Exception error) =>
        error is HttpRequestException or HttpIOException or AuthenticationException or TimeoutException;

    private void SetUpdateCheckInProgress(bool value)
    {
        _workspace.UpdateCheckInProgress = value;
        foreach (var window in _workspace.Windows)
            window.UpdateNoticeDetails.IsEnabled = !value;
        _workspace.RefreshUpdateSettings?.Invoke();
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (_workspace.UpdateCheckInProgress || _workspace.UpdateHandling || !manual && !AutomaticUpdateChecksEnabled)
        {
            return;
        }

        var checking = Ui.Text("Проверка обновлений…");
        SetUpdateCheckInProgress(true);
        if (manual)
        {
            SetStatus(checking);
        }

        UpdateCheckResult? result = null;
        try
        {
            result = await (FetchUpdateVersion is { } fetch
                ? fetch(CurrentUpdateVersion, _lifetime.Token)
                : UpdateService.CheckVersionAsync(CurrentUpdateVersion, _lifetime.Token, UseUpdateMirror));
            if (manual) await _closeAttempt;
            if (result.AvailableUpdate?.FromMirror == true && !UseUpdateMirror()) return;
            if (_closed || _closing)
            {
                return;
            }

            if (!manual && !AutomaticUpdateChecksEnabled) return;
            _workspace.LastUpdateCheck = (DateTime.Now, result, false);
            var release = result.AvailableUpdate;
            if (!manual && !ShouldPresentBackgroundUpdate(release, _workspace.DismissedUpdateVersion))
            {
                if (release is not null) _workspace.KnownUpdate = release;
                else PresentUpdate(null);
            }
            else
            {
                if (manual) _workspace.DismissedUpdateVersion = null;
                PresentUpdate(release);
            }
            if (manual && StatusText.Text == Ui.TranslateLabel(checking))
            {
                SetStatus(release is null ? UpdateResultLabel(result) : null);
            }
            if (release is not null && ShouldInstallBackgroundUpdate(manual, UpdateService.IsWindowsServer,
                release.Version, UpdateService.RolledBackUpdateVersion))
            {
                await HandleUpdateAsync(release, automatic: true);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or AuthenticationException || IsUserError(error))
        {
            if (manual) await _closeAttempt;
            if (result is null && !_closed && !_closing && (manual || AutomaticUpdateChecksEnabled))
                _workspace.LastUpdateCheck = (DateTime.Now, null, IsUpdateTlsError(error));
            if (!manual) return;
            if (!IsUpdateConnectionError(error)) throw;
            await ShowUpdateConnectionErrorAsync(error, checking, inlineInSettings: true);
        }
        finally
        {
            SetUpdateCheckInProgress(false);
        }
    }

    private void PresentUpdate(UpdateRelease? release)
    {
        _workspace.KnownUpdate = release;
        if (release is null) _workspace.DismissedUpdateVersion = null;
        foreach (var window in _workspace.Windows.Where(window => !window._closed))
            window.UpdateNoticePresent(release);
    }

    private void UpdateNoticePresent(UpdateRelease? release)
    {
        _availableUpdate = release;
        UpdateNoticeDetails.IsEnabled = !_workspace.UpdateCheckInProgress;
        UpdateNoticeText.Text = release is null ? null : Ui.Format($"Обновление {release.Version}");
        SetUpdateHint(release is not null && release.Version == UpdateService.RolledBackUpdateVersion
            ? Ui.Text("После сбоя восстановлена предыдущая версия. Повторите установку вручную.") : null);
        AutomationProperties.SetName(UpdateNoticeDetails, UpdateNoticeText.Text ?? Ui.Text("Проверить обновления"));
        UpdateNotice.IsVisible = release is not null;
    }

    private void SetUpdateHint(string? reason)
    {
        var action = Ui.Text("Что нового и скачать обновление");
        var hint = reason is null ? action : Ui.Combine(reason, "\n", action);
        ToolTip.SetTip(UpdateNoticeDetails, hint);
        AutomationProperties.SetHelpText(UpdateNoticeDetails, hint);
    }

    private void ExplainAutomaticUpdateFailure(UpdateRelease release, string reason)
    {
        foreach (var window in _workspace.Windows)
            if (!window._closed && window._availableUpdate?.Version == release.Version)
                window.SetUpdateHint(reason);
    }

    private void DismissUpdateNotice()
    {
        if (_workspace.KnownUpdate is { } release)
            _workspace.DismissedUpdateVersion = release.Version;
        foreach (var window in _workspace.Windows.Where(window => !window._closed))
            window.UpdateNoticePresent(null);
        _workspace.RefreshUpdateSettings?.Invoke();
    }

    private void UpdateNoticeDismissClicked(object? sender, RoutedEventArgs e) => DismissUpdateNotice();

    private void UpdateNoticeDetailsClicked(object? sender, RoutedEventArgs e) => Run(OpenUpdateNoticeAsync);

    private Task ShowReleaseHistoryAsync() => ShowUpdateDialogAsync(this, null);

    private Task OpenUpdateNoticeAsync() => !_workspace.UpdateCheckInProgress && _availableUpdate is { } release
        ? HandleUpdateAsync(release, automatic: false) : Task.CompletedTask;

    private async Task HandleUpdateAsync(UpdateRelease release, bool automatic)
    {
        if (_workspace.UpdateHandling) return;
        if (automatic && _workspace.Windows.Where(window => !window._closed)
            .Select(window => window.UpdateRestartBlocker(automatic)).FirstOrDefault(reason => reason is not null) is { } blocker)
        {
            ExplainAutomaticUpdateFailure(release, blocker);
            return;
        }

        _workspace.UpdateHandling = true;
        _workspace.RefreshUpdateSettings?.Invoke();
        try
        {
            var downloading = Ui.Text("Скачивание и проверка архива…");
            if (!automatic)
            {
                if (!await ShowUpdateDialogAsync(this, release))
                {
                    DismissUpdateNotice();
                    return;
                }

                UpdateNotice.IsVisible = false;
                SetStatus(downloading);
            }

            StagedUpdate stage;
            try
            {
                if (release.FromMirror && !UseUpdateMirror()) return;
                stage = await (StageUpdate is { } stageUpdate
                    ? stageUpdate(release, ExecutablePath, _lifetime.Token)
                    : UpdateService.StageAsync(release, ExecutablePath, _lifetime.Token, UseUpdateMirror));
            }
            catch (Exception error) when (!automatic && IsUpdateConnectionError(error))
            {
                await _closeAttempt;
                await ShowUpdateConnectionErrorAsync(error, downloading);
                return;
            }
            await using (stage)
            {
                if (automatic && (_closed || _closing || !AutomaticUpdateChecksEnabled)) return;
                await RestartForUpdateAsync(() => UpdateService.ApplyStagedAsync(stage, ExecutablePath, _lifetime.Token), automatic);
            }
        }
        catch (Exception error) when (automatic && (IsUserError(error) || IsUpdateConnectionError(error)))
        {
            // Do not surface exception messages containing local paths or signed download URLs.
            var detail = error switch
            {
                _ when IsUpdateTlsError(error) => SecureConnectionMessage,
                HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
                HttpRequestException request => request.HttpRequestError.ToString(),
                System.ComponentModel.Win32Exception native => $"Win32 {native.NativeErrorCode}",
                _ => $"{error.GetType().Name} (0x{error.HResult:X8})"
            };
            ExplainAutomaticUpdateFailure(release, Ui.Format($"Не удалось установить обновление: {detail}"));
            if (!IsUpdateConnectionError(error)) throw;
        }
        finally
        {
            _workspace.UpdateHandling = false;
            _workspace.RefreshUpdateSettings?.Invoke();
            if (!_closed && !_closing)
            {
                UpdateNotice.IsVisible = _availableUpdate is not null;
            }
        }
    }

    private string? UpdateRestartBlocker(bool automatic)
    {
        if (!_restoreFinished || _closing || _workspaceSwitchPending || _closedTabRestoreOperations > 0 || OwnedWindows.Count != 0
            || LoadedWorkspaceTabs().Any(tab => tab.Saving || tab.Loading || tab.Closing || tab.Log?.HasPendingEdit == true))
            return Ui.Text("Завершите операции во всех окнах и сохраните или отмените правки страницы перед обновлением.");

        if (_workspace.UnavailableSessions.Contains(WorkspaceCacheKey)
            || _workspaceViews.Values.Any(view => _workspace.UnavailableSessions.Contains(StorageCacheKey(view.Storage))))
            return Ui.Text("Не удалось сохранить сеанс одного из окон. Сохраните открытые документы перед обновлением.");

        // Transient tabs are excluded from the saved session and can have running commands or live captures.
        if (automatic && LoadedWorkspaceTabs().Any(tab => tab.IsTransient))
            return Ui.Text("Закройте временные вкладки перед автоматическим обновлением.");

        return null;
    }

    internal async Task RestartForUpdateAsync(Func<Task> startHelper, bool automatic = false)
    {
        if (!await _workspace.CloseGate.WaitAsync(0))
            throw new IOException(Ui.Text("Дождитесь завершения закрытия окна."));

        var switchGateHeld = false;
        MainWindow? blockedWindow = null;
        MainWindow[] windows = [];
        try
        {
            if (!await _workspace.WorkspaceSwitchGate.WaitAsync(0))
                throw new IOException(Ui.Text("Дождитесь завершения переключения рабочего пространства."));
            switchGateHeld = true;
            windows = _workspace.Windows.Where(window => !window._closed).ToArray();

            foreach (var window in windows)
            {
                if (window.UpdateRestartBlocker(automatic) is { } blocker)
                {
                    if (!automatic) blockedWindow = window;
                    throw new IOException(blocker);
                }
            }

            foreach (var window in windows)
            {
                window.SetClosing(true);
                window.IsEnabled = false;
            }

            try
            {
                foreach (var window in windows)
                    await window.SaveSessionAsync();

                // Assigned windows restore their own checkpoints and retain draft tracking there.
                var restartStores = RestorableAssignedStores(windows);
                foreach (var window in windows)
                    await window.PreserveDetachedDraftsOnCloseAsync(restartStores);

                await startHelper();
            }
            catch
            {
                foreach (var window in windows)
                {
                    window.SetClosing(false);
                    window.IsEnabled = true;
                }
                throw;
            }

            foreach (var window in windows)
                window._restartingForUpdate = true;

            foreach (var window in windows)
            {
                window.CloseWorkspaceContents();
                window.Close();
            }
        }
        finally
        {
            if (switchGateHeld) _workspace.WorkspaceSwitchGate.Release();
            _workspace.CloseGate.Release();
            // Revealing the page uses the normal workspace switch and must reacquire its gate.
            if (blockedWindow is { } owner)
            {
                owner.Activate();
                if (owner._restoreFinished && !owner._closing && !owner._workspaceSwitchPending && owner.OwnedWindows.Count == 0
                    && owner.LoadedWorkspaceTabs().FirstOrDefault(tab => tab.Log?.HasPendingEdit == true) is { } pending)
                    await owner.GuardAsync(() => owner.SelectPendingPageAsync(pending));
            }
        }
    }
}
