using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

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
            var version = ReadVersion(file, reader, length);
            return version is null ? null : new(version, length, reader.PreambleLength, StorageService.GetProfileBaseDirectory());
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static bool Unavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    // File size, timestamps and sampled text alone would miss a rewrite in the middle.
    // Decline reuse when the file system cannot supply a change journal sequence number.
    private static unsafe byte[]? ReadVersion(FileStream file, LogDataReader reader, long length)
    {
        const uint readFileUsn = 0x000900eb; // FSCTL_READ_FILE_USN_DATA
        var handle = file.SafeFileHandle;
        // A writer may coalesce multiple modifications under a single USN until close.
        // Probe sharing just for an instant. Never hold a deny-write handle during I/O.
        using (var probe = ReOpenFile(handle, 0x80000000, FileShare.Read | FileShare.Delete, 0))
            if (probe.IsInvalid) return null;
        Span<byte> record = stackalloc byte[1024];
        Span<byte> key = stackalloc byte[80];
        Span<byte> basic = stackalloc byte[40];
        fixed (byte* info = basic, id = key, usn = record)
        {
            if (file.Length != length ||
                !GetFileInformationByHandleEx(handle, 18, id, 24) || // FILE_ID_INFO
                !GetFileInformationByHandleEx(handle, 0, info, 40) || // FILE_BASIC_INFO
                !DeviceIoControl(handle, readFileUsn, null, 0, usn, (uint)record.Length, out var bytes, null)
                || bytes < 48) return null;
        }
        var offset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) switch { 2 => 24, 3 => 40, _ => -1 };
        if (offset < 0 || BinaryPrimitives.ReadInt64LittleEndian(record[offset..]) <= 0) return null;
        record.Slice(offset, 8).CopyTo(key[24..]);
        basic[..8].CopyTo(key[32..]); // creation time, excluding last access
        basic[16..32].CopyTo(key[40..]); // last write and change time
        BinaryPrimitives.WriteInt64LittleEndian(key[56..], length);
        BinaryPrimitives.WriteInt64LittleEndian(key[64..], (long)reader.Encoding);
        BinaryPrimitives.WriteInt64LittleEndian(key[72..], reader.PreambleLength);
        return SHA256.HashData(key);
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
            if (!_version.AsSpan().SequenceEqual(ReadVersion(file, reader, _length))) return false;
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
            if (!_version.AsSpan().SequenceEqual(ReadVersion(file, reader, _length))) return;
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

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle file, uint access, FileShare share, FileOptions options);

    [DllImport("kernel32.dll")]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, byte* info, uint size);

    [DllImport("kernel32.dll")]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle file, uint code, void* input, uint inputSize,
        byte* output, uint outputSize, out uint bytes, void* overlapped);
}
