using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AvaloniaEdit.Document;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class TextOperationTests
{
    [Theory]
    [InlineData("A\rA\n\nB", false, "A\r\n\nB")]
    [InlineData("A\rA\n", true, "A\r\n")]
    public void RemovingDuplicatesKeepsSeparateBreaksWhenJoiningRawCrAndLf(string text, bool followedByLf, string expected)
    {
        var (result, _) = TextOperations.TryRemoveDuplicateLines(text, null, 0, followedByLf, default);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task SnapshotVerificationHonorsCancellation()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "unchanged.txt");
        await File.WriteAllTextAsync(path, "text");
        var original = await DocumentFiles.ReadAsync(path);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DocumentFiles.ReadSnapshotAsync(path, null, original.Stamp, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void MinimapKeepsSparseMatchesWithinOneOffsetBucket()
    {
        var content = "needle" + new string(' ', 20) + "needle" + new string('x', 200_000);
        var matcher = new TextMatcher(new("needle", false, false, false));
        var result = TextOperations.Find(content, matcher, resultLimit: 1, cancellationToken: default, minimapLineCount: 1);

        Assert.Equal([0, 26], result.MinimapOffsets);
    }

    [Fact]
    public void ReplaceAllRegexWithLookbehindInLargeJsonLines()
    {
        const int lines = 31_328;
        const string value = "abcdefghijklmnopqrstuvwxyz0123";
        const string replacement = "redacted";
        var line = $$"""{"message":"{{new string('x', 330)}}","oauth":"{{value}}","id":123}""" + "\n";
        var input = string.Concat(Enumerable.Repeat(line, lines));
        var matcher = new TextMatcher(new("""(?<=oauth":")[^"]{30}""", true, false, false));

        var result = TextOperations.ReplaceAll(input, matcher, replacement, expandGroups: true);

        Assert.Equal(lines, result.Count);
        Assert.Equal(input.Replace(value, replacement, StringComparison.Ordinal), result.Text);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ReplaceAllRejectsOutputThatExceedsTheEditorLimit(bool regex, bool mixedEndings)
    {
        // One expansion fits exactly. The second exceeds the limit by a single character.
        var input = string.Create(TextOperations.MaximumEditorCharacters - 1, 'x', static (text, match) =>
        {
            text.Fill('a');
            text[0] = text[^1] = match;
        });
        var matcher = new TextMatcher(new("x", regex, true, false));
        var replacement = regex ? "$&$&" : "yy";
        Assert.Throws<InvalidDataException>(() => TextOperations.ReplaceAll(input, matcher, replacement, regex,
            originalEndings: mixedEndings ? System.Collections.Immutable.ImmutableList<LineEndingKind>.Empty : null));
    }

    [Theory]
    [InlineData("(x+)", "$1")]
    [InlineData("(?<a\u200Cb>x+)", "${a\u200Cb}")]
    public void RegexExpansionIsCheckedBeforeMaterializingOneLargeMatch(string pattern, string substitution)
    {
        var input = new string('x', 4096);
        var matcher = new TextMatcher(new(pattern, true, true, false));
        Assert.Equal(input, matcher.Expression!.Match(input).Result(substitution));
        var replacement = string.Concat(Enumerable.Repeat(substitution, 4096));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => TextOperations.ReplaceAll(input, matcher, replacement, true));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 16 * 1024 * 1024);
    }

    [Fact]
    public void CompleteLiteralIndexNavigatesWithoutReadingTheSnapshotAgain()
    {
        const string text = "K K K key";
        var snapshot = new SearchSnapshot(new StringTextSource(text));
        foreach (var pattern in new[] { "k", "absent" })
        {
            var options = new SearchOptions(pattern, false, false, true);
            var query = TextOperations.BuildRegex(options);
            var matcher = new TextMatcher(options, query);
            var result = TextOperations.Find(text, matcher, 1, default, minimapLineCount: 1);
            snapshot = snapshot.WithNavigationIndex(result, []);
            foreach (var offset in Enumerable.Range(0, text.Length + 1))
            foreach (var backward in new[] { false, true })
                Assert.Equal(TextOperations.FindNext(text, matcher, offset, backward),
                    snapshot.FindNext(options, query, offset, backward, default));
            Assert.False(snapshot.Text.IsValueCreated);
            Assert.Throws<OperationCanceledException>(() =>
                snapshot.FindNext(options, query, 0, true, new CancellationToken(true)));
        }

        var changed = new SearchOptions("K", false, true, false);
        Assert.Equal(new TextMatch(4, 1), snapshot.FindNext(changed, TextOperations.BuildRegex(changed), 1, false, default));
    }

    [Theory]
    [InlineData(2048, 1)]
    [InlineData(2049, 1)]
    [InlineData(2, 0)]
    public void NavigationPreservesOverlapsAndIgnoresIncompleteMarkerLists(int count, int lineCount)
    {
        var text = new string('a', count * 2 + 1);
        var options = new SearchOptions("aa", false, true, false);
        var query = TextOperations.BuildRegex(options);
        var matcher = new TextMatcher(options, query);
        var source = new SearchSnapshot(new TextDocument(text).CreateSnapshot());
        var anchors = new List<int>();
        var summary = source.Find(options, query, 1, default, 0, lineCount, anchors);
        Assert.False(summary.TimedOut);
        Assert.Equal(count, summary.Count);
        var indexed = source.WithNavigationIndex(summary, anchors);
        foreach (var offset in new[] { 0, 1, 2, text.Length - 3, text.Length - 2, text.Length })
        foreach (var backward in new[] { false, true })
            Assert.Equal(TextOperations.FindNext(text, matcher, offset, backward),
                indexed.FindNext(options, query, offset, backward, default));

        var partial = summary with { Count = 1, TimedOut = true, MinimapOffsets = new List<int> { 0 } };
        Assert.Equal(new TextMatch(2, 2), source.WithNavigationIndex(partial, [0]).FindNext(options, query, 2, false, default));
    }

    [Fact]
    public void FreshSnapshotNavigatesLiteralWindowsWithoutCreatingTheFullString()
    {
        const int block = SearchSnapshot.BlockSize;
        foreach (var literal in new[] { "я", "Я😀\n!", "KK", "aba", "Z" + new string('x', block + 3) })
        {
            var text = new string('.', block - 1) + literal + new string('.', block + 1) + literal;
            var document = new TextDocument(text);
            foreach (var exact in new[] { true, false })
            {
                var options = new SearchOptions(literal, false, exact, false);
                var regex = TextOperations.BuildRegex(options);
                var matcher = new TextMatcher(options, regex);
                var snapshot = new SearchSnapshot(document.CreateSnapshot());
                foreach (var backward in new[] { false, true })
                {
                    foreach (var offset in new[] { 0, block - 1, block, text.Length - literal.Length, text.Length - 1, text.Length })
                        Assert.Equal(TextOperations.FindNext(text, matcher, offset, backward),
                            snapshot.FindNext(options, regex, offset, backward, default));
                }
                Assert.False(snapshot.Text.IsValueCreated);
            }
        }
    }

    [Theory]
    [InlineData("K", false, false, false)]
    [InlineData("abc", false, true, true)]
    [InlineData(@"(?<=a)bc", true, false, true)]
    [InlineData("aba", false, false, true)]
    public void NavigationPreservesInvariantFoldingWordBoundariesLookbehindAndOverlaps(
        string pattern, bool regex, bool wholeWord, bool backwards)
    {
        var text = new string('x', SearchSnapshot.BlockSize - 1) + "abc K abc ababa";
        var snapshot = new SearchSnapshot(new TextDocument(text).CreateSnapshot());
        var options = new SearchOptions(pattern, regex, false, wholeWord);
        var query = TextOperations.BuildRegex(options);
        foreach (var offset in new[] { 0, SearchSnapshot.BlockSize, text.Length })
            Assert.Equal(TextOperations.FindNext(text, new TextMatcher(options), offset, backwards),
                snapshot.FindNext(options, query, offset, backwards, default));
        Assert.Throws<OperationCanceledException>(() => snapshot.FindNext(options, query, 0, backwards, new CancellationToken(true)));
    }

    [Fact]
    public void BlockNavigationSeesTheCapturedRevisionAndWrapsAcrossTheCaret()
    {
        var text = new string('.', SearchSnapshot.BlockSize * 2) + "🍏ёж";
        var document = new TextDocument(text);
        var snapshot = new SearchSnapshot(document.CreateSnapshot());
        document.Text = "unrelated";
        foreach (var pattern in new[] { "🍏ёж", "missing" })
        {
            var options = new SearchOptions(pattern, false, true, false);
            var query = TextOperations.BuildRegex(options);
            foreach (var offset in new[] { 0, text.Length - 2, text.Length })
            foreach (var backward in new[] { false, true })
                Assert.Equal(TextOperations.FindNext(text, new TextMatcher(options), offset, backward),
                    snapshot.FindNext(options, query, offset, backward, default));
        }
        Assert.False(snapshot.Text.IsValueCreated);
    }

    [Fact]
    public void FirstSearchHitIsDeliveredBeforeReadingTheNextBlock()
    {
        var delivered = new List<SearchHit>();
        var matcher = new TextMatcher(new("hit", false, false, false));
        var result = TextOperations.Find(Blocks(), 12, matcher, 100, default, 0, 3, null, delivered.Add);
        Assert.Equal(3, result.Count);
        Assert.Equal(result.Hits[0], Assert.Single(delivered));
        Assert.Equal([0, 4, 8], result.MinimapOffsets);

        IEnumerable<SearchBlock> Blocks()
        {
            yield return new("hit\n".AsMemory(), 0, 0, 4);
            Assert.Equal(new SearchHit(0, 3, 1, "hit"), Assert.Single(delivered));
            yield return new("hit\nhit\n".AsMemory(), 4, 4, 12);
        }
    }

    [Fact]
    public void LiteralSnapshotSearchKeepsPreviewsCountsMarkersCaretsAndNonOverlappingBackwardsJumps()
    {
        const int block = SearchSnapshot.BlockSize;
        var longPattern = "Q" + new string('a', block * 2 - 2) + "Q";
        var text = new string('.', block - 2) + "ababa\nЯ🍏\n" + new string('x', block - 9) +
            "KKk\n" + longPattern + longPattern + "\n" +
            string.Concat(Enumerable.Repeat("abaBA ababa Kk\n", 2400)) + "Я🍏";
        var document = new TextDocument(text);
        foreach (var pattern in new[] { "aba", "k", "Я🍏", "🍏\n", "x", "\n", longPattern, "absent" })
        foreach (var exact in new[] { true, false })
        {
            var options = new SearchOptions(pattern, false, exact, false);
            var regex = TextOperations.BuildRegex(options);
            var snapshot = new SearchSnapshot(document.CreateSnapshot());
            var matcher = new TextMatcher(options, regex);
            var expectedAnchors = new List<int>();
            var anchors = new List<int>();
            var expected = TextOperations.Find(text, matcher, 100, default, 30000, document.LineCount, expectedAnchors);
            var actual = snapshot.Find(options, regex, 100, default, 30000, document.LineCount, anchors);
            Assert.False(actual.TimedOut);
            Assert.Equal(expected.Count, actual.Count);
            Assert.Equal(expected.Hits, actual.Hits);
            Assert.Equal(expected.Carets, actual.Carets);
            Assert.Equal(expected.MinimapOffsets, actual.MinimapOffsets);
            Assert.Equal(expectedAnchors, anchors);
            foreach (var hit in actual.Hits)
            {
                var line = document.GetLineByOffset(hit.Offset);
                var begin = Math.Max(hit.Offset - 40, line.Offset);
                Assert.Equal(line.LineNumber, hit.Line);
                Assert.Equal(text[begin..Math.Min(line.EndOffset, begin + 180)], hit.Preview);
            }
            snapshot = snapshot.WithNavigationIndex(actual, anchors);
            foreach (var offset in new[] { 0, block, 2 * block, anchors.LastOrDefault(), text.Length })
                Assert.Equal(TextOperations.FindNext(text, matcher, offset, true),
                    snapshot.FindNext(options, regex, offset, true, default));
            Assert.False(snapshot.Text.IsValueCreated);
        }
    }

    [Fact]
    public void SnapshotMissWithNoPreviewsUsesBoundedStorageAndHonorsCancellation()
    {
        var snapshot = new SearchSnapshot(new TextDocument(new string('a', 2 * 1024 * 1024)).CreateSnapshot());
        var options = new SearchOptions("aaab", false, true, false);
        var regex = TextOperations.BuildRegex(options);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = snapshot.Find(options, regex, 0, default, 0, 0, null);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.Count);
        Assert.True(allocated < 512 * 1024, $"Allocated {allocated:N0} bytes on a miss.");
        Assert.Throws<OperationCanceledException>(() => snapshot.Find(options, regex, 0, new(true), 0, 0, null));
        Assert.False(snapshot.Text.IsValueCreated);
    }

    [Fact]
    public void FullLiteralSearchMatchesInvariantRegexThroughAsciiAndUnicodeBoundaries()
    {
        foreach (var text in new[] { "abABA\\.+\nKk KI\tk\nAAA", "abABA\\.+\nKK KI\tk\nAAA", "İıiI Жж 𐐀𐐨" })
        foreach (var pattern in new[] { "aba", "a", "\\.+", "k", "i", "k\nA", "ж", "𐐨" })
        {
            var options = new SearchOptions(pattern, false, false, false);
            var expected = TextOperations.BuildRegex(options).Matches(text).Select(m => (m.Index, m.Length));
            var actual = TextOperations.Find(text, new TextMatcher(options), 100, default);
            Assert.Equal(expected, actual.Hits.Select(m => (m.Offset, m.Length)));
        }
    }

    [Fact]
    public void BackwardIndexKeepsOverlapsWrapAndInvariantCaseSemantics()
    {
        var text = string.Concat(Enumerable.Repeat("aBaBa:ABA:KkK:kk\n", 600));
        foreach (var query in new[] { "aba", "kK", "missing" })
        {
            var matcher = new TextMatcher(new(query, false, false, false));
            var anchors = new List<int>();
            var summary = TextOperations.Find(text, matcher, 1, default, anchors: anchors);
            Assert.False(summary.TimedOut);
            Assert.Equal((summary.Count + 255) / 256, anchors.Count);
            foreach (var offset in anchors.Prepend(0).Append(text.Length).SelectMany(i => new[] { i - 1, i, i + 1 }))
            {
                Assert.Equal(TextOperations.FindNext(text, matcher, offset, true),
                    TextOperations.FindNext(text, matcher, offset, true, anchors));
            }
            Assert.Throws<OperationCanceledException>(() =>
                TextOperations.FindNext(text, matcher, 0, true, anchors, new CancellationToken(true)));
        }
    }

    [Fact]
    public void OrdinalEditorMatchesAreNonoverlappingAndWrapFromTheSameOffsets()
    {
        const string text = "ababa\naba ABa";
        var matcher = new TextMatcher(new("aba", false, true, false));
        var result = TextOperations.Find(text, matcher, 2, default, 2);

        Assert.Equal([0, 6], result.Hits.Select(hit => hit.Offset));
        Assert.Equal([1, 2], result.Hits.Select(hit => hit.Line));
        Assert.Equal("ababa", result.Hits[0].Preview);
        Assert.Equal(2, result.Count);
        Assert.Equal(new TextMatch(2, 3), TextOperations.FindNext(text, matcher, 1, false));
        Assert.Equal(new TextMatch(0, 3), TextOperations.FindNext(text, matcher, 3, true));
        Assert.Equal(new TextMatch(6, 3), TextOperations.FindNext(text, matcher, 0, true));

        Assert.Equal(new ReplaceAllResult("$&ba\n$& ABa", 2), TextOperations.ReplaceAll(text, matcher, "$&", false));
        var missing = new TextMatcher(new("none", false, true, false));
        Assert.Same(text, TextOperations.ReplaceAll(text, missing, "", false).Text);
        Assert.Throws<OperationCanceledException>(() => TextOperations.ReplaceAll(text, missing, "", false, new(true)));
    }

    [Fact]
    public void PreviousLiteralMatchWrapsAndCanContainTheCursor()
    {
        const string text = "INFO info INFO";
        var matcher = new TextMatcher(new("INFO", false, true, false));

        Assert.Equal(new TextMatch(10, 4), TextOperations.FindNext(text, matcher, 0, true));
        Assert.Equal(new TextMatch(0, 4), TextOperations.FindNext(text, matcher, 10, true));
        Assert.Equal(new TextMatch(10, 4), TextOperations.FindNext(text, matcher, 11, true));
        Assert.Null(TextOperations.FindNext("info", matcher, 2, true));
    }

    [Theory]
    [InlineData(" { \"a\" : [ -0, 1e+05, 0.00100, {}, [], null ], \"a\": \"текст <>\" } ")]
    [InlineData("[true, false, 3, {\"items\":[{\"a\": \"x\"}]}]")]
    [InlineData("\"plain string\"")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\uFEFF {\"escaped\\u002Fproperty\":\"quote\\\" and \\u0416\", \"sep\":\"\u2028\"}")]
    public void JsonFormattingMatchesSystemTextJsonWriter(string text)
    {
        using var input = JsonDocument.Parse(text.TrimStart('\uFEFF'));
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions
        {
            Indented = true,
            MaxDepth = 128,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            input.WriteTo(writer);
        }
        Assert.Equal(Encoding.UTF8.GetString(bytes.ToArray()), TextOperations.FormatJson(text, "data.json"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\uFEFF  \n")]
    [InlineData("[] true")]
    [InlineData("{\"а\": [2,]}")]
    public void JsonValidatorAndFormatterBothRejectInvalidInput(string text)
    {
        Assert.NotNull(TextOperations.ValidateJson(text, "data.json"));
        Assert.ThrowsAny<JsonException>(() => TextOperations.FormatJson(text, "data.json"));
    }

    [Fact]
    public void JsonRejectsUnpairedUtf16InsteadOfSilentlyReplacingIt()
    {
        const string input = """{"value": "a"}""";
        var invalid = input.Replace('a', '\uD800');
        Assert.ThrowsAny<ArgumentException>(() => TextOperations.ValidateJson(invalid, "data.json"));
        Assert.ThrowsAny<ArgumentException>(() => TextOperations.FormatJson(invalid, "data.json"));
    }

    [Theory]
    [InlineData(LineEndingKind.CrLf, "\r\n")]
    [InlineData(LineEndingKind.Cr, "\r")]
    [InlineData(LineEndingKind.Lf, "\n")]
    public void SaveWithUniformEndingsPreservesTextAndBom(LineEndingKind ending, string delimiter)
    {
        const string input = "Ёж\r\n\nстрока 😀\rпоследняя";
        var expected = $"Ёж{delimiter}{delimiter}строка 😀{delimiter}последняя";
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(expected)];

        Assert.Equal(bytes, DocumentFiles.Encode(input, TextEncodingKind.Utf8Bom, ending));
        Assert.Equal(bytes, DocumentFiles.Encode(input, TextEncodingKind.Utf8Bom, ending, []));
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8)]
    [InlineData(TextEncodingKind.Utf8Bom)]
    [InlineData(TextEncodingKind.Utf16LittleEndian)]
    [InlineData(TextEncodingKind.Utf16BigEndian)]
    [InlineData(TextEncodingKind.Windows1251)]
    public async Task ReadSnapshotPreservesExactBytesStampAndMixedEndings(TextEncodingKind kind)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "mixed.txt");
        var bytes = DocumentFiles.Encode("ЁЖ\nстрока\n\nхвост\n", kind, LineEndingKind.Mixed,
            [LineEndingKind.CrLf, LineEndingKind.Cr, LineEndingKind.Lf, LineEndingKind.CrLf]);
        await File.WriteAllBytesAsync(path, bytes);

        TextEncodingKind? requested = kind == TextEncodingKind.Windows1251 ? kind : null;
        var loaded = await DocumentFiles.ReadAsync(path, requested);
        Assert.Equal("ЁЖ\nстрока\n\nхвост\n", loaded.Text);
        Assert.Equal(kind, loaded.Encoding);
        Assert.Equal(LineEndingKind.Mixed, loaded.LineEnding);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), loaded.Stamp.Sha256);
        Assert.Equal(bytes.LongLength, loaded.Stamp.Length);
        Assert.Equal(loaded.Stamp, await DocumentFiles.GetStampAsync(path));
        Assert.Equal(bytes, DocumentFiles.Encode(loaded.Text, loaded.Encoding, loaded.LineEnding, loaded.OriginalLineEndings));
        Assert.Null(await DocumentFiles.ReadSnapshotAsync(path, requested, loaded.Stamp, CancellationToken.None));
    }

    [Theory]
    [InlineData("😀\r\n\r\nконец", "😀\n\nконец", LineEndingKind.CrLf)]
    [InlineData("😀\r\rконец\r", "😀\n\nконец\n", LineEndingKind.Cr)]
    [InlineData("😀\n\nконец", "😀\n\nконец", LineEndingKind.Lf)]
    public async Task Utf8FileCompactsNewlinesWithoutLosingTextOrDelimiters(string original, string expected, LineEndingKind ending)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "text.txt");
        var bytes = Encoding.UTF8.GetBytes(original);
        await File.WriteAllBytesAsync(path, bytes);

        var loaded = await DocumentFiles.ReadAsync(path);
        Assert.Equal(expected, loaded.Text);
        Assert.Equal(ending, loaded.LineEnding);
        Assert.Equal(bytes, DocumentFiles.Encode(loaded.Text, loaded.Encoding, loaded.LineEnding, loaded.OriginalLineEndings));
    }

    [Theory]
    [InlineData(0xD0, 0xB0)] // A split UTF-8 sequence must remain invalid after CRLF compaction.
    [InlineData(0x00, 0x41)]
    public async Task Utf8FileStillRejectsInvalidTextAfterCompactingNewlines(byte before, byte after)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "invalid.txt");
        await File.WriteAllBytesAsync(path, [before, 0x0D, 0x0A, after]);

        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentFiles.ReadAsync(path));
    }

    [Fact]
    public async Task SnapshotVerificationFindsADifferentBytePastTheFirstRead()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "snapshot.txt");
        var bytes = new byte[256 * 1024 + 1];
        bytes[^1] = 1;
        await File.WriteAllBytesAsync(path, bytes);
        await using var stream = File.OpenRead(path);
        var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);

        Assert.True(await DocumentFiles.MatchesSnapshotAsync(stream, bytes, modified, default));
        bytes[^1] = 2;
        Assert.False(await DocumentFiles.MatchesSnapshotAsync(stream, bytes, modified, default));
    }

    [Fact]
    public async Task SnapshotVerificationRejectsTruncationAfterReadingTheExpectedBytes()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "truncated.txt");
        byte[] bytes = [1, 2, 3];
        await File.WriteAllBytesAsync(path, bytes);
        await using var stream = new TruncatingStream(path);

        Assert.False(await DocumentFiles.MatchesSnapshotAsync(stream, bytes,
            File.GetLastWriteTimeUtc(stream.SafeFileHandle), default));
    }

    private sealed class TruncatingStream(string path) : FileStream(path, FileMode.Open, FileAccess.ReadWrite)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var read = await base.ReadAsync(buffer, token);
            if (read > 0 && Position == Length) SetLength(0);
            return read;
        }
    }
}
