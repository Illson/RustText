using RustText.Demo;
using System.Text;
using Xunit;

namespace RustText.Tests;

public sealed class DraftArchiveTests
{
    [Fact]
    public async Task ArchiveSettingsDefaultForOldProfilesAndPersistValidatedValues()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"untitled_tab_limit\":12}");

        var legacy = await storage.LoadSettingsAsync();
        Assert.Equal(300, legacy.ArchiveClosedDraftAfterMinutes);
        Assert.Equal(30, legacy.ArchivedDraftRetentionDays);

        await storage.SaveSettingsAsync(legacy with
        {
            ArchiveClosedDraftAfterMinutes = 900_000,
            ArchivedDraftRetentionDays = -4
        });
        var saved = await storage.LoadSettingsAsync();
        Assert.Equal(525_600, saved.ArchiveClosedDraftAfterMinutes);
        Assert.Equal(0, saved.ArchivedDraftRetentionDays);
    }

    [Fact]
    public async Task ClosedAtTimePersistsInSessionCheckpoint()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var closedAt = DateTimeOffset.UtcNow.AddHours(-4).ToUnixTimeMilliseconds();
        var state = new SessionState([], [new SessionTab(13, null, TextEncodingKind.Utf8) { ClosedAtMs = closedAt }]);

        await storage.SaveSessionAsync(state);

        var restored = Assert.Single((await storage.LoadSessionAsync())!.ClosedTabs!);
        Assert.Equal(closedAt, restored.ClosedAtMs);
    }

    [Fact]
    public async Task ArchiveAndRestorePreserveTextMetadataAndChecksum()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var archive = new DraftArchiveService(storage.RootDirectory);
        var text = string.Concat(Enumerable.Repeat("Повторяемая строка 💡\n", 500));
        var closed = await storage.SaveClosedDraftAsync(new SessionTab(12, null, TextEncodingKind.Utf8)
        {
            UntitledName = "Рабочий черновик",
            ClosedAtMs = DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeMilliseconds(),
            SelectionStart = 5,
            SelectionLength = 3
        }, text);

        var archived = await archive.ArchiveAsync(closed, storage.GetDraftPath(closed)!);
        var zipPath = Path.Combine(storage.RootDirectory, "drafts-archive", archived.Id + ".zip");
        Assert.True(File.Exists(zipPath));
        Assert.True(new FileInfo(zipPath).Length < Encoding.UTF8.GetByteCount(text));
        Assert.Equal(closed.DraftSha256, archived.Sha256);
        Assert.Equal(closed.ClosedAtMs, archived.ClosedAtMs);
        Assert.Equal("Повторяемая строка 💡", archived.DisplayName);
        Assert.DoesNotContain("Повторяемая строка", Encoding.UTF8.GetString(File.ReadAllBytes(zipPath)));

        var restored = await archive.RestoreAsync(archived);
        Assert.Equal(text, await storage.LoadDraftAsync(restored));
        Assert.Equal(closed.SelectionStart, restored.SelectionStart);
        Assert.Equal(closed.SelectionLength, restored.SelectionLength);
        Assert.Equal(closed.DraftSha256, restored.DraftSha256);
        await archive.RemoveAsync(archived);
        Assert.Empty(await archive.GetEntriesAsync());
    }

    [Fact]
    public async Task CopyEntryToIsIdempotentAndPreservesArchiveMetadataAndSource()
    {
        using var directory = new TempDirectory();
        var sourceStorage = StorageService.OpenForTesting(Path.Combine(directory.Path, "source"));
        var destinationStorage = StorageService.OpenForTesting(Path.Combine(directory.Path, "destination"));
        var sourceArchive = sourceStorage.DraftArchive;
        var destinationArchive = destinationStorage.DraftArchive;
        var closedAt = DateTimeOffset.UtcNow.AddHours(-7).ToUnixTimeMilliseconds();
        const string text = "archived source stays available 💡\nsecond line";
        var draft = await sourceStorage.SaveClosedDraftAsync(new SessionTab(17, null, TextEncodingKind.Utf8)
        {
            CustomTitle = "Tracked detached draft",
            UntitledName = "Archive copy test",
            ClosedAtMs = closedAt,
            SelectionStart = 4,
            SelectionLength = 6
        }, text);
        var sourceEntry = await sourceArchive.ArchiveAsync(draft, sourceStorage.GetDraftPath(draft)!);

        await sourceArchive.CopyEntryToAsync(sourceEntry, destinationArchive);
        Assert.Equal(sourceEntry, Assert.Single(await destinationArchive.GetEntriesAsync()));
        var reloadedSourceEntry = Assert.Single(await sourceArchive.GetEntriesAsync());
        await sourceArchive.CopyEntryToAsync(reloadedSourceEntry, destinationArchive);

        var retried = Assert.Single(await destinationArchive.GetEntriesAsync());
        Assert.Equal(sourceEntry, retried);
        Assert.Equal(sourceEntry, Assert.Single(await sourceArchive.GetEntriesAsync()));
        Assert.Equal(text, await destinationStorage.LoadDraftAsync(await destinationArchive.RestoreAsync(retried)));
        Assert.Equal(text, await sourceStorage.LoadDraftAsync(await sourceArchive.RestoreAsync(sourceEntry)));
        Assert.Empty(Directory.GetFiles(Path.Combine(destinationStorage.RootDirectory, "drafts-archive"), "copy-*.tmp"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchivingLocalHistoryPreservesImportedRevisionWithSameTabAndTime(bool handoff)
    {
        using var directory = new TempDirectory();
        var source = StorageService.OpenForTesting(Path.Combine(directory.Path, "source"));
        var target = StorageService.OpenForTesting(Path.Combine(directory.Path, "target"));
        var tab = new SessionTab(7, null, TextEncodingKind.Utf8) { SearchDraftId = Guid.NewGuid(), ClosedAtMs = 123 };
        var sent = await source.SaveClosedDraftAsync(tab, "sent");
        var copy = await source.DraftArchive.ArchiveAsync(sent, source.GetDraftPath(sent)!);
        await source.DraftArchive.CopyEntryToAsync(copy, target.DraftArchive, handoff: handoff);
        var local = await target.SaveClosedDraftAsync(tab, "independent");
        await target.DraftArchive.ArchiveAsync(local, target.GetDraftPath(local)!);
        var entries = await new DraftArchiveService(target.RootDirectory).GetEntriesAsync();
        var texts = await Task.WhenAll(entries.Select(entry => target.DraftArchive.ReadPreviewAsync(entry, default)));
        Assert.Equal(new[] { "independent", "sent" }, texts.Order());
    }

    [Fact]
    public async Task HandoffReceiptAppliesOnlyToTheReceivingArchiveAndNotExplicitCopies()
    {
        using var directory = new TempDirectory();
        var source = StorageService.OpenForTesting(Path.Combine(directory.Path, "source"));
        var target = StorageService.OpenForTesting(Path.Combine(directory.Path, "target"));
        var other = StorageService.OpenForTesting(Path.Combine(directory.Path, "other"));
        var draft = await source.SaveClosedDraftAsync(new SessionTab(7, null, TextEncodingKind.Utf8), "only copy");
        var entry = await source.DraftArchive.ArchiveAsync(draft, source.GetDraftPath(draft)!);
        await source.DraftArchive.CopyEntryToAsync(entry, target.DraftArchive, handoff: true);
        var sent = Assert.Single(await new DraftArchiveService(source.RootDirectory).GetEntriesAsync());
        Assert.NotNull(sent.DeliveredTo);
        Assert.Null(Assert.Single(await target.DraftArchive.GetEntriesAsync()).DeliveredTo);
        await target.DraftArchive.RemoveAsync(entry);
        await source.DraftArchive.CopyEntryToAsync(entry, new DraftArchiveService(target.RootDirectory), handoff: true);
        Assert.Empty(await target.DraftArchive.GetEntriesAsync());

        await source.DraftArchive.CopyEntryToAsync(sent, target.DraftArchive);
        Assert.Equal(entry, Assert.Single(await target.DraftArchive.GetEntriesAsync()));
        await target.DraftArchive.RemoveAsync(entry);
        // A different index can have a higher sequence and still never have received this ZIP.
        var unrelated = await other.SaveClosedDraftAsync(new SessionTab(7, null, TextEncodingKind.Utf8), "only copy");
        var temporary = await other.DraftArchive.ArchiveAsync(unrelated, other.GetDraftPath(unrelated)!);
        await other.DraftArchive.RemoveAsync(temporary);
        await source.DraftArchive.CopyEntryToAsync(sent, other.DraftArchive, handoff: true);
        Assert.Equal(entry, Assert.Single(await other.DraftArchive.GetEntriesAsync()));
        Assert.Equal("only copy", await other.LoadDraftAsync(await other.DraftArchive.RestoreAsync(entry)));
    }

    [Fact]
    public async Task OnlyCommittedHandoffsSurviveExpiryBeforeSourceAcknowledgement()
    {
        using var directory = new TempDirectory();
        var source = StorageService.OpenForTesting(Path.Combine(directory.Path, "source"));
        var target = StorageService.OpenForTesting(Path.Combine(directory.Path, "target"));
        var sourceIndex = Path.Combine(source.RootDirectory, "drafts-archive", "index.json");
        var targetIndex = Path.Combine(target.RootDirectory, "drafts-archive", "index.json");
        var draft = await source.SaveClosedDraftAsync(new SessionTab(7, null, TextEncodingKind.Utf8), "only copy");
        var entry = await source.DraftArchive.ArchiveAsync(draft, source.GetDraftPath(draft)!);
        entry = entry with { ArchivedAtMs = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds() };
        await File.WriteAllBytesAsync(sourceIndex, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new DraftArchiveIndex([entry]), StorageJsonContext.Default.DraftArchiveIndex));
        var other = await target.SaveClosedDraftAsync(new SessionTab(8, null, TextEncodingKind.Utf8), "unrelated");
        var unrelated = await target.DraftArchive.ArchiveAsync(other, target.GetDraftPath(other)!);

        Task SendAsync() => new DraftArchiveService(source.RootDirectory).CopyEntryToAsync(entry,
            new DraftArchiveService(target.RootDirectory), handoff: true);
        using (File.Open(targetIndex, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.True(await Record.ExceptionAsync(SendAsync) is IOException or UnauthorizedAccessException);
        Assert.Equal(unrelated, Assert.Single(await target.DraftArchive.GetEntriesAsync()));
        await target.DraftArchive.RemoveAsync(unrelated);
        using (File.Open(sourceIndex, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.True(await Record.ExceptionAsync(SendAsync) is IOException or UnauthorizedAccessException);
        Assert.Equal(entry, Assert.Single(await target.DraftArchive.GetEntriesAsync()));
        Assert.Equal(1, await target.DraftArchive.PruneExpiredAsync(1));

        await SendAsync();
        await SendAsync();
        Assert.Empty(await target.DraftArchive.GetEntriesAsync());
        Assert.NotNull(Assert.Single(await source.DraftArchive.GetEntriesAsync()).DeliveredTo);
        Assert.DoesNotContain(entry.Id, await File.ReadAllTextAsync(targetIndex));
        await source.DraftArchive.CopyEntryToAsync(entry, target.DraftArchive);
        Assert.Equal(entry, Assert.Single(await target.DraftArchive.GetEntriesAsync()));
    }

    [Fact]
    public async Task CorruptArchiveLeavesEntryAvailableAndExpiryHonorsUnlimitedRetention()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var archive = new DraftArchiveService(storage.RootDirectory);
        var closed = await storage.SaveClosedDraftAsync(new SessionTab(7, null, TextEncodingKind.Utf8), "saved text");
        var entry = await archive.ArchiveAsync(closed, storage.GetDraftPath(closed)!);
        var path = Path.Combine(storage.RootDirectory, "drafts-archive", entry.Id + ".zip");
        await File.WriteAllTextAsync(path, "damaged");

        await Assert.ThrowsAnyAsync<InvalidDataException>(() => archive.RestoreAsync(entry));
        Assert.Single(await archive.GetEntriesAsync());
        Assert.Equal(0, await archive.PruneExpiredAsync(0));
        Assert.Single(await archive.GetEntriesAsync());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"entries\":[null]}")]
    public async Task InvalidArchiveIndexKeepsPendingRecoveryFiles(string invalid)
    {
        using var folder = new TempDirectory();
        var storage = StorageService.OpenForTesting(folder.Path);
        var archive = storage.DraftArchive;
        var draft = await storage.SaveClosedDraftAsync(new SessionTab(1, null, TextEncodingKind.Utf8), "saved");
        var entry = await archive.ArchiveAsync(draft, storage.GetDraftPath(draft)!);
        var directory = Path.Combine(storage.RootDirectory, "drafts-archive");
        var index = Path.Combine(directory, "index.json");
        var valid = await File.ReadAllTextAsync(index);
        var zip = Path.Combine(directory, entry.Id + ".zip");
        File.Move(zip, zip + ".delete");
        await File.WriteAllTextAsync(index, invalid);

        await Assert.ThrowsAsync<InvalidDataException>(() => archive.GetEntriesAsync());
        Assert.True(File.Exists(zip + ".delete"));
        Assert.Equal(invalid, await File.ReadAllTextAsync(index));
        await File.WriteAllTextAsync(index, valid);
        Assert.Equal(entry.Id, Assert.Single(await archive.GetEntriesAsync()).Id);
        Assert.True(File.Exists(zip));
    }

    [Fact]
    public async Task PruneExpiredRemovesOnlyExpiredArchiveFiles()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var archive = new DraftArchiveService(storage.RootDirectory);
        var old = await storage.SaveClosedDraftAsync(new SessionTab(3, null, TextEncodingKind.Utf8), "old");
        var recent = await storage.SaveClosedDraftAsync(new SessionTab(4, null, TextEncodingKind.Utf8), "recent");
        var oldEntry = await archive.ArchiveAsync(old, storage.GetDraftPath(old)!);
        var recentEntry = await archive.ArchiveAsync(recent, storage.GetDraftPath(recent)!);
        var entriesPath = Path.Combine(storage.RootDirectory, "drafts-archive", "index.json");
        var entries = await archive.GetEntriesAsync();
        var rewritten = entries.Select(entry => entry.Id == oldEntry.Id
            ? entry with { ArchivedAtMs = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds() }
            : entry).ToList();
        await File.WriteAllTextAsync(entriesPath, System.Text.Json.JsonSerializer.Serialize(new DraftArchiveIndex(rewritten),
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower }));

        Assert.Equal(1, await archive.PruneExpiredAsync(1));
        Assert.Equal(recentEntry.Id, Assert.Single(await archive.GetEntriesAsync()).Id);
        Assert.False(File.Exists(Path.Combine(storage.RootDirectory, "drafts-archive", oldEntry.Id + ".zip")));
        Assert.True(File.Exists(Path.Combine(storage.RootDirectory, "drafts-archive", recentEntry.Id + ".zip")));
    }

    [Fact]
    public async Task ConcurrentServicesShareTheArchiveIndexAndDoNotCreateDuplicateEntries()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var first = new DraftArchiveService(storage.RootDirectory);
        var second = new DraftArchiveService(storage.RootDirectory);
        var closed = await storage.SaveClosedDraftAsync(new SessionTab(8, null, TextEncodingKind.Utf8)
        {
            ClosedAtMs = DateTimeOffset.UtcNow.AddHours(-8).ToUnixTimeMilliseconds()
        }, "concurrent draft");

        var results = await Task.WhenAll(
            first.ArchiveAsync(closed, storage.GetDraftPath(closed)!),
            second.ArchiveAsync(closed, storage.GetDraftPath(closed)!));

        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Single(await first.GetEntriesAsync());
    }

    [Fact]
    public async Task ReArchiveRepairsMissingOrCorruptArchiveWithoutRemovingThePlaintextSource()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var archive = new DraftArchiveService(storage.RootDirectory);
        var closed = await storage.SaveClosedDraftAsync(new SessionTab(9, null, TextEncodingKind.Utf8)
        {
            ClosedAtMs = DateTimeOffset.UtcNow.AddHours(-8).ToUnixTimeMilliseconds()
        }, "recoverable draft");
        var original = await archive.ArchiveAsync(closed, storage.GetDraftPath(closed)!);
        var path = Path.Combine(storage.RootDirectory, "drafts-archive", original.Id + ".zip");
        await File.WriteAllTextAsync(path, "corrupt");

        var repaired = await archive.ArchiveAsync(closed, storage.GetDraftPath(closed)!);

        Assert.NotEqual(original.Id, repaired.Id);
        Assert.Equal("recoverable draft", await storage.LoadDraftAsync(closed));
        Assert.Equal("recoverable draft", await storage.LoadDraftAsync(await archive.RestoreAsync(repaired)));
        Assert.Single(await archive.GetEntriesAsync());
    }

    [Fact]
    public async Task ArchiveChecksumFailureLeavesPlaintextAndIndexUntouched()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);
        var archive = new DraftArchiveService(storage.RootDirectory);
        var closed = await storage.SaveClosedDraftAsync(new SessionTab(10, null, TextEncodingKind.Utf8), "original text");
        var source = storage.GetDraftPath(closed)!;
        await File.WriteAllTextAsync(source, "changed outside the application");

        await Assert.ThrowsAsync<InvalidDataException>(() => archive.ArchiveAsync(closed, source));

        Assert.Equal("changed outside the application", await File.ReadAllTextAsync(source));
        Assert.Empty(await archive.GetEntriesAsync());
        Assert.Empty(Directory.GetFiles(Path.Combine(storage.RootDirectory, "drafts-archive"), "*.zip"));
    }
}
