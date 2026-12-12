using RustText.Demo;
using RustText.Demo.Logs;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class LogIndexCacheTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CheckingTheCacheDoesNotDenyConcurrentAppendOpens(bool locked) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "append.log");
            const long length = 128L * 1024 * 1024;
            using (var initial = File.Create(path)) initial.SetLength(length);
            using var file = LogDataReader.Open(path);
            var reader = new LogDataReader(file, TextEncodingKind.Utf8);
            if (locked && OperatingSystem.IsWindows()) file.Lock(0, 1);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource();
            var writes = Task.Run(() =>
            {
                var count = 0;
                do
                {
                    using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    writer.WriteByte((byte)'\n');
                    count++;
                    started.TrySetResult();
                } while (!stop.IsCancellationRequested);
                return count;
            });
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                for (var i = 0; i < 256 && !writes.IsCompleted; i++)
                    LogIndexCache.Open(file, reader, file.Length);
            }
            finally { stop.Cancel(); }
            Assert.Equal(length + await writes, file.Length);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NamedStreamNeverUsesOrPopulatesDefaultStreamIndex(bool namedFirst) =>
        HeadlessTests.RunAsync(async profile =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var path = Path.Combine(profile, "version.log");
            var named = path + ":second.log";
            File.WriteAllText(path, "a\nbcd");
            try { File.WriteAllText(named, "a\nb\n\n"); }
            catch (IOException) { return; } // The volume does not support named streams.
            foreach (var target in namedFirst ? new[] { named, path } : new[] { path, named })
            {
                using var file = LogDataReader.Open(target);
                var reader = new LogDataReader(file, TextEncodingKind.Utf8);
                var cache = LogIndexCache.Open(file, reader, file.Length);
                if (target == named) Assert.Null(cache);
                var points = new List<LogLineCheckpoint>();
                Task<LogLineCheckpoint> Scan() => reader.ScanIndexAsync(default, file.Length, points.Add, default);
                var end = cache is null ? await Scan() : await cache.BuildAsync(file, reader, points, points, Scan, default);
                Assert.Equal(target == named ? 3 : 1, end.Lines);
            }
        });

    [Fact]
    public Task RestoresAllPointsButRejectsCorruptOrDifferentVersions() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "version.log");
            var bytes = new byte[LogIndexCache.Step * 2 + 5];
            "\uFEFFfirst\n"u8.CopyTo(bytes);
            bytes[3 + LogIndexCache.Step - 1] = (byte)'\r';
            bytes[3 + LogIndexCache.Step] = (byte)'\n';
            bytes[^1] = (byte)'\n';
            File.WriteAllBytes(path, bytes);
            var modified = File.GetLastWriteTimeUtc(path);
            using var file = LogDataReader.Open(path);
            var reader = new LogDataReader(file, TextEncodingKind.Utf8Bom);
            var cache = LogIndexCache.Open(file, reader, file.Length);
            var points = new List<LogLineCheckpoint>();
            Task<LogLineCheckpoint> Scan() => reader.ScanIndexAsync(default, bytes.Length, points.Add, default);
            var end = cache is null ? await Scan() : await cache.BuildAsync(file, reader, points, points, Scan, default);
            Assert.Equal(new LogLineCheckpoint(bytes.Length, 3), end);
            Assert.Equal(3, points.Count);
            if (cache is null) return; // A volume without version information supports only the live scan.

            var restored = new List<LogLineCheckpoint>();
            Assert.True(cache.TryLoad(file, reader, restored, restored, default));
            Assert.Equal(points, restored);
            restored.Clear();
            Assert.False(cache.TryLoad(file, new(file, TextEncodingKind.Utf16LittleEndian), restored, restored, default));
            var copy = path + ".copy";
            File.Copy(path, copy);
            using (var other = LogDataReader.Open(copy))
                Assert.False(cache.TryLoad(other, new(other, TextEncodingKind.Utf8Bom), restored, restored, default));

            var entry = Assert.Single(Directory.EnumerateFiles(profile, "*.bin", SearchOption.AllDirectories));
            var data = File.ReadAllBytes(entry);
            data[^1] ^= 1;
            File.WriteAllBytes(entry, data);
            Assert.False(cache.TryLoad(file, reader, restored, restored, default));
            File.WriteAllBytes(entry, data[..^1]);
            Assert.False(cache.TryLoad(file, reader, restored, restored, default));
            data[^1] ^= 1;
            File.WriteAllBytes(entry, data);

            using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                Assert.Null(LogIndexCache.Open(file, reader, file.Length));
                Assert.False(cache.TryLoad(file, reader, restored, restored, default));
                writer.Position = bytes.Length / 2 - 100;
                writer.WriteByte((byte)'\n');
            }
            File.SetLastWriteTimeUtc(path, modified);
            Assert.False(cache.TryLoad(file, reader, restored, restored, default));
            Assert.Empty(restored);
            Assert.Equal(4, (await Scan()).Lines);
        });

    [Fact]
    public Task CancelledOwnerReleasesOneSuccessorAndCancelledWaiterDoesNotStartReading() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "owner.log");
            File.WriteAllText(path, "first\nsecond");
            using var file = LogDataReader.Open(path);
            var reader = new LogDataReader(file, TextEncodingKind.Utf8);
            var cache = LogIndexCache.Open(file, reader, file.Length);
            if (cache is null) return;
            var reads = 0;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<LogLineCheckpoint> Build(CancellationToken token)
            {
                var points = new List<LogLineCheckpoint>();
                return cache.BuildAsync(file, reader, points, points, async () =>
                {
                    if (Interlocked.Increment(ref reads) == 1) await Task.Delay(Timeout.Infinite, token);
                    started.TrySetResult();
                    await finish.Task;
                    return await reader.ScanIndexAsync(default, file.Length, points.Add, token);
                }, token);
            }

            using var owner = new CancellationTokenSource();
            using var waiter = new CancellationTokenSource();
            var first = Build(owner.Token);
            var second = Build(waiter.Token);
            var third = Build(default);
            waiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.Equal(1, reads);
            owner.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var fourth = Build(default);
            finish.SetResult();
            Assert.Equal(await third, await fourth);
            Assert.Equal(2, reads);
        });

    [Fact]
    public Task UnwritableCacheDoesNotBreakLiveIndexAndTruncationInvalidatesBookmark() =>
        HeadlessTests.RunAsync(async profile =>
        {
            var path = Path.Combine(profile, "truncate.log");
            File.WriteAllText(path, "first\nsecond\n");
            File.WriteAllText(Path.Combine(profile, "cache"), "not a directory");
            using var file = LogDataReader.Open(path);
            var reader = new LogDataReader(file, TextEncodingKind.Utf8);
            var points = new List<LogLineCheckpoint>();
            var length = file.Length;
            var cache = LogIndexCache.Open(file, reader, length);
            Task<LogLineCheckpoint> Scan() => reader.ScanIndexAsync(default, length, points.Add, default);
            var end = cache is null ? await Scan() : await cache.BuildAsync(file, reader, points, points, Scan, default);
            Assert.Equal(new LogLineCheckpoint(length, 2), end);
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            writer.SetLength(0);
            Assert.Throws<EndOfStreamException>(() => reader.ComputeBookmarkDigest(length));
        });
}
