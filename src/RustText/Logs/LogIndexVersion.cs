using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace RustText.Demo.Logs;

internal static class LogIndexVersion
{
    // File size, timestamps and sampled text alone would miss a rewrite in the middle.
    // Decline reuse when the file system cannot supply a change journal sequence number.
    internal static unsafe byte[]? Read(FileStream file, LogDataReader reader, long length)
    {
        var handle = file.SafeFileHandle;
        if (file.Length != length || !IsDefaultStream(handle)) return null;
        var usn = ReadUsn(handle);
        if (usn <= 0 || !CanConfirmClosedWriters(handle)) return null;
        Span<byte> key = stackalloc byte[81];
        Span<byte> basic = stackalloc byte[40];
        fixed (byte* info = basic, id = key)
        {
            if (!GetFileInformationByHandleEx(handle, 18, id, 24) || // FILE_ID_INFO
                !GetFileInformationByHandleEx(handle, 0, info, 40)) return null; // FILE_BASIC_INFO
        }
        // A writer may have closed between the first USN read and the probe.
        if (file.Length != length || ReadUsn(handle) != usn) return null;
        BinaryPrimitives.WriteInt64LittleEndian(key[24..], usn);
        basic[..8].CopyTo(key[32..]); // creation time, excluding last access
        basic[16..32].CopyTo(key[40..]); // last write and change time
        BinaryPrimitives.WriteInt64LittleEndian(key[56..], length);
        BinaryPrimitives.WriteInt64LittleEndian(key[64..], (long)reader.Encoding);
        BinaryPrimitives.WriteInt64LittleEndian(key[72..], reader.PreambleLength);
        key[80] = 1; // Ignore entries written before named streams were excluded.
        return SHA256.HashData(key);
    }

    // A changed FILE_BASIC_INFO.ChangeTime invalidates work across an await,
    // even if the writer restored LastWriteTime. Equality is not proof of content.
    internal static unsafe long? ChangeTime(SafeFileHandle file)
    {
        Span<byte> basic = stackalloc byte[40];
        fixed (byte* info = basic)
        {
            if (!GetFileInformationByHandleEx(file, 0, info, 40)) return null;
        }
        return BinaryPrimitives.ReadInt64LittleEndian(basic[24..]);
    }

    // All NTFS data streams share a file ID and USN. Resolve the stream name from the open handle.
    private static unsafe bool IsDefaultStream(SafeFileHandle handle)
    {
        const int size = 4096;
        byte* name = stackalloc byte[size];
        if (!GetFileInformationByHandleEx(handle, 2, name, size)) return false; // FILE_NAME_INFO
        var bytes = *(uint*)name;
        return bytes is > 0 and <= size - sizeof(uint) && bytes % 2 == 0
            && !new ReadOnlySpan<char>(name + sizeof(uint), (int)bytes / 2).Contains(':');
    }

    private static unsafe long ReadUsn(SafeFileHandle handle)
    {
        const uint readFileUsn = 0x000900eb; // FSCTL_READ_FILE_USN_DATA
        Span<byte> record = stackalloc byte[1024];
        fixed (byte* usn = record)
        {
            if (!DeviceIoControl(handle, readFileUsn, null, 0, usn, (uint)record.Length, out var bytes, null)
                || bytes < 48) return 0;
        }
        var offset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]) switch { 2 => 24, 3 => 40, _ => -1 };
        return offset < 0 ? 0 : BinaryPrimitives.ReadInt64LittleEndian(record[offset..]);
    }

    // A writer can coalesce multiple modifications under a single USN until close.
    // Atomic create-with-oplock lets a conflicting opener break our probe instead of
    // getting a sharing violation. Never perform I/O between the open and the request.
    private static unsafe bool CanConfirmClosedWriters(SafeFileHandle file)
    {
        const uint openRequiringOplock = 0x10000, readData = 1, openExisting = 1;
        const uint requestOplock = 0x90240, readHandle = 3, request = 1;
        const int pending = 997;
        using var done = new ManualResetEvent(false);
        var overlapped = new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() };
        var input = new OplockRequest { Version = 1, Size = (ushort)sizeof(OplockRequest), Level = readHandle, Flags = request };
        byte* output = stackalloc byte[24];
        // Reopen this exact stream, even if the file has been renamed.
        UnicodeString name = default;
        var attributes = new ObjectAttributes { Size = sizeof(ObjectAttributes), Name = &name };
        bool held = false;
        try
        {
            file.DangerousAddRef(ref held);
            attributes.Root = file.DangerousGetHandle();
            var status = NtCreateFile(out var probe, readData, &attributes, out _, null, 0,
                FileShare.Read | FileShare.Delete, openExisting, openRequiringOplock, null, 0);
            using (probe)
            {
                if (status != 0 || DeviceIoControl(probe, requestOplock, &input, input.Size, output, 24, out _, &overlapped)
                    || Marshal.GetLastPInvokeError() != pending) return false;
            }
            // Closing the handle releases the oplock. Drain the completion before
            // the stack-allocated request buffers go out of scope.
            done.WaitOne();
            return true;
        }
        finally { if (held) file.DangerousRelease(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OplockRequest { public ushort Version, Size; public uint Level, Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, Capacity; public nint Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        public int Size;
        public nint Root;
        public UnicodeString* Name;
        public uint Flags;
        public nint SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }

    [DllImport("ntdll.dll")]
    private static extern unsafe int NtCreateFile(out SafeFileHandle file, uint access, ObjectAttributes* attributes,
        out IoStatus status, void* allocationSize, uint flags, FileShare share, uint disposition, uint options,
        void* extendedAttributes, uint size);

    [DllImport("kernel32.dll")]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, byte* info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle file, uint code, void* input, uint inputSize,
        byte* output, uint outputSize, out uint bytes, void* overlapped);
}
