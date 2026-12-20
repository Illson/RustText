using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RustText.Demo;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

public sealed class ProtectedSaveProtocolTests
{
    [Fact]
    public async Task PipeCallerTokenChecksProcessAndStillEnforcesFileAcl()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var name = $"rusttext-save-test-{Guid.NewGuid():N}";
        using var server = WindowsElevation.CreateProtectedSavePipe(name, identity.User!);
        using var client = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accepted = server.WaitForConnectionAsync(deadline.Token);
        await client.ConnectAsync(deadline.Token);
        await accepted;

        const uint labelAndDacl = 0x14;
        var descriptor = new byte[1024];
        Assert.True(GetKernelObjectSecurity(server.SafePipeHandle, labelAndDacl, descriptor, (uint)descriptor.Length, out _),
            new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        var security = new RawSecurityDescriptor(descriptor, 0);
        var label = Assert.IsType<CustomAce>(Assert.Single(security.SystemAcl!.Cast<GenericAce>()));
        Assert.Equal(0x11, (int)label.AceType);
        var labelBytes = label.GetOpaque()!;
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(labelBytes));
        Assert.Equal("S-1-16-8192", new SecurityIdentifier(labelBytes, sizeof(int)).Value);
        var rules = security.DiscretionaryAcl!.Cast<CommonAce>().ToArray();
        var clientRule = Assert.Single(rules, rule => rule.SecurityIdentifier == identity.User);
        Assert.Equal(AceQualifier.AccessAllowed, clientRule.AceQualifier);
        Assert.Equal((int)(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize), clientRule.AccessMask);
        var ownerRule = Assert.Single(rules, rule => rule.AceQualifier == AceQualifier.AccessAllowed && rule != clientRule);
        Assert.Equal("S-1-3-4", ownerRule.SecurityIdentifier.Value);
        Assert.Equal((int)(PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize), ownerRule.AccessMask);

        await client.WriteAsync(new byte[] { 1 }, deadline.Token);
        var request = new byte[1];
        await server.ReadExactlyAsync(request, deadline.Token);

        Assert.Throws<IOException>(() => WindowsElevation.GetPipeCallerToken(server, 0));
        using var caller = WindowsElevation.GetPipeCallerToken(server, (uint)Environment.ProcessId);
        Assert.Null(WindowsIdentity.GetCurrent(ifImpersonating: true));

        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "refuse.txt");
        var error = await Assert.ThrowsAsync<IOException>(() =>
            ElevatedDocumentSave.SaveValidatedAsync(new(path, null, [1]), deadline.Token, caller));
        Assert.Equal(Ui.Text("Этот файл нельзя сохранить через UAC."), error.Message);
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task ProgressKeepsResponseAliveBeyondInitialTimeout()
    {
        var name = $"rusttext-save-test-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        using var safetyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accepted = server.WaitForConnectionAsync(safetyDeadline.Token);
        await client.ConnectAsync(safetyDeadline.Token);
        await accepted;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(safetyDeadline.Token);
        var response = ElevatedDocumentSave.ReadResponseAsync(client, deadline, TimeSpan.FromSeconds(2));
        var progress = new byte[4];
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), safetyDeadline.Token);
            await server.WriteAsync(progress, safetyDeadline.Token);
        }
        var final = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(final, 1);
        await server.WriteAsync(final, safetyDeadline.Token);
        Assert.Equal(new byte[] { 0 }, await response);

        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(safetyDeadline.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ElevatedDocumentSave.ReadResponseAsync(client, stalled, TimeSpan.FromMilliseconds(100)));
        Assert.True(stalled.IsCancellationRequested);
        Assert.False(safetyDeadline.IsCancellationRequested);
    }

    [Fact]
    public async Task ProtectedRangeReportsCopyAndBothVerificationPassesAndHonorsCancellation()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "page.log");
        var original = new byte[192 * 1024];
        await File.WriteAllBytesAsync(path, original);
        var expected = await DocumentFiles.GetStampAsync(path);
        var request = new ElevatedDocumentSave.Request(path, expected, [1], new(0, 1));
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ElevatedDocumentSave.SaveValidatedAsync(request, cancellation.Token, reportProgress: cancellation.Cancel));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));

        var beforePublication = 0;
        var afterPublication = 0;
        using var afterCommit = new CancellationTokenSource();
        var stamp = await ElevatedDocumentSave.SaveValidatedAsync(request, afterCommit.Token, reportProgress: () =>
        {
            if (Directory.EnumerateFiles(directory.Path, "*.bak").Any())
            {
                if (afterPublication++ == 0) afterCommit.Cancel();
            }
            else beforePublication++;
        });
        Assert.True(afterCommit.IsCancellationRequested);
        Assert.True(beforePublication >= 6);
        Assert.True(afterPublication >= 3);
        Assert.Equal(stamp, await DocumentFiles.GetStampAsync(path));
        original[0] = 1;
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal([path], Directory.GetFiles(directory.Path));
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafePipeHandle handle, uint requested, [Out] byte[] descriptor,
        uint length, out uint needed);
}
