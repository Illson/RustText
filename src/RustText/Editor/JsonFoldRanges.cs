using AvaloniaEdit.Folding;

namespace RustText.Demo.Editor;

internal static class JsonFoldRanges
{
    public static List<NewFolding> Create(ReadOnlySpan<char> text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var foldings = new List<NewFolding>();
        var openDelimiters = new List<(int Offset, char Character)>();
        var lastLineBreak = -1;
        var nextCancellationCheck = 0;

        for (var index = 0; index < text.Length; index++)
        {
            if (index >= nextCancellationCheck)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nextCancellationCheck = index + 4096;
            }

            var character = text[index];
            if (character is '\r' or '\n')
            {
                lastLineBreak = index;
            }

            if (character == '"')
            {
                index += JsonLexing.StringLength(text[index..], out _, cancellationToken) - 1;
                continue;
            }

            if (character == '/')
            {
                var length = JsonLexing.CommentLength(text[index..], out _);
                if (length == 0) continue;
                var newline = text.Slice(index, length).LastIndexOfAny('\r', '\n');
                if (newline >= 0) lastLineBreak = index + newline;
                index += length - 1;
                continue;
            }

            if (character is '{' or '[')
            {
                openDelimiters.Add((index, character));
                continue;
            }

            if (character is not ('}' or ']') || openDelimiters.Count == 0)
            {
                continue;
            }

            var opening = openDelimiters[^1];
            if (character != (opening.Character == '{' ? '}' : ']'))
            {
                openDelimiters.Clear();
                continue;
            }

            openDelimiters.RemoveAt(openDelimiters.Count - 1);
            if (lastLineBreak > opening.Offset)
            {
                foldings.Add(new NewFolding
                {
                    StartOffset = opening.Offset,
                    EndOffset = index + 1,
                    Name = opening.Character == '{' ? "{…}" : "[…]"
                });
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        foldings.Sort(static (left, right) => left.StartOffset.CompareTo(right.StartOffset));
        return foldings;
    }
}
