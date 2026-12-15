using System.Globalization;
using System.IO.Pipes;
using System.Text;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

public sealed class ElevatedShellCommandTests
{
    [Theory]
    [InlineData("cmd", "echo Привет & echo ошибка 1>&2 & set /p RustTextProbe= & if defined RustTextProbe (exit /b 1) else (exit /b 17)", 17)]
    [InlineData("powershell", "Write-Output 'Привет'; [Console]::Error.WriteLine('ошибка'); if ($null -eq [Console]::ReadLine()) { exit 23 }; exit 1", 23)]
    public async Task WorkerReturnsBothStreamsAndExitCodeWithClosedInput(string shell, string command, int exitCode)
    {
        var result = await RunWorkerAsync(Environment.ProcessId, shell, command);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Contains("Привет", result.Output);
        Assert.Contains("ошибка", result.Output);
    }

    [Fact]
    public async Task PowerShellRunsTheWholePipelineAndHonorsExit()
    {
        const string script = "using namespace System.IO\r\n$items = 1..3 |\r\n  ForEach-Object {\r\n    $_ * 2\r\n  }\r\n" +
            "Write-Host ([Path]::GetFileName('dir/Привет ') + ($items -join ',')) -ForegroundColor Red\r\n" +
            "exit 23\r\nWrite-Output 'unexpected'\r\n";
        var result = await RunWorkerAsync(Environment.ProcessId, "powershell", script);

        Assert.Equal(23, result.ExitCode);
        Assert.Equal("Привет 2,4,6", result.Output.Trim());
    }

    [Fact]
    public async Task PowerShellErrorDoesNotPrintTheWorkerScript()
    {
        var result = await RunWorkerAsync(Environment.ProcessId, "powershell", "Write-Error ('test-' + 'message')\nexit 19");
        Assert.Equal(19, result.ExitCode);
        Assert.Contains("test-message", result.Output);
        Assert.DoesNotContain("FromBase64String", result.Output);
        Assert.DoesNotContain("CLIXML", result.Output);
    }

    [Fact]
    public async Task CmdRunsLinesInOneProcessAndHonorsExit()
    {
        const string commands = "set \"RUSTTEXT_TEST=Привет\"\r\n\r\necho %RUSTTEXT_TEST%\r\n" +
            "echo ошибка 1>&2\r\nexit /b 17\r\necho unexpected\r\n";
        var result = await RunWorkerAsync(Environment.ProcessId, "cmd", commands);

        Assert.Equal(17, result.ExitCode);
        Assert.Contains("Привет", result.Output);
        Assert.Contains("ошибка", result.Output);
        Assert.DoesNotContain("unexpected", result.Output);
        Assert.DoesNotContain("RUSTTEXT_TEST", result.Output);
    }

    [Fact]
    public async Task CmdBatchKeepsInputClosedAndDeletesScriptAfterExit()
    {
        const string script = "set /p RUSTTEXT_PROBE=\n" +
            "echo %~f0\nfor %%i in (Привет мир) do (\n  echo %%i\n)\rexit /b 31";
        var result = await RunWorkerAsync(Environment.ProcessId, "cmd", script);

        Assert.Equal(31, result.ExitCode);
        var lines = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(".cmd", lines[0]);
        Assert.False(File.Exists(lines[0]));
        Assert.Equal("Привет", lines[1]);
        Assert.Equal("мир", lines[2]);
    }

    [Fact]
    public async Task WorkerRejectsPipeOwnedByUnexpectedProcess()
    {
        var result = await RunWorkerAsync(Environment.ProcessId + 1, "cmd", "echo unexpected");

        Assert.Equal(125, result.ExitCode);
        Assert.Empty(result.Output);
    }

    private static async Task<(int? ExitCode, string Output)> RunWorkerAsync(int ownerPid, string shell, string command)
    {
        var pipeId = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new NamedPipeServerStream("rusttext-elevated-" + pipeId,
            PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync(timeout.Token);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
        var owner = ownerPid.ToString(CultureInfo.InvariantCulture);
        var worker = Task.Run(() => ElevatedShellCommand.TryRunWorker(
            ["--run-elevated-shell-command", owner, pipeId, shell, encoded]));

        await connected;
        using var reader = new StreamReader(server, Encoding.UTF8);
        var output = await reader.ReadToEndAsync(timeout.Token);
        return (await worker.WaitAsync(timeout.Token), output);
    }
}
