using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AvaloniaEdit.Document;

namespace RustText.Demo;

internal static class ProbeChecks
{
    public static void FirstPage(string? displayed, string path)
    {
        var rows = File.ReadLines(path).Take(Logs.LogDataReader.DefaultPageSize).ToArray();
        if (rows.Length != Logs.LogDataReader.DefaultPageSize || displayed != string.Join(Environment.NewLine, rows))
            throw new InvalidDataException("Incorrect first log page.");
    }

    public static async Task DraftAsync(long id, string? text, SessionTab? deferred, StorageService storage, CancellationToken token)
    {
        if (text is null && deferred is { DraftRef: not null } && deferred.Id == id)
            text = await storage.LoadDraftAsync(deferred, token);
        if (text != $"draft-{id}") throw new InvalidDataException($"Missing or incorrect draft {id}.");
    }

    public static void Document(TextDocument document, string path)
    {
        using var expected = File.OpenText(path);
        using var actual = document.CreateReader();
        var lines = 1;
        var offset = 0;
        while (expected.Read() is var c && c >= 0)
        {
            if (c == '\r')
            {
                if (expected.Peek() == '\n') expected.Read();
                c = '\n';
            }
            if (c == '\n') lines++;
            if (actual.Read() != c) throw new InvalidDataException($"Document differs at offset {offset}.");
            offset++;
        }
        if (actual.Read() != -1 || document.TextLength != offset || document.LineCount != lines)
            throw new InvalidDataException("Unexpected document length or line count.");
    }

    public static void Minimap(RenderTargetBitmap bitmap)
    {
        var size = bitmap.PixelSize;
        if (size.Width < 16 || size.Height < 16) throw new InvalidDataException("Missing minimap area.");
        using var pixels = new WriteableBitmap(size, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frame = pixels.Lock();
        bitmap.CopyPixels(frame);
        var row = new int[size.Width];
        var inkRows = 0;
        var markerRows = 0;
        for (var y = 0; y < size.Height; y++)
        {
            Marshal.Copy(frame.Address + y * frame.RowBytes, row, 0, row.Length);
            // actions.txt leaves the right margin clear; the viewport border spans both edges.
            var background = row[^5];
            if (row[0] != background && row[^1] != background) markerRows++;
            if (row.AsSpan(3, row.Length / 2).ContainsAnyExcept(background)) inkRows++;
        }
        if (inkRows < size.Height / 8 || markerRows < 4 || markerRows > size.Height / 2)
            throw new InvalidDataException($"Missing minimap content or viewport: {inkRows} ink rows, {markerRows} border rows.");
    }
}
