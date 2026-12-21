using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AvaloniaEdit.Document;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class PerformanceProbeTests
{
    [Theory]
    [InlineData("[\r\n\"текст😀\",\n42\r\n]")]
    [InlineData("[\"текст😀\",42]")]
    [InlineData("текст😀\r\nстрока\n")]
    public Task ChecksEveryCharacterOfTheNormalizedFixture(string source) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "input.txt");
        await File.WriteAllTextAsync(path, source);
        var text = source.ReplaceLineEndings("\n");
        ProbeChecks.Document(new TextDocument(text), path);
        foreach (var damaged in new[] { "[]", text.Replace('т', 'a'), text[..^1], text + "!" })
            Assert.Throws<InvalidDataException>(() => ProbeChecks.Document(new TextDocument(damaged), path));
    });

    [Fact]
    public Task RequiresBothPreviewAndViewportPixels() => HeadlessTests.RunAsync(_ =>
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(72, 200));
        Assert.Throws<InvalidDataException>(() => ProbeChecks.Minimap(bitmap));
        foreach (var ink in new[] { false, true })
        foreach (var marker in new[] { false, true })
        {
            using (var context = bitmap.CreateDrawingContext())
            {
                context.FillRectangle(Brushes.White, new Rect(0, 0, 72, 200));
                if (ink)
                    for (var y = 3; y < 197; y += 2)
                        context.FillRectangle(Brushes.Black, new Rect(3, y, 42, 1));
                if (marker) context.DrawRectangle(null, new Pen(Brushes.Blue), new Rect(.5, 10.5, 71, 12));
            }
            if (ink && marker) ProbeChecks.Minimap(bitmap);
            else Assert.Throws<InvalidDataException>(() => ProbeChecks.Minimap(bitmap));
        }
        return Task.CompletedTask;
    });
}
