using System;

namespace AvaloniaEdit.Document;

public sealed partial class TextDocument
{
    // GetTextAsMemory allocates an array when the range spans multiple rope leaves.
    internal void CopyTextTo(int offset, Span<char> destination)
    {
        VerifyAccess();
        ThrowIfRangeInvalid(offset, destination.Length);
        _rope.CopyTo(offset, destination, 0, destination.Length);
    }
}
