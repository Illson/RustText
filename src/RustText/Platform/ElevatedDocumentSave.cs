using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace RustText.Demo.Platform;

internal static partial class ElevatedDocumentSave
{
    internal sealed record Range(long From, long To);
    internal sealed record Request(string Path, FileStamp? Expected, byte[] Payload, Range? Page = null);

    private const string WorkerArgument = "--save-protected-document";
    private const string PipePrefix = "rusttext-save-";
    private const int MaximumPayload = (int)DocumentFiles.MaximumDocumentBytes * 4;
    private const int StampResponseLength = 1 + 2 * sizeof(long) + 32;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromMinutes(5);

    internal static string? LocalFullPath(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            return fullPath.Length >= 4 && char.IsAsciiLetter(fullPath[0]) && fullPath[1] == ':' &&
                fullPath[2] == Path.DirectorySeparatorChar && !fullPath.AsSpan(2).Contains(':') &&
                new DriveInfo(fullPath[..3]).DriveType == DriveType.Fixed ? fullPath : null;
        }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static async Task<FileStamp?> SaveAsync(Request request, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || request.Payload.Length > MaximumPayload ||
            LocalFullPath(request.Path) is not { } path)
            throw new IOException(Ui.Text("Этот файл нельзя сохранить через UAC."));

        var id = Guid.NewGuid().ToString("N");
        using var pipe = WindowsElevation.CreatePipe(PipePrefix + id, PipeDirection.InOut);
        var info = WindowsElevation.CreateStartInfo();
        info.ArgumentList.Add(WorkerArgument);
        info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(id);
        info.ArgumentList.Add(path);
        info.ArgumentList.Add(Argument(request.Expected?.Length));
        info.ArgumentList.Add(Argument(request.Expected?.LastWriteUtc.Ticks));
        info.ArgumentList.Add(request.Expected?.Sha256 ?? "-");
        info.ArgumentList.Add(Argument(request.Page?.From));
        info.ArgumentList.Add(Argument(request.Page?.To));

        try
        {
            using var worker = await Task.Run(() => Process.Start(info), token).ConfigureAwait(false)
                ?? throw new IOException(Ui.Text("Не удалось запустить сохранение от имени администратора."));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(ConnectionTimeout);
            try { await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException(Ui.Text("Не удалось подключиться к процессу сохранения."));
            }

            if (!WindowsElevation.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != worker.Id)
                throw new IOException(Ui.Text("Подключился неизвестный процесс."));

            token.ThrowIfCancellationRequested();
            deadline.CancelAfter(SaveTimeout);
            var exchange = deadline.Token;
            var header = new byte[4];
            byte[] result;
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(header, request.Payload.Length);
                await pipe.WriteAsync(header, exchange).ConfigureAwait(false);
                await pipe.WriteAsync(request.Payload, exchange).ConfigureAwait(false);
                await pipe.ReadExactlyAsync(header, exchange).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 1 or > 4096) throw InvalidResponse();
                result = new byte[length];
                await pipe.ReadExactlyAsync(result, exchange).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new IOException(Ui.Text("Время ожидания истекло. Проверьте файл на диске перед повторным сохранением."), error);
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested)
            {
                throw new IOException(Ui.Text("Процесс завершился без подтверждения. Проверьте файл на диске."), error);
            }
            catch (EndOfStreamException error)
            {
                throw new IOException(Ui.Text("Процесс завершился без подтверждения. Проверьте файл на диске."), error);
            }

            if (result[0] != 0) throw new IOException(Encoding.UTF8.GetString(result.AsSpan(1)));
            if (result.Length != StampResponseLength) throw InvalidResponse();
            var ticks = BinaryPrimitives.ReadInt64LittleEndian(result.AsSpan(1));
            var size = BinaryPrimitives.ReadInt64LittleEndian(result.AsSpan(9));
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || size < 0) throw InvalidResponse();
            return new(size, new DateTime(ticks, DateTimeKind.Utc), Convert.ToHexString(result.AsSpan(17)));
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { return null; }

        static string Argument(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";
        static IOException InvalidResponse() => new(Ui.Text("Процесс сохранения вернул неверный ответ."));
    }

    internal static int? TryRunWorker(string[] args)
    {
        if (args.Length == 0 || args[0] != WorkerArgument) return null;
        if (!OperatingSystem.IsWindows() || !WindowsElevation.IsAdministrator()
            || args is not [_, var owner, var id, var path, var size, var modified, var hash, var from, var to]
            || !uint.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId) || ownerId == 0
            || !Guid.TryParseExact(id, "N", out _))
            return 1;

        FileStamp? expected = null;
        if (size != "-" || modified != "-" || hash != "-")
        {
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit) ||
                !TryParse(size, out var length) || !TryParse(modified, out var ticks) || ticks > DateTime.MaxValue.Ticks)
                return 1;
            expected = new(length, new DateTime(ticks, DateTimeKind.Utc), hash);
        }

        Range? range = null;
        if (from != "-" || to != "-")
        {
            if (expected is null || !TryParse(from, out var start) || !TryParse(to, out var end) ||
                end < start || end > expected.Length) return 1;
            range = new(start, end);
        }

        try { return SaveFromPipeAsync(ownerId, id, path, expected, range).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException
            or ArgumentException or OperationCanceledException) { return 1; }

        static bool TryParse(string value, out long result) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> SaveFromPipeAsync(uint owner, string id, string path, FileStamp? expected, Range? range)
    {
        using var pipe = new NamedPipeClientStream(".", PipePrefix + id, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var deadline = new CancellationTokenSource(SaveTimeout);
        await pipe.ConnectAsync((int)ConnectionTimeout.TotalMilliseconds, deadline.Token).ConfigureAwait(false);
        if (!WindowsElevation.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != owner) return 1;

        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaximumPayload) return 1;
        var payload = new byte[length];
        await pipe.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);

        using var monitorLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var monitor = MonitorClientAsync();
        try
        {
            byte[] response;
            try
            {
                using var caller = OpenCallerToken(owner);
                var stamp = await SaveValidatedAsync(new(path, expected, payload, range), deadline.Token, caller).ConfigureAwait(false);
                response = new byte[StampResponseLength];
                BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(1), stamp.LastWriteUtc.Ticks);
                BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(9), stamp.Length);
                Convert.FromHexString(stamp.Sha256).CopyTo(response.AsSpan(17));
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
        finally
        {
            monitorLifetime.Cancel();
            await monitor.ConfigureAwait(false);
        }

        async Task MonitorClientAsync()
        {
            try { _ = await pipe.ReadAsync(new byte[1], monitorLifetime.Token).ConfigureAwait(false); }
            catch (IOException) { }
            catch (OperationCanceledException) when (monitorLifetime.IsCancellationRequested) { return; }
            // The parent closes the pipe when the tab cancels or the operation times out.
            deadline.Cancel();
        }
    }

    internal static async Task<FileStamp> SaveValidatedAsync(Request request, CancellationToken token, SafeAccessTokenHandle? caller = null)
    {
        var path = request.Path;
        if (!OperatingSystem.IsWindows() || !string.Equals(path, LocalFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new IOException(Ui.Text("Для сохранения от администратора нужен локальный файл."));
        EncryptedTabFile.EnsurePlaintextTarget(path);

        // Deny directory renames while allowing Windows to publish a file inside it.
        // The ACL checks below reject changes to the directories by the requesting account.
        var parent = Path.GetDirectoryName(path);
        var parents = new Stack<string>();
        for (var directory = parent; directory is not null; directory = Path.GetDirectoryName(directory))
            parents.Push(directory);

        var handles = new List<SafeFileHandle>(parents.Count);
        try
        {
            foreach (var directory in parents)
            {
                token.ThrowIfCancellationRequested();
                var handle = OpenPath(directory, ListDirectory | ReadAttributes | ReadControl, FileShare.ReadWrite, directory: true);
                handles.Add(handle);
                if (handle.IsInvalid || !GetAttributeTagInfo(handle, AttributeTagInfo, out var info, sizeof(ulong)))
                    throw NativeError(directory);
                // FILE_ATTRIBUTE_TAG_INFO starts with a DWORD of attributes.
                var attributes = (FileAttributes)(uint)info;
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw LinkNotAllowed();
                if (caller is not null)
                {
                    var protectedRights = WriteAttributes | WriteDac | WriteOwner;
                    if (directory == parent) protectedRights |= AddFile | DeleteChild;
                    RequireProtectedPath(handle, caller, protectedRights);
                }
            }

            try
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw LinkNotAllowed();
                if (attributes.HasFlag(FileAttributes.Directory))
                    throw new IOException(Ui.Text("Для сохранения от администратора нужен локальный файл."));
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                    throw new IOException(Ui.Text("У файла установлен атрибут «Только чтение». Снимите его или сохраните копию."));
                if (caller is not null)
                {
                    using var target = OpenPath(path, ReadControl, FileShare.Read | FileShare.Delete, directory: false);
                    if (target.IsInvalid) throw NativeError(path);
                    RequireProtectedPath(target, caller, WriteAttributes | WriteDac | WriteOwner | Delete);
                }
            }
            catch (FileNotFoundException) when (request.Expected is null) { }

            Action<SafeFileHandle>? checkStage = caller is null ? null : staged =>
                RequireProtectedPath(staged, caller, AddFile | AppendData | WriteAttributes | WriteDac | WriteOwner | Delete);
            return request.Page is { } page && request.Expected is { } expected
                ? await DocumentFiles.SaveRangeAsync(path, page.From, page.To, request.Payload, expected, token, checkStage).ConfigureAwait(false)
                : await DocumentFiles.SaveBytesAsync(path, request.Payload, request.Expected, token, checkStage, preserveMetadata: true).ConfigureAwait(false);
        }
        finally
        {
            for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        }

        static IOException LinkNotAllowed() => new(Ui.Text("Сохранение от администратора через ссылку недоступно."));
    }

    private static SafeFileHandle OpenPath(string path, uint access, FileShare share, bool directory) =>
        CreatePathHandle(path, access, share, IntPtr.Zero, FileMode.Open,
            OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);

    private static IOException NativeError(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        return new IOException($"{path}: {new Win32Exception(error).Message}", unchecked((int)0x80070000) | error);
    }

    private static SafeAccessTokenHandle OpenCallerToken(uint processId)
    {
        const uint queryProcess = 0x1000;
        const uint queryAndDuplicateToken = 0x000a;
        const int impersonationLevel = 2;
        using var process = OpenProcess(queryProcess, 0, processId);
        if (process.IsInvalid || !OpenProcessToken(process, queryAndDuplicateToken, out var primary))
            throw new IOException(Ui.Text("Подключился неизвестный процесс."));
        using (primary)
        {
            if (!DuplicateToken(primary, impersonationLevel, out var caller))
                throw new IOException(Ui.Text("Подключился неизвестный процесс."));
            return caller;
        }
    }

    // Reject paths that the requesting account could redirect, or where it could
    // replace a staged file during the elevated commit.
    private static unsafe void RequireProtectedPath(SafeFileHandle path, SafeAccessTokenHandle caller, uint forbidden)
    {
        const uint securityFileObject = 1;
        const uint ownerGroupDacl = 7;
        const uint maximumAllowed = 0x02000000;
        var error = GetSecurityInfo(path, securityFileObject, ownerGroupDacl, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, IntPtr.Zero, out var descriptor);
        if (error != 0) throw new IOException(new Win32Exception((int)error).Message);
        try
        {
            uint* mapping = stackalloc uint[] { 0x120089, 0x120116, 0x1200a0, 0x1f01ff };
            uint size = 1024;
            byte* privileges = stackalloc byte[(int)size];
            if (!AccessCheck(descriptor, caller, maximumAllowed, mapping, privileges, ref size, out var access, out var approved))
                throw NativeError(Ui.Text("Сохранение защищённого файла"));
            if (approved != 0 && (access & forbidden) != 0)
                throw new IOException(Ui.Text("Этот файл нельзя сохранить через UAC."));
        }
        finally { _ = LocalFree(descriptor); }
    }

    private const uint ListDirectory = 0x1;
    private const uint AddFile = 0x2;
    private const uint AppendData = 0x4;
    private const uint DeleteChild = 0x40;
    private const uint ReadAttributes = 0x80;
    private const uint WriteAttributes = 0x100;
    private const uint Delete = 0x10000;
    private const uint ReadControl = 0x20000;
    private const uint WriteDac = 0x40000;
    private const uint WriteOwner = 0x80000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int AttributeTagInfo = 9;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreatePathHandle(string name, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetAttributeTagInfo(SafeFileHandle handle, int informationClass, out ulong information, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, int inherit, uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateToken(SafeAccessTokenHandle primary, int level, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint requested, IntPtr owner,
        IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool AccessCheck(IntPtr descriptor, SafeAccessTokenHandle token, uint desired,
        uint* mapping, byte* privileges, ref uint privilegeBytes, out uint granted, out int approved);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr memory);
}
