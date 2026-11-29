using System.Collections.Immutable;
using RustText.Demo;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class OpenedFileTextTests
{
    [Theory]
    [InlineData(TextEncodingKind.Utf8, true)]
    [InlineData(TextEncodingKind.Utf8Bom, true)]
    [InlineData(TextEncodingKind.Utf16LittleEndian, true)]
    [InlineData(TextEncodingKind.Utf16BigEndian, true)]
    [InlineData(TextEncodingKind.Windows1251, false)]
    public void BlockDecoderPreservesMixedEndingsAcrossBlocks(TextEncodingKind encoding, bool detectEncoding)
    {
        var text = new string('x', 32 * 1024 - 1) + "\nЁж\nстрока\n\nхвост\n";
        ImmutableArray<LineEndingKind> endings = [LineEndingKind.CrLf, LineEndingKind.Cr,
            LineEndingKind.Lf, LineEndingKind.CrLf, LineEndingKind.Cr];
        var expected = DocumentFiles.Encode(text, encoding, LineEndingKind.Mixed, endings);
        var stamp = new FileStamp(expected.Length, DateTime.UnixEpoch, "");

        var loaded = OpenedFileText.DecodeInBlocks(expected, stamp, detectEncoding ? null : encoding, default);

        var actual = new string(loaded.Text.ToArray());
        Assert.Equal(text, actual);
        Assert.Equal(text.Length, loaded.Length);
        Assert.Equal(encoding, loaded.Format.Encoding);
        Assert.Equal(LineEndingKind.Mixed, loaded.Format.Ending);
        Assert.Equal(expected, DocumentFiles.Encode(actual, loaded.Format.Encoding, loaded.Format.Ending,
            loaded.Format.MixedEndings!.ToImmutableArray()));
    }

    [Theory]
    [InlineData(new byte[] { 0xD0, 0x0A })]
    [InlineData(new byte[] { 0x00, 0x41 })]
    [InlineData(new byte[] { 0x41, 0xD0 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x41, 0x00, 0x00, 0xD8 })]
    [InlineData(new byte[] { 0xFE, 0xFF, 0x00, 0x41, 0x00 })]
    public void BlockDecoderRejectsInvalidAndNulText(byte[] bytes)
    {
        var stamp = new FileStamp(bytes.Length, DateTime.UnixEpoch, "");
        Assert.Throws<InvalidDataException>(() => OpenedFileText.DecodeInBlocks(bytes, stamp, null, default));
    }
}
