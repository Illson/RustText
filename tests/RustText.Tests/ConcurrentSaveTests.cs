using System.Security.Cryptography;
using System.Text;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class ConcurrentSaveTests
{
    [Fact]
    public async Task LfSnapshotKeepsEncoderStateAcrossCrAndSurrogateBoundaries()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "lf.txt");
        const int block = 32 * 1024;
        var text = new string('\n', block - 1) + "😀" + new string('x', block - 2)
            + "\r\n" + new string('\n', block * 2) + "end";
        using var reader = new StringReader(text);
        var result = await DocumentFiles.SaveSnapshotAsync(path, reader, TextEncodingKind.Utf8, LineEndingKind.Lf,
            null, null, default);
        Assert.Equal(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")), await File.ReadAllBytesAsync(path));
        Assert.Equal(await DocumentFiles.GetStampAsync(path), result.Stamp);
        Assert.True(result.ValidUtf8);
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Utf8Bom)]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    [InlineData(TextEncodingKind.Windows1251)]
    public async Task SnapshotMatchesOriginalEncoderAcrossBlockBoundaries(TextEncodingKind encoding)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "mixed.txt");
        const int block = 32 * 1024;
        var text = new string('я', block - 1) + "\r\n\n" + new string('x', block - 3)
            + (encoding == TextEncodingKind.Windows1251 ? "Ёж" : "😀") + "\n\r\r\n\nконец\r";
        FileStamp? previous = null;
        foreach (var ending in Enum.GetValues<LineEndingKind>())
        {
            System.Collections.Immutable.ImmutableArray<LineEndingKind> map = ending == LineEndingKind.Mixed
                ? [LineEndingKind.Cr, LineEndingKind.Lf, LineEndingKind.CrLf, LineEndingKind.Cr] : [];
            var expected = DocumentFiles.Encode(text, encoding, ending, map);
            using var reader = new StringReader(text);
            var saved = await DocumentFiles.SaveSnapshotAsync(path, reader, encoding, ending, previous, map, default);
            Assert.Equal(expected, await File.ReadAllBytesAsync(path));
            Assert.Equal(await DocumentFiles.GetStampAsync(path), saved.Stamp);
            Assert.Equal(encoding is TextEncodingKind.Utf8 or TextEncodingKind.Utf8Bom, saved.ValidUtf8);
            previous = saved.Stamp;
        }
    }

    [Theory]
    [InlineData(32767)]
    [InlineData(32768)]
    [InlineData(32769)]
    [InlineData(2 * 1024 * 1024)]
    public async Task FailedSnapshotNeverReplacesTargetOrLeavesPartialData(int length)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "kept.txt");
        await File.WriteAllTextAsync(path, "before");
        var stamp = await DocumentFiles.GetStampAsync(path);
        var prefix = new string('a', length);
        Task Save(TextReader reader, CancellationToken token = default) =>
            DocumentFiles.SaveSnapshotAsync(path, reader, TextEncodingKind.Utf8, LineEndingKind.Lf, stamp, null, token);

        await Assert.ThrowsAsync<EncoderFallbackException>(() => Save(new StringReader(prefix + "\ud800")));
        Assert.Equal(stamp, await DocumentFiles.GetStampAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));
        using var stop = new CancellationTokenSource();
        using var canceled = new CancelAfterRead(prefix, stop, atEnd: length <= 32 * 1024 + 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Save(canceled, stop.Token));
        Assert.Equal(stamp, await DocumentFiles.GetStampAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));
        await Save(new StringReader(prefix + "😀\r\n"));
        Assert.Equal(prefix + "😀\n", await File.ReadAllTextAsync(path));
        stamp = await DocumentFiles.GetStampAsync(path);
        var external = prefix + "other";
        await File.WriteAllTextAsync(path, external);
        File.SetLastWriteTimeUtc(path, stamp.LastWriteUtc);
        await Assert.ThrowsAsync<IOException>(() => Save(new StringReader(prefix)));
        Assert.Equal(external, await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));
    }

    private sealed class CancelAfterRead(string text, CancellationTokenSource stop, bool atEnd) : StringReader(text)
    {
        public override int Read(char[] buffer, int index, int count)
        {
            var read = base.Read(buffer, index, count);
            if (!atEnd || read == 0) stop.Cancel();
            return read;
        }
    }

    [Fact]
    public async Task NulInLastBlockRequiresNormalWatcherValidation()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "nul.txt");
        using var reader = new StringReader(new string('t', 70000) + "\0");
        var saved = await DocumentFiles.SaveSnapshotAsync(path, reader, TextEncodingKind.Utf8Bom, LineEndingKind.Lf, null, null, default);
        Assert.False(saved.ValidUtf8);
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentFiles.ReadAsync(path));
    }

    [Fact]
    public async Task SaveDetectsChangedLastBytePastFullBlocksWithSameLengthAndTimestamp()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "changed.txt");
        var prefix = new string('a', 128 * 1024);
        await File.WriteAllTextAsync(path, prefix + "1");
        var expected = await DocumentFiles.GetStampAsync(path);
        await File.WriteAllTextAsync(path, prefix + "2");
        File.SetLastWriteTimeUtc(path, expected.LastWriteUtc);
        Assert.Equal(expected.LastWriteUtc, File.GetLastWriteTimeUtc(path));
        Assert.Equal(expected.Length, new FileInfo(path).Length);

        await Assert.ThrowsAsync<IOException>(() =>
            DocumentFiles.SaveAsync(path, "mine", TextEncodingKind.Utf8, LineEndingKind.Lf, expected));

        Assert.Equal(prefix + "2", await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task ConcurrentSavesWithSameStamp_OnlyOneCommitsAndReturnsItsPayloadStamp()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "shared.txt");
        await File.WriteAllTextAsync(path, new string('o', 6 * 1024 * 1024));
        var expected = await DocumentFiles.GetStampAsync(path);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = Enumerable.Range(0, 4).Select(i => SaveAsync(new string((char)('A' + i), 128 * 1024))).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(writes);

        var saved = Assert.Single(results, result => result.Stamp is not null);
        Assert.All(results.Where(result => result.Stamp is null), result => Assert.IsAssignableFrom<IOException>(result.Error));
        Assert.Equal(Encoding.UTF8.GetByteCount(saved.Text), saved.Stamp!.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(saved.Text))), saved.Stamp.Sha256);
        Assert.Equal(saved.Stamp, await DocumentFiles.GetStampAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(directory.Path));

        async Task<(string Text, FileStamp? Stamp, Exception? Error)> SaveAsync(string text)
        {
            try
            {
                await start.Task;
                var stamp = await DocumentFiles.SaveAsync(path, text, TextEncodingKind.Utf8,
                    LineEndingKind.Lf, expected);
                return (text, stamp, null);
            }
            catch (IOException error)
            {
                return (text, null, error);
            }
        }
    }

    [Fact]
    public async Task ConcurrentSaveAsCalls_DoesNotReplaceTheFirstCreatedFile()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "new.txt");
        var firstText = new string('x', 1024 * 1024);
        var secondText = new string('y', 1024 * 1024);

        var results = await Task.WhenAll(
            TrySaveAsAsync(firstText),
            TrySaveAsAsync(secondText));

        var saved = Assert.Single(results, result => result.Stamp is not null);
        var rejected = Assert.Single(results, result => result.Error is not null);
        Assert.IsType<IOException>(rejected.Error);
        Assert.Equal(saved.Text, await File.ReadAllTextAsync(path));
        Assert.Equal(saved.Stamp, await DocumentFiles.GetStampAsync(path));
        Assert.Empty(Directory.EnumerateFiles(directory.Path, ".new.txt.*.pending"));

        async Task<(string Text, FileStamp? Stamp, Exception? Error)> TrySaveAsAsync(string text)
        {
            try
            {
                var stamp = await DocumentFiles.SaveAsync(path, text, TextEncodingKind.Utf8,
                    LineEndingKind.Lf, expectedStamp: null);
                return (text, stamp, null);
            }
            catch (IOException error)
            {
                return (text, null, error);
            }
        }
    }

    [Fact]
    public async Task CancelledSave_LeavesOriginalFileAndNoPendingFile()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "cancelled.txt");
        await File.WriteAllTextAsync(path, "keep this");
        var original = await File.ReadAllBytesAsync(path);
        var expected = await DocumentFiles.GetStampAsync(path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentFiles.SaveAsync(path,
            "replacement", TextEncodingKind.Utf8, LineEndingKind.Lf,
            expected, cancellationToken: cancellation.Token));

        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.EnumerateFiles(directory.Path, ".cancelled.txt.*.pending"));
    }

    [Fact]
    public async Task ReplacementThatFindsANewerFileKeepsTheDisplacedBytes()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "note.txt");
        var staged = Path.Combine(directory.Path, "staged.tmp");
        await File.WriteAllTextAsync(path, "original");
        await File.WriteAllTextAsync(staged, "editor edit");
        using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        File.Move(path, Path.Combine(directory.Path, "old.txt"));
        await File.WriteAllTextAsync(path, "external edit");

        var error = Assert.Throws<IOException>(() => DocumentFiles.PublishReplacement(staged, path,
            backup => File.ReadAllText(backup) == "original"));

        var savedExternal = Assert.Single(Directory.GetFiles(directory.Path, ".rusttext-replaced-*.bak"));
        Assert.Contains(savedExternal, error.Message);
        Assert.Equal("external edit", await File.ReadAllTextAsync(savedExternal));
        Assert.Equal("editor edit", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task FailedSaveWithStaleStampLeavesExternalContentAndAllowsRetry()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "retry.txt");
        await File.WriteAllTextAsync(path, "original");
        var stale = await DocumentFiles.GetStampAsync(path);
        await File.WriteAllTextAsync(path, "external update");

        await Assert.ThrowsAsync<IOException>(() => DocumentFiles.SaveAsync(path, "editor text",
            TextEncodingKind.Utf8, LineEndingKind.Lf, stale));

        Assert.Equal("external update", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.EnumerateFiles(directory.Path, ".retry.txt.*.pending"));

        var current = await DocumentFiles.GetStampAsync(path);
        var saved = await DocumentFiles.SaveAsync(path, "editor text", TextEncodingKind.Utf8,
            LineEndingKind.Lf, current);

        Assert.Equal("editor text", await File.ReadAllTextAsync(path));
        Assert.Equal(saved.Sha256, (await DocumentFiles.GetStampAsync(path)).Sha256);
        Assert.Empty(Directory.EnumerateFiles(directory.Path, ".retry.txt.*.pending"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratorDoesNotReplaceANewerEditorSave(bool existing)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "generated.txt");
        if (existing) await File.WriteAllTextAsync(path, "old content");
        var expected = existing ? await DocumentFiles.GetStampAsync(path) : null;
        var progress = new SaveDuringGeneration(() =>
            DocumentFiles.SaveAsync(path, "new editor save", TextEncodingKind.Utf8, LineEndingKind.Lf, expected)
                .GetAwaiter().GetResult());
        var generator = new LineGenerator("row-{int_from_1}", 3);

        await Assert.ThrowsAnyAsync<IOException>(() => generator.GenerateFileAsync(path, expected, progress, CancellationToken.None));

        Assert.Equal("new editor save", await File.ReadAllTextAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(directory.Path));

        var current = await DocumentFiles.GetStampAsync(path);
        await generator.GenerateFileAsync(path, current, null, CancellationToken.None);
        Assert.Equal("row-1\nrow-2\nrow-3", await File.ReadAllTextAsync(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(directory.Path));
    }

    private sealed class SaveDuringGeneration(Action save) : IProgress<double>
    {
        public void Report(double progress)
        {
            if (progress == 1) save();
        }
    }
}
