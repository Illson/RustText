using System.Security.Cryptography;
using RustText.Demo.Logs;

namespace RustText.Demo;

internal enum RevisionChange { Insufficient, Same, Appended, Truncated, Rewritten, Rotated }

internal static class FileRevision
{
    private static readonly byte[] EmptyDigest = SHA256.HashData(ReadOnlySpan<byte>.Empty);

    // Samples cover the old extent, not the new tail. A missing comparison is not a mismatch.
    internal static RevisionChange CompareLog(long previous, long current, bool? sameIdentity, bool? sameSamples)
    {
        if (sameIdentity == false) return RevisionChange.Rotated;
        if (previous < 0 || current < 0 || sameIdentity is null) return RevisionChange.Insufficient;
        if (current < previous) return RevisionChange.Truncated;
        // An empty prefix cannot have different bytes. A mismatch means invalid evidence.
        if (sameSamples is null || previous == 0 && !sameSamples.Value) return RevisionChange.Insufficient;
        if (!sameSamples.Value) return RevisionChange.Rewritten;
        return current == previous ? RevisionChange.Same : RevisionChange.Appended;
    }

    internal static bool HasBytes(int[]? bytes, int length) =>
        bytes?.Length == length && Array.TrueForAll(bytes, value => (uint)value <= byte.MaxValue);

    internal static bool HasLogDigest(long size, int[]? digest) =>
        size == 0 ? SameSamples(digest, EmptyDigest) == true : size > 0 && HasBytes(digest, 32);

    internal static bool HasHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static bool? SameIdentity(LogFileIdentity? previous, LogFileIdentity? current) =>
        previous is not null && current is not null && HasBytes(previous.Id, 16) && HasBytes(current.Id, 16)
            ? previous.Volume == current.Volume && previous.Id.AsSpan().SequenceEqual(current.Id) : null;

    internal static bool? SameSamples(int[]? previous, byte[]? current)
    {
        if (previous is null || !HasBytes(previous, 32) || current is not { Length: 32 }) return null;
        for (var i = 0; i < current.Length; i++)
            if (previous[i] != current[i]) return false;
        return true;
    }

    // A whole-file hash for a longer file says nothing about its old prefix.
    internal static RevisionChange CompareEditor(FileStamp previous, FileStamp current)
    {
        if (previous.Length < 0 || current.Length < 0 || current.Length > previous.Length)
            return RevisionChange.Insufficient;
        if (current.Length < previous.Length) return RevisionChange.Truncated;
        if (!HasHash(previous.Sha256) || !HasHash(current.Sha256))
            return RevisionChange.Insufficient;
        return string.Equals(previous.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase)
            ? RevisionChange.Same : RevisionChange.Rewritten;
    }
}
