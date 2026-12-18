using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace RustText.Demo.Platform;

internal static class ElevatedDocumentSave
{
    private const string WorkerArgument = "--save-protected-document";
    private const string PipePrefix = "rusttext-save-";
    private const int MaximumPayload = (int)DocumentFiles.MaximumDocumentBytes * 4;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);

    internal static bool IsLocalPath(string path) => path.Length >= 4
        && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && !path.AsSpan(2).Contains(':') && Path.IsPathFullyQualified(path)
        && new DriveInfo(path[..3]).DriveType == DriveType.Fixed;

    internal static async Task<FileStamp?> SaveAsync(string path, FileStamp expected, byte[] payload, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || payload.Length > MaximumPayload || !IsLocalPath(path))
            throw new IOException(Ui.Text("Этот файл нельзя сохранить через UAC."));

        var id = Guid.NewGuid().ToString("N");
        using var pipe = WindowsElevation.CreatePipe(PipePrefix + id, PipeDirection.InOut);
        var info = WindowsElevation.CreateStartInfo();
        info.ArgumentList.Add(WorkerArgument);
        info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(id);
        info.ArgumentList.Add(path);
        info.ArgumentList.Add(expected.Length.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(expected.LastWriteUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(expected.Sha256);

        try
        {
            using var worker = await Task.Run(() => Process.Start(info), token).ConfigureAwait(false)
                ?? throw new IOException(Ui.Text("Не удалось запустить сохранение от имени администратора."));
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
            connection.CancelAfter(ConnectionTimeout);
            try { await pipe.WaitForConnectionAsync(connection.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException(Ui.Text("Не удалось подключиться к процессу сохранения."));
            }

            if (!WindowsElevation.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != worker.Id)
                throw new IOException(Ui.Text("Подключился неизвестный процесс."));

            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await pipe.WriteAsync(header, token).ConfigureAwait(false);
            await pipe.WriteAsync(payload, token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > 4096) throw new IOException(Ui.Text("Процесс сохранения вернул неверный ответ."));
            var result = new byte[length];
            await pipe.ReadExactlyAsync(result, token).ConfigureAwait(false);
            if (result[0] != 0) throw new IOException(Encoding.UTF8.GetString(result.AsSpan(1)));
            if (length != 9) throw new IOException(Ui.Text("Процесс сохранения вернул неверный ответ."));
            var ticks = BinaryPrimitives.ReadInt64LittleEndian(result.AsSpan(1));
            return new(payload.LongLength, new DateTime(ticks, DateTimeKind.Utc),
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)));
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return null; }
    }

    internal static int? TryRunWorker(string[] args)
    {
        if (args.Length == 0 || args[0] != WorkerArgument) return null;
        if (!OperatingSystem.IsWindows() || !WindowsElevation.IsAdministrator()
            || args is not [_, var owner, var id, var path, var size, var modified, var hash]
            || !uint.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId) || ownerId == 0
            || !Guid.TryParseExact(id, "N", out _) || hash.Length != 64 || !hash.All(Uri.IsHexDigit)
            || !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || !long.TryParse(modified, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks > DateTime.MaxValue.Ticks)
            return 1;

        try
        {
            return SaveFromPipeAsync(ownerId, id, path, new(length, new DateTime(ticks, DateTimeKind.Utc), hash))
                .GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException
            or ArgumentException or OperationCanceledException) { return 1; }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> SaveFromPipeAsync(uint owner, string id, string path, FileStamp expected)
    {
        using var pipe = new NamedPipeClientStream(".", PipePrefix + id, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await pipe.ConnectAsync((int)ConnectionTimeout.TotalMilliseconds, deadline.Token).ConfigureAwait(false);
        if (!WindowsElevation.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != owner) return 1;

        byte[] response;
        var header = new byte[4];
        try
        {
            await pipe.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 0 or > MaximumPayload) return 1;
            var payload = new byte[length];
            await pipe.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
            ValidateTarget(path);
            var stamp = await DocumentFiles.SaveBytesAsync(path, payload, expected, deadline.Token).ConfigureAwait(false);
            response = new byte[9];
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(1), stamp.LastWriteUtc.Ticks);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var message = error.Message.AsSpan(0, Math.Min(error.Message.Length, 1000));
            response = new byte[1 + Encoding.UTF8.GetByteCount(message)];
            response[0] = 1;
            Encoding.UTF8.GetBytes(message, response.AsSpan(1));
        }
        BinaryPrimitives.WriteInt32LittleEndian(header, response.Length);
        await pipe.WriteAsync(header, deadline.Token).ConfigureAwait(false);
        await pipe.WriteAsync(response, deadline.Token).ConfigureAwait(false);
        return response[0];
    }

    private static void ValidateTarget(string path)
    {
        if (!IsLocalPath(path) || !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(path).HasFlag(FileAttributes.Directory))
            throw new IOException(Ui.Text("Для сохранения от администратора нужен существующий локальный файл."));
        EncryptedTabFile.EnsurePlaintextTarget(path);
        for (string? item = path; item is not null; item = Path.GetDirectoryName(item))
        {
            if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(Ui.Text("Сохранение от администратора через ссылку недоступно."));
        }
    }
}
