using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace RustText.Demo.Platform;

internal static partial class WindowsElevation
{
    internal static ProcessStartInfo CreateStartInfo()
    {
        var executable = Environment.ProcessPath ?? throw new IOException(Ui.Text("Путь RustText недоступен."));
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.SystemDirectory
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        return info;
    }

    [SupportedOSPlatform("windows")]
    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [SupportedOSPlatform("windows")]
    internal static NamedPipeServerStream CreatePipe(string name, PipeDirection direction)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException(Ui.Text("Не удалось определить учётную запись Windows."));
        var security = LocalPipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, direction, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, direction == PipeDirection.InOut ? 4096 : 0, security);
    }

    [SupportedOSPlatform("windows")]
    internal static unsafe NamedPipeServerStream CreateProtectedSavePipe(string name, SecurityIdentifier client)
    {
        var security = LocalPipeSecurity();
        security.AddAccessRule(new PipeAccessRule(client, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        // A same-account caller must not inherit the owner's implicit right to change the DACL.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier("S-1-3-4"),
            PipeAccessRights.ReadPermissions, AccessControlType.Allow));

        // Supply the medium label at creation: no read or write up from low integrity.
        // Managed PipeSecurity strips mandatory label ACEs.
        var dacl = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var label = new RawSecurityDescriptor("S:(ML;;NWNR;;;ME)");
        var descriptor = new RawSecurityDescriptor(dacl.ControlFlags | ControlFlags.SystemAclPresent,
            dacl.Owner, dacl.Group, label.SystemAcl, dacl.DiscretionaryAcl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        SafePipeHandle handle;
        fixed (byte* descriptorBytes = bytes)
        {
            const uint duplex = 3;
            const uint rejectRemoteClients = 8;
            var attributes = new PipeSecurityAttributes
            {
                Length = sizeof(PipeSecurityAttributes),
                Descriptor = descriptorBytes
            };
            handle = CreateNamedPipe($@"\\.\pipe\{name}", (uint)(PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance) | duplex,
                rejectRemoteClients, 1, 4096, 4096, 0, &attributes);
        }

        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static PipeSecurity LocalPipeSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    [SupportedOSPlatform("windows")]
    internal static SafeAccessTokenHandle GetPipeCallerToken(NamedPipeServerStream pipe, uint expectedProcess)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var process) || process != expectedProcess)
            throw new IOException(Ui.Text("Подключился неизвестный процесс."));

        SafeAccessTokenHandle? token = null;
        try
        {
            // Only identify the caller; all file operations run after reverting to the worker's token.
            pipe.RunAsClient(() =>
            {
                const uint tokenQuery = 0x0008;
                var currentThread = new IntPtr(-2);
                if (!OpenThreadToken(currentThread, tokenQuery, true, out token))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            });
            return token!;
        }
        catch
        {
            token?.Dispose();
            throw;
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf,
        out SafeAccessTokenHandle token);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PipeSecurityAttributes
    {
        public int Length;
        public byte* Descriptor;
        public int InheritHandle;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static unsafe partial SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint timeout, PipeSecurityAttributes* attributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
