using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class TextOperationTests
{
    [Fact]
    public void MinimapKeepsSparseMatchesWithinOneOffsetBucket()
    {
        var content = "needle" + new string(' ', 20) + "needle" + new string('x', 200_000);
        var matcher = new TextMatcher(new("needle", false, false, false));
        var result = TextOperations.Find(content, matcher, resultLimit: 1, cancellationToken: default, minimapLineCount: 1);

        Assert.Equal([0, 26], result.MinimapOffsets);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ReplaceAllRejectsOutputThatExceedsTheEditorLimit(bool regex, bool mixedEndings)
    {
        var input = new string('x', 4096);
        var matcher = new TextMatcher(new("x", regex, true, false));
        var replacement = regex ? "$_" : new string('y', 4096);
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

        var loaded = await DocumentFiles.ReadAsync(path, kind == TextEncodingKind.Windows1251 ? kind : null);
        Assert.Equal("ЁЖ\nстрока\n\nхвост\n", loaded.Text);
        Assert.Equal(kind, loaded.Encoding);
        Assert.Equal(LineEndingKind.Mixed, loaded.LineEnding);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), loaded.Stamp.Sha256);
        Assert.Equal(bytes.LongLength, loaded.Stamp.Length);
        Assert.Equal(loaded.Stamp, await DocumentFiles.GetStampAsync(path));
        Assert.Equal(bytes, DocumentFiles.Encode(loaded.Text, loaded.Encoding, loaded.LineEnding, loaded.OriginalLineEndings));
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
