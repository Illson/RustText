using RustText.Demo.Logs;

namespace RustText.Demo;

internal enum RevisionChange { Insufficient, Same, Appended, Truncated, Rewritten, Rotated }

internal static class FileRevision
{
    // Samples cover the old extent, not the new tail. A missing comparison is not a mismatch.
    internal static RevisionChange CompareLog(long previous, long current, bool? sameIdentity, bool? sameSamples)
    {
        if (previous < 0 || current < 0 || sameIdentity is null) return RevisionChange.Insufficient;
        if (!sameIdentity.Value) return RevisionChange.Rotated;
        if (current < previous) return RevisionChange.Truncated;
        if (sameSamples is null) return RevisionChange.Insufficient;
        if (!sameSamples.Value) return RevisionChange.Rewritten;
        return current == previous ? RevisionChange.Same : RevisionChange.Appended;
    }

    internal static bool? SameIdentity(LogFileIdentity? previous, LogFileIdentity? current) =>
        previous?.Id is { Length: 16 } && current?.Id is { Length: 16 }
            ? previous.Volume == current.Volume && previous.Id.AsSpan().SequenceEqual(current.Id) : null;

    internal static bool? SameSamples(int[]? previous, byte[]? current)
    {
        if (previous is not { Length: 32 } || current is not { Length: 32 }) return null;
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
        if (previous.Sha256 is not { Length: 64 } || current.Sha256 is not { Length: 64 })
            return RevisionChange.Insufficient;
        return previous.Sha256 == current.Sha256 ? RevisionChange.Same : RevisionChange.Rewritten;
    }
}
