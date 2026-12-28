using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class VersionTests
{
    [Fact]
    public async Task SaveBoundary_CapturesOriginalAndCommittedVersions()
    {
        await HeadlessTests.RunAsync(async profilePath =>
        {
            var source = Path.Combine(profilePath, "notes.txt");
            var store = VersionHistory.Open(Path.Combine(profilePath, "dotnet-demo", "versions"), 1024, 4096);
            await File.WriteAllTextAsync(source, "A");
            var originalStamp = await DocumentFiles.GetStampAsync(source);

            await store.CaptureExpectedAsync(source, TextEncodingKind.Utf8, originalStamp);
            var savedStamp = await DocumentFiles.SaveAsync(source, "B", TextEncodingKind.Utf8,
                LineEndingKind.Lf, originalStamp);
            await store.CaptureExpectedAsync(source, TextEncodingKind.Utf8, savedStamp);

            var versions = await store.ListAsync(source);
            Assert.Equal(2, versions.Count);
            Assert.Equal("B", await File.ReadAllTextAsync(source));
            var contents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var version in versions)
            {
                contents.Add(DocumentFiles.DecodeText(await store.ReadAsync(source, version), TextEncodingKind.Utf8));
            }
            Assert.Equal(new[] { "A", "B" }, contents.Order(StringComparer.Ordinal));
        });
    }

    [Fact]
    public async Task SaveAsSnapshotWithUnspecifiedBomlessUtf16EncodingRemainsUnknown()
    {
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "target.txt");
        var bytes = Encoding.Unicode.GetBytes("A\nB");
        await File.WriteAllBytesAsync(path, bytes);
        var store = VersionHistory.Open(Path.Combine(folder.Path, "versions"), 1024, 4096);

        await store.CaptureExpectedAsync(path, null, await DocumentFiles.GetStampAsync(path));

        var snapshot = Assert.Single(await store.ListAsync(path));
        Assert.Null(snapshot.Encoding);
        Assert.Equal(bytes, await store.ReadAsync(path, snapshot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitAndBomDetectedUtf16SnapshotsRemainReadable(bool bigEndian)
    {
        var encoding = new UnicodeEncoding(bigEndian, true, true);
        var kind = bigEndian ? TextEncodingKind.Utf16BigEndian : TextEncodingKind.Utf16LittleEndian;
        var bytes = encoding.GetBytes("A\r\nB");
        byte[] withBom = [.. encoding.GetPreamble(), .. bytes];
        Assert.Equal(kind, DocumentFiles.DetectEncoding(withBom));
        Assert.Equal("A\nB", DocumentFiles.DecodeSnapshot(withBom, kind).Text);
        Assert.Equal("A\nB", DocumentFiles.DecodeSnapshot(bytes, kind).Text);
        byte[] withNul = [.. encoding.GetPreamble(), .. encoding.GetBytes("A\0B")];
        Assert.Throws<InvalidDataException>(() => DocumentFiles.DetectEncoding(withNul));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NulSnapshotShowsHexAndDisablesRestore(bool oldUtf8Label) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "target.txt");
        var bytes = Encoding.Unicode.GetBytes("A\nB");
        await File.WriteAllBytesAsync(path, bytes);
        var store = VersionHistory.OpenDefault();
        await store.CaptureExpectedAsync(path, oldUtf8Label ? TextEncodingKind.Utf8 : null, await DocumentFiles.GetStampAsync(path));
        var stored = Assert.Single(await store.ListAsync(path));
        await File.WriteAllTextAsync(path, "current text");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var dialogTask = CallAsync(window, "ShowVersionsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            list.SelectedItem = Assert.Single(list.Items.OfType<ListBoxItem>(), item => Equals(item.Tag, stored));
            var preview = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            await HeadlessTests.WaitForAsync(() => !string.IsNullOrEmpty(preview.Text));

            var hex = Convert.ToHexString(bytes);
            Assert.Equal(hex, preview.Text);
            var hint = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(),
                label => label.IsVisible && label.Text?.StartsWith("Кодировка снимка неизвестна.", StringComparison.Ordinal) == true);
            var original = hint.Text;
            var selected = list.SelectedItem;
            preview.SelectionStart = 2;
            preview.SelectionEnd = 6;
            Invoke(window, "ApplyLanguage", "en");
            Assert.StartsWith("Unknown snapshot encoding.", hint.Text);
            Assert.Same(selected, list.SelectedItem);
            Assert.Equal(hex, preview.Text);
            Assert.Equal(hex[2..6], preview.SelectedText);
            Invoke(window, "ApplyLanguage", "ru");
            Assert.Equal(original, hint.Text);
            Assert.Same(selected, list.SelectedItem);
            Assert.Equal(hex, preview.Text);
            Assert.Equal(hex[2..6], preview.SelectedText);
            Assert.False(Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>()).IsEnabled);
            var restore = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, "Восстановить в редакторе"));
            Assert.False(restore.IsEnabled);
            Assert.Equal("current text", editor.Text);
            Assert.Equal("current text", await File.ReadAllTextAsync(path));
            dialog.Close();
            await dialogTask;
        }
        finally
        {
            Ui.Initialize("ru");
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task OpenVersionDiffTranslatesInfoWithoutChangingTheSnapshot() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "same.txt");
        const string text = "Отличий нет.";
        await File.WriteAllTextAsync(path, text);
        var store = VersionHistory.OpenDefault();
        await store.CaptureExpectedAsync(path, TextEncodingKind.Utf8, await DocumentFiles.GetStampAsync(path));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var show = CallAsync(window, "ShowVersionsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            list.SelectedItem = Assert.Single(list.Items.OfType<ListBoxItem>());
            var selected = list.SelectedItem;
            var preview = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            var compare = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
            await HeadlessTests.WaitForAsync(() => compare.IsEnabled);
            compare.IsChecked = true;
            dialog.UpdateLayout();
            var diff = dialog.GetVisualDescendants().OfType<TextBlock>()
                .Single(block => block.Text is null && block.Inlines is { Count: > 0 });
            var info = Assert.Single(diff.Inlines!.OfType<Run>());
            Assert.Equal("· Отличий нет.", info.Text);
            Invoke(window, "ApplyLanguage", "en");
            Assert.Equal("· No differences.", info.Text);
            Assert.Same(selected, list.SelectedItem);
            Assert.Equal(text, preview.Text);
            Assert.Equal(text, Read<TextEditor>(ActiveTab(window), "Editor").Text);
            Invoke(window, "ApplyLanguage", "ru");
            Assert.Equal("· Отличий нет.", info.Text);
            dialog.Close();
            await show;
        }
        finally
        {
            Ui.Initialize("ru");
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task SaveWarningsUseTheLanguageSelectedDuringTheWrite() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "note.txt");
        await File.WriteAllTextAsync(path, "a");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var root = StorageService.OpenDefault().RootDirectory;
            await File.WriteAllTextAsync(Path.Combine(root, "versions", "manifest.json"), "{");
            Read<TextEditor>(ActiveTab(window), "Editor").Document.Insert(1, "b");
            var status = window.FindControl<TextBlock>("StatusText")!;
            // The first version capture has already failed when the saved tab is marked clean.
            status.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.TextProperty && Equals(change.NewValue, $"Сохранено · {path}"))
                    Invoke(window, "ApplyLanguage", "en");
            };
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("ab", await File.ReadAllTextAsync(path));
            Assert.Equal("en", Ui.Language);
            Assert.Equal($"Saved · {path}. Could not save version: Version manifest damaged.", status.Text);
        }
        finally
        {
            Ui.Initialize("ru");
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SaveWarningsFollowLanguagePreviewAndCancel(bool alsoBlockRecent) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "Сохранено.txt");
        await File.WriteAllTextAsync(path, "a");
        var store = VersionHistory.OpenDefault();
        await store.CaptureExpectedAsync(path, TextEncodingKind.Utf8, await DocumentFiles.GetStampAsync(path));
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var root = StorageService.OpenDefault().RootDirectory;
            using var manifest = File.Open(Path.Combine(root, "versions", "manifest.json"), FileMode.Open, FileAccess.Read, FileShare.None);
            using var recent = alsoBlockRecent
                ? File.Open(Path.Combine(root, "recent-files.json"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                : null;
            Read<TextEditor>(ActiveTab(window), "Editor").Document.Insert(1, "b");
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("ab", await File.ReadAllTextAsync(path));
            var status = window.FindControl<TextBlock>("StatusText")!;
            var original = status.Text;
            Assert.StartsWith($"Сохранено · {path}. Версию не удалось записать", original);
            Invoke(window, "ApplyLanguage", "en");
            Assert.StartsWith($"Saved · {path}. Could not save version", status.Text);
            if (alsoBlockRecent) Assert.Contains("Could not update recent files.", status.Text);
            Invoke(window, "ApplyLanguage", "ru");
            Assert.Equal(original, status.Text);
        }
        finally
        {
            Ui.Initialize("ru");
            await CloseAsync(window);
        }
    });

    [Fact]
    public async Task ExpectedStamp_RejectsExternalChangesWithoutReplacingOrCapturingThem()
    {
        await HeadlessTests.RunAsync(async profilePath =>
        {
            var source = Path.Combine(profilePath, "external.txt");
            var store = VersionHistory.Open(Path.Combine(profilePath, "versions"), 1024, 4096);
            await File.WriteAllTextAsync(source, "opened");
            var expected = await DocumentFiles.GetStampAsync(source);
            await File.WriteAllTextAsync(source, "external");

            await Assert.ThrowsAsync<IOException>(() => store.CaptureExpectedAsync(source, TextEncodingKind.Utf8, expected));
            await Assert.ThrowsAsync<IOException>(() => DocumentFiles.SaveAsync(source, "editor", TextEncodingKind.Utf8,
                LineEndingKind.Lf, expected));

            Assert.Equal("external", await File.ReadAllTextAsync(source));
            Assert.Empty(await store.ListAsync(source));
        });
    }

    [Fact]
    public async Task LegacyRustSnapshots_AreListedAndReadWithoutChangingTheirProfile()
    {
        await HeadlessTests.RunAsync(async profilePath =>
        {
            var source = Path.Combine(profilePath, "legacy.txt");
            var legacyRoot = Path.Combine(profilePath, "RustText", "versions");
            var dotnetRoot = Path.Combine(profilePath, "dotnet-demo", "versions");
            var legacyBlobs = Path.Combine(legacyRoot, "blobs");
            Directory.CreateDirectory(legacyBlobs);
            var bytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'A' };
            var checksum = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var legacyId = "0000000000000001";
            var legacyBlob = Path.Combine(legacyBlobs, checksum);
            await File.WriteAllBytesAsync(legacyBlob, bytes);
            await File.WriteAllTextAsync(source, "current");
            var manifestPath = Path.Combine(legacyRoot, "manifest.json");
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                settings = new { max_file_bytes = 1024, total_bytes = 2048 },
                sequence = 1,
                versions = new[]
                {
                    new { id = legacyId, path = Path.GetFullPath(source), captured_millis = 7L,
                        bytes = (long)bytes.Length, checksum, encoding = "Utf8Bom" }
                }
            });
            await File.WriteAllBytesAsync(manifestPath, manifest);
            var store = VersionHistory.Open(dotnetRoot, 1024, 12, legacyRoot);

            var versions = await store.ListAsync(source);
            var imported = Assert.Single(versions);
            Assert.Equal(legacyId, imported.Id);
            Assert.True(imported.IsLegacy);
            Assert.Equal(TextEncodingKind.Utf8Bom, imported.Encoding);
            Assert.Equal(bytes, await store.ReadAsync(source, imported));
            Assert.Equal(manifest, await File.ReadAllBytesAsync(manifestPath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(legacyBlob));

            var diskStamp = await DocumentFiles.GetStampAsync(source);
            await store.CaptureExpectedAsync(source, TextEncodingKind.Utf8, diskStamp);
            var merged = await store.ListAsync(source);
            Assert.Equal(2, merged.Count);
            Assert.Single(merged, version => version.IsLegacy);
            var dotnetVersions = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(dotnetRoot, "manifest.json")));
            using (dotnetVersions)
            {
                var total = dotnetVersions.RootElement.EnumerateArray()
                    .Sum(entry => entry.GetProperty("bytes").GetInt64());
                Assert.True(total <= 12);
                Assert.True(total + imported.Bytes <= 12);
            }
            Assert.Equal(manifest, await File.ReadAllBytesAsync(manifestPath));
        });
    }

    [Fact]
    public async Task TotalQuota_PrunesOldHistoryAcrossFilesAndRejectsOversizedLatestSet()
    {
        await HeadlessTests.RunAsync(async profilePath =>
        {
            var store = VersionHistory.Open(Path.Combine(profilePath, "versions"), 100, 8);
            var first = Path.Combine(profilePath, "first.txt");
            var second = Path.Combine(profilePath, "second.txt");
            await File.WriteAllTextAsync(first, "aaaa");
            await store.CaptureAsync(first, TextEncodingKind.Utf8);
            await File.WriteAllTextAsync(second, "bbbb");
            await store.CaptureAsync(second, TextEncodingKind.Utf8);
            await File.WriteAllTextAsync(first, "cccc");
            await store.CaptureAsync(first, TextEncodingKind.Utf8);

            Assert.Single(await store.ListAsync(first));
            Assert.Single(await store.ListAsync(second));
            var manifestPath = Path.Combine(profilePath, "versions", "manifest.json");
            var beforeFailure = await File.ReadAllBytesAsync(manifestPath);
            using (var manifest = JsonDocument.Parse(beforeFailure))
            {
                var total = manifest.RootElement.EnumerateArray()
                    .Sum(entry => entry.GetProperty("bytes").GetInt64());
                Assert.True(total <= 8);
            }
            await File.WriteAllTextAsync(second, "12345");
            await Assert.ThrowsAsync<IOException>(() => store.CaptureAsync(second, TextEncodingKind.Utf8));

            Assert.Equal(beforeFailure, await File.ReadAllBytesAsync(manifestPath));
            Assert.Equal("cccc", DocumentFiles.DecodeText(await store.ReadAsync(first, Assert.Single(await store.ListAsync(first))), TextEncodingKind.Utf8));
            Assert.Equal("bbbb", DocumentFiles.DecodeText(await store.ReadAsync(second, Assert.Single(await store.ListAsync(second))), TextEncodingKind.Utf8));
            Assert.Equal("12345", await File.ReadAllTextAsync(second));
        });
    }

    [Fact]
    public async Task LegacySnapshot_WithoutEncodingRemainsReadableAsBytesButIsNotGuessed()
    {
        await HeadlessTests.RunAsync(async profilePath =>
        {
            var source = Path.Combine(profilePath, "legacy-unknown.txt");
            var legacyRoot = Path.Combine(profilePath, "RustText", "versions");
            var blobs = Path.Combine(legacyRoot, "blobs");
            Directory.CreateDirectory(blobs);
            var bytes = new byte[] { 0xCF, 0xF0 };
            var checksum = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var id = "0000000000000002";
            await File.WriteAllBytesAsync(Path.Combine(blobs, checksum), bytes);
            await File.WriteAllTextAsync(source, "now");
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                settings = new { max_file_bytes = 1024, total_bytes = 2048 },
                sequence = 2,
                versions = new[]
                {
                    new { id, path = Path.GetFullPath(source), captured_millis = 9L,
                        bytes = (long)bytes.Length, checksum }
                }
            });
            await File.WriteAllBytesAsync(Path.Combine(legacyRoot, "manifest.json"), manifest);
            var store = VersionHistory.Open(Path.Combine(profilePath, "dotnet-demo", "versions"), 1024, 1024, legacyRoot);

            var version = Assert.Single(await store.ListAsync(source));
            Assert.Null(version.Encoding);
            Assert.Equal(bytes, await store.ReadAsync(source, version));
        });
    }

    [Theory]
    [InlineData("before\ninserted\nafter", "before\nafter", true, "inserted", false)]
    [InlineData("before\nafter", "before\nremoved\nafter", false, "removed", false)]
    [InlineData("before\nnew\nafter", "before\nold\nafter", true, "new", true)]
    public void Compare_DistinguishesInsertedDeletedAndReplacementLines(string current, string snapshot, bool isAdded, string line, bool hasOppositeLine)
    {
        var diff = VersionDiff.Compare(current, snapshot);

        var expected = isAdded ? VersionDiffKind.Added : VersionDiffKind.Removed;
        Assert.Contains(new VersionDiffLine(expected, line, 2), diff);
        var opposite = isAdded ? VersionDiffKind.Removed : VersionDiffKind.Added;
        Assert.Equal(hasOppositeLine, diff.Any(item => item.Kind == opposite));
    }

    [Fact]
    public void Compare_IdenticalCurrentAndSnapshotReportsNoDifferences()
    {
        var diff = VersionDiff.Compare("same\ntext", "same\ntext", out var summary);
        Assert.Equal((0, 0, true), summary);

        Assert.Contains(diff, item => item.Kind == VersionDiffKind.Info && item.Text == "Отличий нет.");
        Assert.DoesNotContain(diff, item => item.Kind is VersionDiffKind.Added or VersionDiffKind.Removed);
    }

    [Fact]
    public void Compare_LateEditRemainsVisibleAfterThousandsOfUnchangedLines()
    {
        var prefix = string.Join('\n', Enumerable.Repeat("unchanged", 5_000));
        var current = prefix + "\ninserted late";
        var snapshot = prefix + "\nold late";

        var diff = VersionDiff.Compare(current, snapshot);

        Assert.Contains(diff, item => item.Kind == VersionDiffKind.Added && item.Text == "inserted late");
        Assert.Contains(diff, item => item.Kind == VersionDiffKind.Removed && item.Text == "old late");
        Assert.Contains(diff, item => item.Kind == VersionDiffKind.Info && item.Text.Contains("строк скрыто", StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_AlignsSparseEditsBetweenRepeatedLines()
    {
        var context = string.Join('\n', Enumerable.Repeat("unchanged", 5_000));
        var snapshot = $"old first\n{context}\nold middle\n{context}\nremoved\n{context}\nold last";
        var current = $"new first\ninserted\n{context}\nnew middle\n{context}\n{context}\nnew last";

        var diff = VersionDiff.Compare(current, snapshot);

        Assert.Equal<(string, int?)>([("new first", 1), ("inserted", 2), ("new middle", 5_003), ("new last", 15_004)],
            diff.Where(line => line.Kind == VersionDiffKind.Added).Select(line => (line.Text, line.LineNumber)));
        Assert.Equal<(string, int?)>([("old first", 1), ("old middle", 5_002), ("removed", 10_003), ("old last", 15_004)],
            diff.Where(line => line.Kind == VersionDiffKind.Removed).Select(line => (line.Text, line.LineNumber)));
        Assert.Equal(3, diff.Count(line => line.Kind == VersionDiffKind.Info));
    }

    [Fact]
    public void Compare_DenseRewriteReportsThePreviewLimits()
    {
        var snapshot = string.Join('\n', Enumerable.Repeat("old", 2_500));
        var current = string.Join('\n', Enumerable.Repeat("new", 2_500));

        var diff = VersionDiff.Compare(current, snapshot);

        Assert.Equal(VersionDiffKind.Info, diff[0].Kind);
        Assert.Contains("лимит построчного сравнения", diff[0].Text, StringComparison.Ordinal);
        Assert.Equal(new VersionDiffLine(VersionDiffKind.Info, "Показана только начальная часть сравнения."), diff[^1]);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(5_000)]
    public Task VersionDialog_ShowsAndScrollsToAllFourReplacements(int lineCount) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "versions.txt");
        var oldLines = Enumerable.Range(1, lineCount).Select(line => $"old row {line}").ToArray();
        var original = string.Join('\n', oldLines);
        await File.WriteAllTextAsync(path, original);
        await VersionHistory.OpenDefault().CaptureAsync(path, TextEncodingKind.Utf8);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            int[] changed = [10, lineCount / 3, 2 * lineCount / 3, lineCount - 10];
            var newLines = oldLines.ToArray();
            foreach (var index in changed) newLines[index] = $"new row {index + 1}";
            editor.Document.Replace(0, editor.Document.TextLength, string.Join('\n', newLines));

            var dialogTask = CallAsync(window, "ShowVersionsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            var savedVersion = Assert.IsType<ListBoxItem>(Assert.Single(list.Items));
            Assert.Equal(2, savedVersion.GetVisualDescendants().OfType<TextBlock>().Count(block => block.Text == "—"));
            list.SelectedItem = savedVersion;
            var compare = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
            await HeadlessTests.WaitForAsync(() => compare.IsEnabled);
            compare.IsChecked = true;
            dialog.UpdateLayout();

            var diff = dialog.GetVisualDescendants().OfType<TextBlock>()
                .Single(block => block.Text is null && block.Inlines is { Count: > 0 });
            var scroll = diff.GetVisualAncestors().OfType<ScrollViewer>().First();
            Assert.Same(diff, scroll.Content);
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
            var point = scroll.TranslatePoint(new Point(20, 20), dialog)!.Value;
            dialog.MouseWheel(point, new Vector(0, -1));
            Assert.True(scroll.Offset.Y > 0);
            scroll.ScrollToEnd();
            Assert.Equal(scroll.Extent.Height - scroll.Viewport.Height, scroll.Offset.Y);

            var rows = diff.Inlines!.OfType<Run>().Select(run => run.Text!).ToArray();
            var numberWidth = LineNumbers.Format(lineCount).Length;
            Assert.Equal(changed.Select(index => $"+ {LineNumbers.Format(index + 1).PadLeft(numberWidth)} │ {newLines[index]}"),
                rows.Where(row => row.StartsWith("+ ", StringComparison.Ordinal)));
            Assert.Equal(changed.Select(index => $"− {LineNumbers.Format(index + 1).PadLeft(numberWidth)} │ {oldLines[index]}"),
                rows.Where(row => row.StartsWith("− ", StringComparison.Ordinal)));
            Assert.Contains($"  {LineNumbers.Format(lineCount)} │ {oldLines[^1]}", rows);
            Assert.Equal(5, rows.Count(row => row.Contains("неизменённых строк скрыто", StringComparison.Ordinal)));
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            dialog.Close();
            await dialogTask;
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task VersionDialog_DiffUsesUnsavedTextAndRestoreRemainsUndoable() => HeadlessTests.RunAsync(async profilePath =>
    {
        var source = Path.Combine(profilePath, "restore.txt");
        await File.WriteAllTextAsync(source, "A");
        var window = await OpenWorkspaceAsync(source);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Replace(0, editor.Document.TextLength, "B");
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("B", await File.ReadAllTextAsync(source));

            var versions = VersionHistory.OpenDefault();
            var snapshots = await versions.ListAsync(source);
            VersionSnapshot? original = null;
            foreach (var version in snapshots)
            {
                if (DocumentFiles.DecodeText(await versions.ReadAsync(source, version), version.Encoding!.Value) == "A")
                    original = version;
            }
            var originalSnapshot = original ?? throw new InvalidOperationException("Initial snapshot A was not captured.");
            editor.Document.Replace(0, editor.Document.TextLength, "unsaved C");

            var dialogTask = CallAsync(window, "ShowVersionsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            var item = list.Items.OfType<ListBoxItem>().Single(candidate =>
                candidate.Tag is VersionSnapshot snapshot && snapshot == originalSnapshot);
            list.SelectedItem = item;
            var preview = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            await HeadlessTests.WaitForAsync(() => preview.Text == "A");

            var compare = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
            compare.IsChecked = true;
            dialog.UpdateLayout();
            var diff = dialog.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text is null && block.Inlines is { Count: > 0 });
            var inlineText = string.Concat(diff.Inlines!.OfType<Run>().Select(run => run.Text));
            Assert.Contains("+ 1 │ unsaved C", inlineText, StringComparison.Ordinal);
            Assert.Contains("− 1 │ A", inlineText, StringComparison.Ordinal);
            Assert.Equal("unsaved C", editor.Text);
            Assert.Equal("B", await File.ReadAllTextAsync(source));

            compare.IsChecked = false;
            Assert.Equal("A", preview.Text);
            Assert.Equal("unsaved C", editor.Text);
            Assert.Equal("B", await File.ReadAllTextAsync(source));

            var restore = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Восстановить в редакторе"));
            restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => editor.Text == "A" && !dialog.IsVisible);
            await dialogTask;
            Assert.Equal("B", await File.ReadAllTextAsync(source));

            editor.TextArea.Focus();
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.Equal("unsaved C", editor.Text);
            Assert.Equal("B", await File.ReadAllTextAsync(source));
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(3, true)]
    [InlineData(7, false)]
    public Task RetypingNewlineChecksMixedLineEndingBytes(int offset, bool dirty) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "mixed-retype.txt");
        await File.WriteAllTextAsync(path, "one\r\ntwo\nthree");
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Remove(offset, 1);
            editor.Document.Insert(offset, "\n");
            Assert.Equal("one\ntwo\nthree", editor.Text);
            Assert.Equal(dirty, Read<bool>(tab, "Dirty"));

            editor.Undo();
            editor.Undo();
            Assert.False(Read<bool>(tab, "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task MixedEndings_ReplaceDeleteInsertAndUndoRedoPreserveDelimiterBytes() => HeadlessTests.RunAsync(async profilePath =>
    {
        var source = Path.Combine(profilePath, "mixed-endings.txt");
        var originalText = "one\r\ntwo\rtree\nfour";
        var originalBytes = Encoding.UTF8.GetBytes(originalText);
        await File.WriteAllBytesAsync(source, originalBytes);
        var window = await OpenWorkspaceAsync(source);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            var lineToDelete = editor.Text.IndexOf("two\n", StringComparison.Ordinal);
            editor.Document.Replace(lineToDelete, "two\n".Length, string.Empty);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes("one\r\ntree\nfour"), await File.ReadAllBytesAsync(source));

            editor.TextArea.Focus();
            PressUndo(window);
            Assert.Equal("one\ntwo\ntree\nfour", editor.Text);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(source));

            PressRedo(window);
            Assert.Equal("one\ntree\nfour", editor.Text);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes("one\r\ntree\nfour"), await File.ReadAllBytesAsync(source));

            var insertAt = editor.Text.IndexOf("four", StringComparison.Ordinal);
            editor.Document.Insert(insertAt, "new\n");
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes("one\r\ntree\nnew\nfour"), await File.ReadAllBytesAsync(source));

            PressUndo(window);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes("one\r\ntree\nfour"), await File.ReadAllBytesAsync(source));

            PressRedo(window);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes("one\r\ntree\nnew\nfour"), await File.ReadAllBytesAsync(source));
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ReplaceAll_RemovingSeparatedLinesPreservesUnchangedMixedEndings() => HeadlessTests.RunAsync(async profilePath =>
    {
        var source = Path.Combine(profilePath, "replace-all-mixed.txt");
        var originalBytes = Encoding.UTF8.GetBytes("keepA\r\nremove1\rkeepB\nremove2\r\nkeepC\rkeepD");
        await File.WriteAllBytesAsync(source, originalBytes);
        var window = await OpenWorkspaceAsync(source);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", false);
            ((TextBox)Field(window, "_searchInput")).Text = @"\n(?=remove)";
            ((TextBox)Field(window, "_replacement")).Text = string.Empty;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;

            await CallAsync(window, "ReplaceAsync", true);

            Assert.Equal("keepAremove1\nkeepBremove2\nkeepC\nkeepD", editor.Text);
            await CallAsync(window, "SaveAsync", false);
            var expectedBytes = Encoding.UTF8.GetBytes("keepAremove1\rkeepBremove2\r\nkeepC\rkeepD");
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(source));

            ((TextBox)Field(window, "_searchInput")).Text = "(?s).*";
            ((TextBox)Field(window, "_replacement")).Text = "$&";
            await CallAsync(window, "ReplaceAsync", true);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(source));
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(@"A\n(B\n)", "$1", "B\rC\nD")]
    [InlineData(@"(A\n)(B\n)(C)(\n)", "$2$4", "B\r\r\nD")]
    [InlineData(@"(A\n)(?<keep>B\n)", "${keep}$1${keep}", "B\rA\r\nB\rC\nD")]
    [InlineData(@"(A\n)(B\n)", "$$2$02", "$2B\rC\nD")]
    [InlineData(@"A\n(B\n)", "$+", "B\rC\nD")]
    [InlineData(@"(?<first>A\n)|(?<last>B\n)", "$+", "B\rC\nD")]
    [InlineData(@"(A)\n", "$1z\n", "Az\r\nB\rC\nD")]
    [InlineData(@"(B\n)", "$1x\n", "A\r\nB\rx\nC\nD")]
    [InlineData(@"B\n", "$'", "A\r\nC\nDC\nD")]
    [InlineData(@"B\n", "$`", "A\r\nA\r\nC\nD")]
    [InlineData(@"B\n", "$_", "A\r\nA\r\nB\rC\nDC\nD")]
    public Task ReplaceAllCapturePreservesSourceLineEndings(string pattern, string replacement, string expected) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "captures.txt");
            var original = Encoding.UTF8.GetBytes("A\r\nB\rC\nD");
            await File.WriteAllBytesAsync(path, original);
            var window = await OpenWorkspaceAsync(path);
            try
            {
                var editor = Read<TextEditor>(ActiveTab(window), "Editor");
                Invoke(window, "OpenSearchPanel", true);
                ((TextBox)Field(window, "_searchInput")).Text = pattern;
                ((TextBox)Field(window, "_replacement")).Text = replacement;
                ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
                await CallAsync(window, "ReplaceAsync", true);
                Assert.Equal(expected.ReplaceLineEndings("\n"), editor.Text);
                await CallAsync(window, "SaveAsync", false);
                Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
                Assert.Equal(editor.Text, (await DocumentFiles.ReadAsync(path)).Text);
                editor.TextArea.Focus();
                PressUndo(window);
                await CallAsync(window, "SaveAsync", false);
                Assert.Equal(original, await File.ReadAllBytesAsync(path));
            }
            finally { await CloseAsync(window); }
        });

    [Theory]
    [InlineData("lead\rone\r\ntwo\nlast\r\n", @"(one\n)(two\n)", "$2$1", "lead\rtwo\none\r\nlast\r\n")]
    [InlineData("one\r\none\nlast", @"(one\n)(one\n)", "$2$1", "one\none\r\nlast")]
    [InlineData("A\r\nB\rC\nD", @"A\n(B\n)", "$1", "B\rC\nD")]
    [InlineData("A\r\nB\rC\nD", @"B\n", "$'", "A\r\nC\nDC\nD")]
    [InlineData(" x", @"(\Gx)|(x)", "$2!", " x!")]
    public Task SingleReplaceUsesTheFoundCapturesAndUndoesTextAndFormatTogether(string original,
        string pattern, string replacement, string expected) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "single.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = pattern;
            ((TextBox)Field(window, "_replacement")).Text = replacement;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            await CallAsync(window, "FindAsync");
            Assert.NotEmpty(editor.SelectedText);
            await CallAsync(window, "ReplaceAsync", false);
            Assert.Equal(expected.ReplaceLineEndings("\n"), editor.Text);
            Assert.True(Read<bool>(tab, "Dirty"));
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));

            editor.TextArea.Focus();
            PressUndo(window);
            Assert.True(Read<bool>(tab, "Dirty"));
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes(original), await File.ReadAllBytesAsync(path));
            PressRedo(window);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(Encoding.UTF8.GetBytes(expected), await File.ReadAllBytesAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public void SingleReplaceRejectsAnExpansionLargerThanAClrStringBeforeMatchResult()
    {
        var source = new AvaloniaEdit.Document.StringTextSource(new string('x', 1024 * 1024 + 1));
        var options = new SearchOptions("x", true, true, false);
        var replacement = string.Concat(Enumerable.Repeat("$'", 1024));
        Assert.Throws<InvalidDataException>(() => SnapshotReplacement.ReplaceSelection(new SearchSnapshot(source),
            options, TextOperations.BuildRegex(options), replacement, 0, 1, null, default));
    }

    [Theory]
    [InlineData(" x", @"\Gx", 1, false, 1, "")]
    [InlineData("x x", @"\Gx", 2, false, 0, "x")]
    [InlineData(" xx", @"\Gxx|x", 1, false, 1, "x")]
    [InlineData(" xx", @"\Gxx|x", 0, true, 2, "x")]
    [InlineData("xx", @"\G(?=x)", 1, false, 0, "")]
    [InlineData("aaa", @"\\G|aa", 1, false, 1, "aa")]
    public Task F3UsesTheSameContiguousMatchChainAsReplaceAll(string text, string pattern, int caret,
        bool backward, int expectedOffset, string expectedMatch) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "contiguous.txt");
        await File.WriteAllTextAsync(path, text);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            ((TextBox)Field(window, "_searchInput")).Text = pattern;
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            editor.CaretOffset = caret;
            await CallAsync(window, "NavigateSearchAsync", backward);
            Assert.Equal(expectedOffset, editor.SelectionStart);
            Assert.Equal(expectedMatch, editor.SelectedText);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task SingleReplaceSelectsALinearMatchBeforeEditingARectangle() => HeadlessTests.RunAsync(async profile =>
    {
        const string original = "abcdef\nghijkl";
        var path = Path.Combine(profile, "columns.txt");
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            Invoke(window, "OpenSearchPanel", true);
            var area = editor.TextArea;
            area.TextView.EnsureVisualLines();
            area.Selection = new RectangleSelection(area, new TextViewPosition(1, 1), new TextViewPosition(2, 2));
            Assert.Equal(2, area.Selection.Segments.Count());
            var length = editor.SelectedText.Length;
            ((TextBox)Field(window, "_searchInput")).Text = "(?s).{" + length + "}";
            ((TextBox)Field(window, "_replacement")).Text = "X";
            ((ToggleButton)Field(window, "_regexOption")).IsChecked = true;
            await CallAsync(window, "ReplaceAsync", false);
            Assert.Equal(original, editor.Text);
            Assert.IsNotType<RectangleSelection>(area.Selection);
            Assert.Equal(length, editor.SelectionLength);
            Assert.False(Read<bool>(ActiveTab(window), "Dirty"));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task InsertedBlankLineAfterBareCrSurvivesSavingAndUndo() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "blank-line.txt");
        const string original = "A\rB\nC";
        await File.WriteAllTextAsync(path, original);
        var window = await OpenWorkspaceAsync(path);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.Document.Insert(2, "\n");
            Assert.Equal("A\n\nB\nC", editor.Text);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(editor.Text, (await DocumentFiles.ReadAsync(path)).Text);
            Assert.Equal("A\r\r\nB\nC", await File.ReadAllTextAsync(path));

            editor.TextArea.Focus();
            PressUndo(window);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RestoredFormat_UndoSaveRedoSaveKeepsOriginalBytesAndDoesNotDuplicateTheirEncoding() => HeadlessTests.RunAsync(async profilePath =>
    {
        var source = Path.Combine(profilePath, "format-history.txt");
        var oldText = "old\r\nformat\rlast\n";
        var oldUtf16Bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(oldText)).ToArray();
        await File.WriteAllBytesAsync(source, oldUtf16Bytes);
        var store = VersionHistory.OpenDefault();
        await store.CaptureAsync(source, TextEncodingKind.Utf16LittleEndian);

        var currentText = "current\r\nline\rend\n";
        var currentUtf8Bytes = Encoding.UTF8.GetBytes(currentText);
        await File.WriteAllBytesAsync(source, currentUtf8Bytes);
        var currentStamp = await DocumentFiles.GetStampAsync(source);
        await store.CaptureExpectedAsync(source, TextEncodingKind.Utf8, currentStamp);

        var window = await OpenWorkspaceAsync(source);
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            await RestoreVersionAsync(window, editor, source, TextEncodingKind.Utf16LittleEndian, "old\nformat\nlast\n");
            Assert.Equal(currentUtf8Bytes, await File.ReadAllBytesAsync(source));

            editor.TextArea.Focus();
            PressUndo(window);
            Assert.Equal("current\nline\nend\n", editor.Text);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(currentUtf8Bytes, await File.ReadAllBytesAsync(source));

            PressRedo(window);
            Assert.Equal("old\nformat\nlast\n", editor.Text);
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(oldUtf16Bytes, await File.ReadAllBytesAsync(source));

            var originalHash = Convert.ToHexString(SHA256.HashData(currentUtf8Bytes));
            var matchingVersions = (await store.ListAsync(source))
                .Where(version => version.Sha256.Equals(originalHash, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var matchingVersion = Assert.Single(matchingVersions);
            Assert.Equal(TextEncodingKind.Utf8, matchingVersion.Encoding);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    private static async Task RestoreVersionAsync(MainWindow window, TextEditor editor, string path,
        TextEncodingKind encoding, string expectedText)
    {
        var versions = await VersionHistory.OpenDefault().ListAsync(path);
        var target = Assert.Single(versions, version => version.Encoding == encoding);
        var dialogTask = CallAsync(window, "ShowVersionsAsync");
        await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
        var dialog = Assert.Single(window.OwnedWindows);
        var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
        var item = list.Items.OfType<ListBoxItem>().Single(candidate =>
            candidate.Tag is VersionSnapshot snapshot && snapshot == target);
        list.SelectedItem = item;
        var preview = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
        await HeadlessTests.WaitForAsync(() => preview.Text?.ReplaceLineEndings("\n") == expectedText);

        var restore = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Восстановить в редакторе"));
        restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await HeadlessTests.WaitForAsync(() => editor.Text == expectedText && !dialog.IsVisible);
        await dialogTask;
    }

    private static void PressUndo(MainWindow window)
    {
        window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
    }

    private static void PressRedo(MainWindow window)
    {
        window.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
        window.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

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

    private static object ActiveTab(MainWindow window) => Property(window, "ActiveTab", Private)!;
    private static object Field(MainWindow window, string name) => typeof(MainWindow).GetField(name, Private)!.GetValue(window)!;
    private static object? Invoke(MainWindow window, string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args);
    private static Task CallAsync(MainWindow window, string name, params object?[] args) => (Task)Invoke(window, name, args)!;
    private static object? Property(object target, string name, BindingFlags binding = BindingFlags.Instance | BindingFlags.Public) =>
        target.GetType().GetProperty(name, binding)!.GetValue(target);
    private static T Read<T>(object target, string name) => (T)Property(target, name)!;
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ProtectedSaveKeepsTheEditorAndOtherTabsWhenUacCompletes(bool approve) => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Path.Combine(profile, "protected");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "hosts-fixture.txt");
        var other = Path.Combine(profile, "other.txt");
        await File.WriteAllTextAsync(path, "old");
        await File.WriteAllTextAsync(other, "another tab");
        using var denied = new DeniedFolderWrite(folder);
        var calls = 0;
        var window = new MainWindow([other, path])
        {
            CanRequestUac = () => true,
            SaveWithUac = async (request, token) =>
            {
                calls++;
                Assert.Equal(path, request.Path);
                Assert.Equal("new", Encoding.UTF8.GetString(request.Payload));
                Assert.NotNull(request.Expected);
                if (!approve) return null;
                // Simulate the protected ACL becoming writable in the elevated process.
                denied.Restore();
                return await DocumentFiles.SaveBytesAsync(request.Path, request.Payload, request.Expected, token);
            }
        };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(window), "Path") is string target
                && target == path && Property(ActiveTab(window), "Editor") is TextEditor);
            var tab = ActiveTab(window);
            var editor = Read<TextEditor>(tab, "Editor");
            editor.Document.Replace(0, editor.Document.TextLength, "new");
            var save = CallAsync(window, "SaveAsync", false);

            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            var confirm = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Сохранить от имени администратора"));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await save;
            Assert.Equal(1, calls);
            Assert.Equal(approve ? "new" : "old", await File.ReadAllTextAsync(path));
            Assert.Equal("new", editor.Text);
            Assert.Same(tab, ActiveTab(window));
            Assert.Equal(2, ((System.Collections.IDictionary)Field(window, "_tabs")).Count);
        }
        finally
        {
            denied.Restore();
            await CloseAsync(window);
        }
    });

    [Fact]
    public Task ReadOnlyProtectedFileDoesNotOfferUac() => HeadlessTests.RunAsync(async profile =>
    {
        var folder = Path.Combine(profile, "readonly-protected");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "readonly.txt");
        await File.WriteAllTextAsync(path, "old");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        using var denied = new DeniedFolderWrite(folder);
        var calls = 0;
        var window = new MainWindow([path])
        {
            CanRequestUac = () => true,
            SaveWithUac = (request, token) =>
            {
                calls++;
                return Task.FromResult<FileStamp?>(null);
            }
        };
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(window), "Path") is string target
                && target == path && Property(ActiveTab(window), "Editor") is TextEditor);
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.Document.Replace(0, editor.Document.TextLength, "new");

            var error = await Assert.ThrowsAsync<IOException>(() => CallAsync(window, "SaveAsync", false));
            Assert.Contains(Ui.Text("У файла установлен атрибут «Только чтение». Снимите его или сохраните копию."), error.Message);
            Assert.Equal(0, calls);
            Assert.Empty(window.OwnedWindows);
            Assert.Equal("old", await File.ReadAllTextAsync(path));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal("new", editor.Text);
        }
        finally
        {
            denied.Restore();
            File.SetAttributes(path, FileAttributes.Normal);
            await CloseAsync(window);
        }
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task VersionPolicyBeforeFirstSave(bool global, bool locked) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "policy.txt");
        await File.WriteAllTextAsync(path, "before");
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = !global, VersionExcludedPaths = global ? null : [path] });
        MainWindow window;
        using (locked ? File.Open(Path.Combine(storage.RootDirectory, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None) : null)
            window = await OpenWorkspaceAsync(path);
        try
        {
            var item = Read<TabItem>(ActiveTab(window), "Item");
            var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, item);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
            var command = Assert.Single(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, "Сохранять версии этого файла"));
            Assert.False(command.IsChecked);
            menu.Close();
            var show = CallAsync(window, "ShowSettingsAsync");
            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            dialog.UpdateLayout();
            dialog.GetVisualDescendants().OfType<ListBoxItem>().Single(i => Equals(i.Content, "Файлы и версии")).IsSelected = true;
            dialog.UpdateLayout();
            var enabled = dialog.GetVisualDescendants().OfType<CheckBox>().Single(i => Equals(i.Content, "Сохранять версии файлов"));
            Assert.Equal(!global, enabled.IsChecked);
            Assert.Equal(!global, dialog.GetVisualDescendants().OfType<ListBox>().Any(list => list.Items.Contains(path)));
            dialog.Close();
            await show;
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
    public Task LockedStartupSettingsDoNotBypassVersionPolicy(bool global) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "locked.txt");
        await File.WriteAllTextAsync(path, "before");
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { FileVersionsEnabled = !global, VersionExcludedPaths = global ? null : [path] });
        MainWindow window;
        using (File.Open(Path.Combine(storage.RootDirectory, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            window = await OpenWorkspaceAsync();
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            Read<TextEditor>(ActiveTab(window), "Editor").Document.Text = "after";
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("after", await File.ReadAllTextAsync(path));
            Assert.False((await storage.LoadSettingsAsync()).SavesVersionsFor(path));
            Assert.True(((MenuItem)Field(window, "_themeMenu")).IsEnabled);
            Assert.Empty(await VersionHistory.OpenDefault().ListAsync(path));
            var command = Assert.Single(HeadlessTests.TabCommands(Read<TabItem>(ActiveTab(window), "Item")).Items.OfType<MenuItem>(),
                item => Equals(item.Header, "Сохранять версии этого файла"));
            Assert.False(command.IsChecked);
            Assert.Equal(!global, command.IsEnabled);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SimultaneousVersionCommandsApplyTheRequestedState(bool reverse) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "shared.txt");
        await File.WriteAllTextAsync(path, "before");
        var first = await OpenWorkspaceAsync(path);
        MainWindow? second = null;
        try
        {
            var tab = ActiveTab(first);
            Invoke(first, "NewTab", "scratch");
            Invoke(first, "OpenTabWindow", ActiveTab(first), null);
            second = Assert.IsType<MainWindow>(first.FindOtherWindow());
            await CallAsync(second, "OpenPathAsync", path, false, null);
            var commands = new[] { tab, ActiveTab(second) }.Select(item =>
                HeadlessTests.TabCommands(Read<TabItem>(item, "Item")).Items.OfType<MenuItem>()
                    .Single(command => Equals(command.Header, "Сохранять версии этого файла"))).ToArray();
            if (reverse) Array.Reverse(commands);
            var gate = Read<SemaphoreSlim>(Field(first, "_workspace"), "SettingsGate");
            foreach (var enabled in new[] { false, true })
            {
                await gate.WaitAsync();
                try
                {
                    foreach (var command in commands)
                    {
                        command.IsChecked = enabled;
                        command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    }
                }
                finally { gate.Release(); }
                Read<TextEditor>(tab, "Editor").Document.Text = enabled ? "included" : "excluded";
                await CallAsync(first, "SaveAsync", false);
                Assert.Equal(enabled, (await StorageService.OpenDefault().LoadSettingsAsync()).SavesVersionsFor(path));
                Assert.Equal(enabled ? 2 : 0, (await VersionHistory.OpenDefault().ListAsync(path)).Count);
            }
        }
        finally
        {
            if (second is { IsVisible: true }) await CloseAsync(second);
            await CloseAsync(first);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task SaveUsesCommittedVersionSettingsWhenExclusionIsPending(bool acrossWindows, bool failSettingsWrite) =>
        HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "pending-exclusion.txt");
        await File.WriteAllTextAsync(path, "before");
        var storage = StorageService.OpenDefault();
        await storage.SaveSettingsAsync(new UserSettings { AutoCheckUpdatesChoiceMade = true, AutoCheckUpdates = false });
        var settingsPath = Path.Combine(storage.RootDirectory, "settings.json");
        var history = VersionHistory.OpenDefault();
        var first = await OpenWorkspaceAsync(path);
        MainWindow? second = null;
        try
        {
            var tab = ActiveTab(first);
            if (acrossWindows)
            {
                Invoke(first, "NewTab", "scratch");
                Invoke(first, "OpenTabWindow", ActiveTab(first), null);
                second = Assert.IsType<MainWindow>(first.FindOtherWindow());
                await CallAsync(second, "OpenPathAsync", path, false, null);
                Assert.Same(Read<TextEditor>(tab, "Editor").Document, Read<TextEditor>(ActiveTab(second), "Editor").Document);
            }
            var command = Assert.Single(HeadlessTests.TabCommands(Read<TabItem>(tab, "Item")).Items.OfType<MenuItem>(),
                candidate => Equals(candidate.Header, "Сохранять версии этого файла"));
            Assert.True(command.IsChecked);
            var saveWindow = second ?? first;
            Read<TextEditor>(ActiveTab(saveWindow), "Editor").Document.Text = "after";

            var gate = Read<SemaphoreSlim>(Field(first, "_workspace"), "SettingsGate");
            using (failSettingsWrite ? File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                await gate.WaitAsync();
                Task saving;
                try
                {
                    // This is the state supplied by a real menu click. The gate queues persistence before the save.
                    command.IsChecked = false;
                    command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    saving = CallAsync(saveWindow, "SaveAsync", false);
                }
                finally { gate.Release(); }
                await saving;
                await gate.WaitAsync();
                gate.Release();
            }

            Assert.Equal("after", await File.ReadAllTextAsync(path));
            Assert.Equal(failSettingsWrite, (await storage.LoadSettingsAsync()).SavesVersionsFor(path));
            Assert.Equal(failSettingsWrite, command.IsChecked);
            var snapshots = await history.ListAsync(path);
            if (failSettingsWrite)
            {
                var contents = new List<string>();
                foreach (var snapshot in snapshots) contents.Add(Encoding.UTF8.GetString(await history.ReadAsync(path, snapshot)));
                Assert.Equal(new[] { "after", "before" }, contents.Order());
            }
            else Assert.Empty(snapshots);
        }
        finally
        {
            if (second is { IsVisible: true }) await CloseAsync(second);
            await CloseAsync(first);
        }
    });

    [Fact]
    public Task FileVersionExclusionFollowsTheClickedPathAndCanBeRemovedInSettings() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "local.txt");
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "other")).FullName, "local.txt");
        await File.WriteAllTextAsync(path, "first");
        await File.WriteAllTextAsync(other, "second");
        var history = VersionHistory.OpenDefault();
        var window = await OpenWorkspaceAsync(path, other);
        try
        {
            var tabs = (System.Collections.IDictionary)Field(window, "_tabs");
            var tab = tabs.Values.Cast<object>().Single(candidate => Property(candidate, "Path") as string == path);
            var item = Read<TabItem>(tab, "Item");
            var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, item);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
            var command = Assert.Single(menu.Items.OfType<MenuItem>(), candidate => Equals(candidate.Header, "Сохранять версии этого файла"));
            Assert.True(command.IsChecked);
            command.IsChecked = false;
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            var gate = Read<SemaphoreSlim>(Field(window, "_workspace"), "SettingsGate");
            await gate.WaitAsync();
            gate.Release();
            Assert.False(command.IsChecked);
            Assert.Equal(other, Property(ActiveTab(window), "Path"));
            Read<TextEditor>(ActiveTab(window), "Editor").Document.Text = "other edit";
            await CallAsync(window, "SaveAsync", false);
            Assert.NotEmpty(await history.ListAsync(other));
        }
        finally { await CloseAsync(window); }

        window = await OpenWorkspaceAsync(path.ToUpperInvariant());
        try
        {
            var editor = Read<TextEditor>(ActiveTab(window), "Editor");
            editor.Document.Text = "excluded edit";
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("excluded edit", await File.ReadAllTextAsync(path));
            Assert.Empty(await history.ListAsync(path));
            foreach (var action in new[] { "Отмена", "Сохранить" })
            {
                var show = CallAsync(window, "ShowSettingsAsync");
                await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
                var dialog = window.OwnedWindows.Single();
                dialog.GetVisualDescendants().OfType<ListBoxItem>().Single(i => Equals(i.Content, "Файлы и версии")).IsSelected = true;
                var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>(), box => box.Items.Contains(path));
                list.SelectedIndex = 0;
                Click("Убрать из исключений");
                Assert.Empty(list.Items);
                Click(action);
                await show;

                void Click(string label) => dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            editor.Document.Text = "included edit";
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal(2, (await history.ListAsync(path)).Count);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false, @"\\?\")]
    [InlineData(true, @"\\?\")]
    [InlineData(false, @"\\.\")]
    [InlineData(true, @"\\.\")]
    public Task VersionExclusionMatchesEitherDriveSpelling(bool extendedFirst, string prefix) => HeadlessTests.RunAsync(async profile =>
    {
        var normal = Path.Combine(profile, "aliases.txt");
        var extended = prefix + normal;
        var (first, second) = extendedFirst ? (extended, normal) : (normal, extended);
        var storage = StorageService.OpenDefault();
        await File.WriteAllTextAsync(normal, "original");
        await storage.SaveSettingsAsync(new UserSettings { VersionExcludedPaths = [second] });
        var window = await OpenWorkspaceAsync(first);
        try
        {
            var tab = ActiveTab(window);
            var command = Assert.Single(HeadlessTests.TabCommands(Read<TabItem>(tab, "Item")).Items.OfType<MenuItem>(),
                candidate => Equals(candidate.Header, "Сохранять версии этого файла"));
            Assert.False(command.IsChecked);
            Read<TextEditor>(tab, "Editor").Document.Text = "excluded edit";
            await CallAsync(window, "SaveAsync", false);
            Assert.Equal("excluded edit", await File.ReadAllTextAsync(normal));
            Assert.Empty(await VersionHistory.OpenDefault().ListAsync(first));

            await CallAsync(window, "OpenPathAsync", second, false, null);
            Assert.Same(tab, ActiveTab(window));
            Assert.Single((System.Collections.IDictionary)Field(window, "_tabs"));
            command.IsChecked = true;
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var gate = Read<SemaphoreSlim>(Field(window, "_workspace"), "SettingsGate");
            await gate.WaitAsync();
            gate.Release();
            Assert.True(command.IsChecked);
            Assert.Null((await storage.LoadSettingsAsync()).VersionExcludedPaths);
        }
        finally { await CloseAsync(window); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionHistoryUsesOneTimelineForBothDriveSpellings(bool extendedFirst)
    {
        using var folder = new TempDirectory();
        var normal = Path.Combine(folder.Path, "sample.txt");
        var extended = @"\\?\" + normal;
        var (first, second) = extendedFirst ? (extended, normal) : (normal, extended);
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(folder.Path, "other")).FullName, "sample.txt");
        var store = VersionHistory.Open(Path.Combine(folder.Path, "versions"), 1024, 4096);
        await File.WriteAllTextAsync(normal, "original");
        var snapshot = await store.CaptureAsync(first, TextEncodingKind.Utf8);
        Assert.Equal(snapshot, Assert.Single(await store.ListAsync(second)));
        Assert.Equal("original", Encoding.UTF8.GetString(await store.ReadAsync(second, snapshot!)));
        Assert.Equal(snapshot, await store.CaptureAsync(second, TextEncodingKind.Utf8));
        Assert.Empty(await store.ListAsync(other));
    }

    [Theory]
    [InlineData(@"\\server\share\logs\sample.txt", @"\\?\UNC\server\share\logs\sample.txt", false)]
    [InlineData(@"\\?\UNC\SERVER\SHARE\logs\sample.txt", @"\\server\share\logs\sample.txt", false)]
    [InlineData(@"\\server\share\logs\sample.txt", @"\\?\UNC\server\other\logs\sample.txt", true)]
    [InlineData(@"\\server\share\logs\sample.txt", @"\\?\UNC\other\share\logs\sample.txt", true)]
    [InlineData(@"C:\logs\sample.txt.", @"\\?\C:\logs\sample.txt.", true)]
    [InlineData(@"C:\logs\sample.txt", @"\\?\C:\other\sample.txt", true)]
    [InlineData(@"C:\logs\NUL.txt", @"\\?\C:\logs\NUL.txt", true)]
    [InlineData(@"\\GLOBALROOT\Device\sample.txt", @"\\?\GLOBALROOT\Device\sample.txt", true)]
    [InlineData(@"C:\logs\NUL.txt", @"\\.\C:\logs\NUL.txt", true)]
    [InlineData(@"\\GLOBALROOT\Device\sample.txt", @"\\.\GLOBALROOT\Device\sample.txt", true)]
    public void VersionExclusionOnlyMatchesEquivalentWindowsPaths(string recorded, string opened, bool savesVersions)
    {
        var settings = new UserSettings { VersionExcludedPaths = [recorded] };
        Assert.Equal(savesVersions, settings.SavesVersionsFor(opened));
    }

    [Fact]
    public Task ContextMenuComparesSuccessiveSnapshotsForTheRightClickedTab() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "with-snapshots.txt");
        var other = Path.Combine(profile, "active.txt");
        var history = VersionHistory.OpenDefault();
        foreach (var contents in new[] { "keep\nremove", "keep\ninsert\nremove", "keep\ninsert" })
        {
            await File.WriteAllTextAsync(path, contents);
            await history.CaptureAsync(path, TextEncodingKind.Utf8);
        }
        await File.WriteAllTextAsync(other, "active");
        var window = await OpenWorkspaceAsync(path, other);
        try
        {
            await HeadlessTests.WaitForAsync(() => Property(ActiveTab(window), "Path") as string == other);
            var tabs = (System.Collections.IDictionary)Field(window, "_tabs");
            var tab = tabs.Values.Cast<object>().Single(candidate => Property(candidate, "Path") as string == path);
            var item = Read<TabItem>(tab, "Item");
            var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, item);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            var menu = Assert.IsType<ContextMenu>(item.ContextMenu);
            var command = Assert.Single(menu.Items.OfType<MenuItem>(), candidate => Equals(candidate.Header, "Версии файла…"));
            Assert.True(command.IsEnabled);
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            await HeadlessTests.WaitForAsync(() => window.OwnedWindows.Count == 1);
            var dialog = Assert.Single(window.OwnedWindows);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), title => title.Text == path);
            var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>());
            var rows = list.Items.Cast<ListBoxItem>().ToArray();
            Assert.Equal(3, rows.Length);
            await HeadlessTests.WaitForAsync(() => Texts(rows[0]).Contains("−1") && Texts(rows[1]).Contains("+1"));
            Assert.Equal(new[] { "+0", "−1" }, Texts(rows[0]).TakeLast(2));
            Assert.Equal(new[] { "+1", "−0" }, Texts(rows[1]).TakeLast(2));
            Assert.Equal(new[] { "—", "—" }, Texts(rows[2]).TakeLast(2));
            dialog.Close();

            static string?[] Texts(ListBoxItem row) => row.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public void DiffCountsChangesBeyondPreviewLimit()
    {
        var current = string.Join('\n', Enumerable.Repeat("added", 2501).Append("common"));
        var lines = VersionDiff.Compare(current, "removed\ncommon", out var summary);

        Assert.Equal((2501, 1, true), summary);
        Assert.DoesNotContain(lines, line => line.Kind == VersionDiffKind.Removed);
    }

    [Theory]
    [InlineData("first", "", 1, 0)]
    [InlineData("first\n", "", 1, 0)]
    [InlineData("", "first", 0, 1)]
    [InlineData("first\n", "first", 0, 0)]
    [InlineData("first\n\n", "first\n", 1, 0)]
    public void DiffCountsRealLinesRatherThanTheEmptyRowAfterEndOfFile(
        string current, string snapshot, int added, int removed)
    {
        VersionDiff.Compare(current, snapshot, out var summary);

        Assert.Equal((added, removed, true), summary);
    }
}
