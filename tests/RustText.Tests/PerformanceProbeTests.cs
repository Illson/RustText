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
    [Fact]
    public void RequiresEveryDisplayedLogRow()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "events.log");
        var rows = Enumerable.Range(1, RustText.Demo.Logs.LogDataReader.DefaultPageSize).Select(i => $"Запись {i}").ToArray();
        File.WriteAllText(path, string.Concat(rows.Select((row, i) => row + (i % 2 == 0 ? "\r\n" : "\n"))) + "next");
        var expected = string.Join(Environment.NewLine, rows);
        ProbeChecks.FirstPage(expected, path);
        foreach (var bad in new[] { "", expected[..^1], string.Join(Environment.NewLine, rows.Skip(1)), expected + "\r\nnext" })
            Assert.Throws<InvalidDataException>(() => ProbeChecks.FirstPage(bad, path));
    }

    [Fact]
    public async Task RequiresLoadableBackgroundDraft()
    {
        using var directory = new TempDirectory();
        var store = StorageService.OpenForTesting(directory.Path);
        var tab = new SessionTab(2, null, TextEncodingKind.Utf8);
        await store.SaveSessionAsync(new SessionState([tab]), new Dictionary<long, string> { [2] = "draft-2" });
        var saved = (await store.LoadSessionAsync())!.Tabs.Single();
        Task Check(string? text, SessionTab? pending) => ProbeChecks.DraftAsync(2, text, pending, store, CancellationToken.None);
        await Check("draft-2", null);
        await Check(null, saved);
        await Assert.ThrowsAsync<InvalidDataException>(() => Check("wrong", saved));
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(null, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(null, tab));
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(null, saved with { Id = 3 }));
        await File.WriteAllTextAsync(store.GetDraftPath(saved)!, "draft-3");
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(null, saved));
    }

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
