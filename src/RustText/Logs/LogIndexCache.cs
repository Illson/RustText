using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RustText.Demo.Logs;

// Only a complete, uninterrupted pass over a versioned file can populate the cache.
// A slot collision merely evicts an older index. No file names or log text are persisted.
internal sealed class LogIndexCache
{
    internal const int Step = LogDataReader.IndexBufferBytes;
    private const int MaxPoints = 512 * 1024;
    private const int HashSize = SHA256.HashSizeInBytes;
    private readonly string _path;
    private readonly byte[] _version;
    private readonly int _points;
    private readonly long _length;
    private readonly long _preamble;

    private LogIndexCache(byte[] version, long length, long preamble, string profile)
    {
        _version = version;
        _length = length;
        _preamble = preamble;
        _points = (int)((length - preamble + Step - 1) / Step);
        // 16 bounded slots, at most 2 MiB of line deltas per slot.
        _path = Path.Combine(profile, "cache", "log-index-v1", $"{version[0] % 16:x}.bin");
    }

    internal static LogIndexCache? Open(FileStream file, LogDataReader reader, long length)
    {
        if (!OperatingSystem.IsWindows() || length <= reader.PreambleLength || length > (long)MaxPoints * Step)
            return null;
        try
        {
            var version = LogIndexVersion.Read(file, reader, length);
            return version is null ? null : new(version, length, reader.PreambleLength, StorageService.GetProfileBaseDirectory());
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static bool Unavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    internal bool IsCurrent(FileStream file, LogDataReader reader)
    {
        try { return _version.AsSpan().SequenceEqual(LogIndexVersion.Read(file, reader, _length)); }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    // Avoid a second full pass when another view is already building this exact version.
    private static readonly Dictionary<string, TaskCompletionSource> Pending = [];

    internal async Task<LogLineCheckpoint> BuildAsync(FileStream file, LogDataReader reader,
        List<LogLineCheckpoint> points, object gate, Func<Task<LogLineCheckpoint>> scan, CancellationToken token)
    {
        var key = Convert.ToHexString(_version);
        // A cancelled or failed owner leaves no entry on disk. Only one waiter
        // should take its place, even if several views requested the same file.
        while (true)
        {
            token.ThrowIfCancellationRequested();
            TaskCompletionSource? owner;
            lock (Pending)
            {
                if (!Pending.TryGetValue(key, out owner))
                {
                    Pending.Add(key, new(TaskCreationOptions.RunContinuationsAsynchronously));
                    break;
                }
            }
            await owner.Task.WaitAsync(token).ConfigureAwait(false);
        }
        try
        {
            token.ThrowIfCancellationRequested();
            if (TryLoad(file, reader, points, gate, token)) return points[^1];
            var end = await scan().ConfigureAwait(false);
            if (end.Offset == _length && points.Count == _points)
                Save(file, reader, points, token);
            return end;
        }
        finally
        {
            lock (Pending)
            {
                if (Pending.Remove(key, out var done)) done.SetResult();
            }
        }
    }

    private int DataSize => 2 * HashSize + _points * sizeof(int);

    internal bool TryLoad(FileStream file, LogDataReader reader, List<LogLineCheckpoint> points, object gate,
        CancellationToken token)
    {
        try
        {
            using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length != DataSize) return false;
            var bytes = GC.AllocateUninitializedArray<byte>(DataSize).AsSpan();
            input.ReadExactly(bytes);
            if (!bytes[..HashSize].SequenceEqual(_version)
                || !bytes[^HashSize..].SequenceEqual(SHA256.HashData(bytes[..^HashSize]))) return false;
            var deltas = bytes[HashSize..^HashSize];
            for (var i = 0; i < _points; i++)
            {
                var count = BinaryPrimitives.ReadUInt32LittleEndian(deltas[(i * 4)..]);
                if (count > Math.Min(Step, _length - _preamble - (long)i * Step)) return false;
            }
            if (!IsCurrent(file, reader)) return false;
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                long lines = 0;
                points.EnsureCapacity(_points);
                for (var i = 0; i < _points; i++)
                {
                    lines += BinaryPrimitives.ReadUInt32LittleEndian(deltas[(i * 4)..]);
                    points.Add(new(Math.Min(_length, _preamble + (i + 1L) * Step), lines));
                }
            }
            return true;
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    private void Save(FileStream file, LogDataReader reader, List<LogLineCheckpoint> points, CancellationToken token)
    {
        try
        {
            if (!IsCurrent(file, reader)) return;
            var data = GC.AllocateUninitializedArray<byte>(DataSize).AsSpan();
            _version.CopyTo(data);
            long previous = 0;
            for (var i = 0; i < points.Count; i++)
            {
                var point = points[i];
                if (point.Offset != Math.Min(_length, _preamble + (i + 1L) * Step)) return;
                BinaryPrimitives.WriteInt32LittleEndian(data[(HashSize + i * 4)..], checked((int)(point.Lines - previous)));
                previous = point.Lines;
            }
            SHA256.HashData(data[..^HashSize], data[^HashSize..]);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(data);
                token.ThrowIfCancellationRequested();
                File.Move(temp, _path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (Unavailable(ex)) { } // The live index remains authoritative.
    }
}
