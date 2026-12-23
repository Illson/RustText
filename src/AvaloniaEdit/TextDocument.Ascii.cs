using System;
using AvaloniaEdit.Utils;

namespace AvaloniaEdit.Document;

public sealed partial class TextDocument
{
    internal bool IsPrintableAscii(int offset, int length)
    {
        VerifyAccess();
        ThrowIfRangeInvalid(offset, length);
        return length == 0 || CheckNode(_rope.Root, offset, length);

        static bool CheckNode(RopeNode<char> node, int offset, int length)
        {
            if (node.Contents is { } chars)
                return chars.AsSpan(offset, length).IndexOfAnyExceptInRange(' ', '~') < 0;
            if (node.Height == 0)
                return CheckNode(node.GetContentNode(), offset, length);

            var leftLength = node.Left.Length;
            if (offset >= leftLength)
                return CheckNode(node.Right, offset - leftLength, length);

            var leftCount = Math.Min(length, leftLength - offset);
            return CheckNode(node.Left, offset, leftCount)
                && (leftCount == length || CheckNode(node.Right, 0, length - leftCount));
        }
    }
}
