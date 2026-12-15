using System.Globalization;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ShellTabTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task EarlyShellDoesNotReplaceSavedDraft() => HeadlessTests.RunAsync(async profile =>
    {
        const string text = "Несохранённый черновик";
        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSessionAsync(new SessionState([new SessionTab(2, null, TextEncodingKind.Utf8)]),
            new Dictionary<long, string> { [2] = text });

        for (var start = 0; start < 2; start++)
        {
            var window = new MainWindow([]);
            window.Show();
            try
            {
                if (start == 0)
                {
                    Assert.False(Flag("_restoreFinished"));
                    await (Task)typeof(MainWindow).GetMethod("OpenShellAsync", Private)!.Invoke(window, [ShellKind.Cmd])!;
                }
                await HeadlessTests.WaitForAsync(() => Flag("_restoreFinished"));
                Assert.Equal(text, Assert.Single(window.GetVisualDescendants().OfType<TextEditor>()).Text);
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => Flag("_closed"));
            }

            bool Flag(string field) => (bool)typeof(MainWindow).GetField(field, Private)!.GetValue(window)!;
        }
    });

    [Fact]
    public Task TrimmingOutputDoesNotRetainItForUndo() => HeadlessTests.RunAsync(profile =>
    {
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, StorageService.OpenForTesting(profile), []);
        var document = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>()).Document;
        var append = typeof(ShellTab).GetMethod("Append", Private)!;
        var chunk = new string('x', 1023) + "\n";
        append.Invoke(shell, ["first-marker\n"]);
        for (var i = 0; i < 800; i++) append.Invoke(shell, [chunk]);
        append.Invoke(shell, ["last-marker\n"]);
        Assert.DoesNotContain("first-marker", document.Text);
        Assert.EndsWith("last-marker\n", document.Text);
        Assert.False(document.UndoStack.CanUndo);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("chcp 437 >nul")]
    [InlineData("call switch.cmd")]
    public Task CmdPreservesUnicodePathsAcrossCodePageChanges(string changePage) => HeadlessTests.RunAsync(async profile =>
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            var workingDirectory = Directory.CreateDirectory(Path.Combine(profile, "working")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "switch.cmd"), "@chcp 437 >nul\r\n");
            using var shell = new ShellTab(ShellKind.Cmd, workingDirectory, 14, StorageService.OpenForTesting(profile), []);
            var window = new Window { Content = shell };
            window.Show();
            try
            {
                var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
                var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
                await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
                shell.FocusInput();
                Send($"{changePage} && echo ready>changed.txt");
                await HeadlessTests.WaitForAsync(() => File.Exists(Path.Combine(workingDirectory, "changed.txt")));
                Send("mkdir Привет\nmkdir 漢字\nexit 0");
                await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
                Assert.Equal(new[] { "Привет", "漢字" }, Directory.GetDirectories(workingDirectory)
                    .Select(Path.GetFileName).Order(StringComparer.Ordinal));

                void Send(string command)
                {
                    input.Text = command;
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                }
            }
            finally { window.Close(); }
        }
        finally { CultureInfo.CurrentCulture = culture; }
    });

    [Theory]
    [InlineData(false, "set RUSTTEXT_HISTORY=rusttext-history-\r\necho %RUSTTEXT_HISTORY%passed")]
    [InlineData(true, "$rustTextHistory = 'rusttext-history-'\r\nWrite-Output ($rustTextHistory + 'passed')")]
    public Task PastedCommandsRunInOrderAndCanBeRecalledAfterRestart(bool powerShell, string commands) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var kind = powerShell ? ShellKind.PowerShell : ShellKind.Cmd;
            var expected = commands.Replace("\r\n", "\n") + "\nexit 0";
            for (var start = 0; start < 2; start++)
            {
                var window = new MainWindow([]);
                window.Show();
                try
                {
                    await HeadlessTests.WaitForAsync(() => Flag("_restoreFinished"));
                    await (Task)typeof(MainWindow).GetMethod("OpenShellAsync", Private)!.Invoke(window, [kind])!;
                    var shell = Assert.Single(window.GetVisualDescendants().OfType<ShellTab>());
                    var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
                    var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
                    var elevated = Assert.Single(shell.GetLogicalDescendants().OfType<Button>(),
                        button => Equals(button.Content, "От администратора"));
                    await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
                    shell.FocusInput();
                    if (start == 0)
                    {
                        await window.Clipboard!.SetTextAsync(commands);
                        window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                        await HeadlessTests.WaitForAsync(() => input.Text?.Replace("\r\n", "\n") == commands.Replace("\r\n", "\n"));
                        Assert.DoesNotContain("rusttext-history-passed", output.Text);
                        Assert.False(elevated.IsEnabled);
                        window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, "");
                        window.KeyTextInput("exit 0");
                        Assert.Equal(expected, input.Text?.Replace("\r\n", "\n"));
                        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                        await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
                        Assert.Contains("rusttext-history-passed", output.Text);
                        Assert.Contains("Сеанс завершён · код 0", output.Text);
                    }
                    else
                    {
                        input.Text = "Черновик";
                        window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
                        Assert.Equal(expected, input.Text);
                        Assert.DoesNotContain("rusttext-history-passed", output.Text);
                        window.KeyPress(Key.Down, RawInputModifiers.Control, PhysicalKey.ArrowDown, "");
                        Assert.Equal("Черновик", input.Text);
                    }
                }
                finally
                {
                    window.Close();
                    await HeadlessTests.WaitForAsync(() => Flag("_closed"));
                }

                bool Flag(string field) => (bool)typeof(MainWindow).GetField(field, Private)!.GetValue(window)!;
            }

            var other = powerShell ? ShellKind.Cmd : ShellKind.PowerShell;
            Assert.Empty(await StorageService.OpenForTesting(profile).LoadShellHistoryAsync(other, CancellationToken.None));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PowerShellRunsPastedPipelineAsOneScript(bool withoutHistory) => HeadlessTests.RunAsync(async profile =>
    {
        const string script = """
            $items = 1..3 |
                ForEach-Object {
                    # rusttext-pipeline
                    "Привет-$($_)" |
                        ForEach-Object { "[$_]" }
                }
            """;
        const string readResult = "Write-Output ($items -join ',')";
        var storage = StorageService.OpenForTesting(profile);
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, storage, []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
            await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
            shell.FocusInput();
            var expected = script.ReplaceLineEndings("\n") + "\n";
            await window.Clipboard!.SetTextAsync(expected.ReplaceLineEndings("\r\n"));
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            await HeadlessTests.WaitForAsync(() => input.Text?.ReplaceLineEndings("\n") == expected);
            window.KeyPress(Key.Enter, withoutHistory ? RawInputModifiers.Control : RawInputModifiers.None, PhysicalKey.Enter, "");
            Send(window, input, readResult);
            Send(window, input, "exit 0");
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);

            Assert.Contains("[Привет-1],[Привет-2],[Привет-3]", output.Text);
            var history = await storage.LoadShellHistoryAsync(ShellKind.PowerShell, CancellationToken.None);
            if (withoutHistory)
            {
                Assert.DoesNotContain("rusttext-pipeline", output.Text);
                Assert.Equal(["exit 0", readResult], history);
            }
            else
            {
                Assert.Contains(expected, output.Text.ReplaceLineEndings("\n"));
                Assert.Equal(["exit 0", readResult, expected], history);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PowerShellReceivesPlainAnswersAfterMultilineCommand() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
            shell.FocusInput();
            Send(window, input, "Set-StrictMode -Version Latest; $ErrorActionPreference = 'Stop'");
            Send(window, input, "");
            Send(window, input, "$a = [Console]::ReadLine()\n$b = [Console]::ReadLine()\nWrite-Output \"<$a><$b>\"");
            Send(window, input, "ответ\r\n", RawInputModifiers.Control);
            Send(window, input, "", RawInputModifiers.Control);
            Send(window, input, "exit 0");
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.Contains("<ответ><>", output.Text);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CmdReceivesPrivateAnswerWithoutSavingIt(bool useButton) => HeadlessTests.RunAsync(async profile =>
    {
        const string answer = "synthetic-private-answer";
        const string prompt = "rusttext-answer:";
        var storage = StorageService.OpenForTesting(profile);
        using (var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, []))
        {
            var window = new Window { Content = shell };
            window.Show();
            try
            {
                var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
                var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
                await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
                shell.FocusInput();
                Send(window, input, "set /p RUSTTEXT_ANSWER=" + prompt);
                await HeadlessTests.WaitForAsync(() => output.Text.EndsWith(prompt, StringComparison.Ordinal));
                if (useButton)
                {
                    input.Text = answer;
                    var button = Assert.Single(shell.GetLogicalDescendants().OfType<Button>(),
                        item => Equals(item.Content, "Без истории"));
                    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                else Send(window, input, answer, RawInputModifiers.Control);

                Send(window, input, "echo %RUSTTEXT_ANSWER%>answer.txt & exit 0");
                await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
                Assert.Equal(answer, File.ReadAllText(Path.Combine(profile, "answer.txt")).TrimEnd());
                Assert.DoesNotContain(answer, output.Text);
            }
            finally { window.Close(); }
        }

        var restarted = StorageService.OpenForTesting(profile);
        Assert.DoesNotContain(answer, File.ReadAllText(Path.Combine(restarted.RootDirectory, "cmd-history.json")));
        var history = await restarted.LoadShellHistoryAsync(ShellKind.Cmd, CancellationToken.None);
        Assert.Equal(new[] { "echo %RUSTTEXT_ANSWER%>answer.txt & exit 0", "set /p RUSTTEXT_ANSWER=" + prompt }, history);
        using var reopened = new ShellTab(ShellKind.Cmd, profile, 14, restarted, history);
        var reopenedWindow = new Window { Content = reopened };
        reopenedWindow.Show();
        try
        {
            var input = Assert.Single(reopened.GetLogicalDescendants().OfType<TextBox>());
            reopened.FocusInput();
            foreach (var command in history)
            {
                reopenedWindow.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
                Assert.Equal(command, input.Text);
            }
        }
        finally { reopenedWindow.Close(); }
    });

    [Fact]
    public Task CmdQueuesEnterWhileHistoryIsBlocked() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var gate = (SemaphoreSlim)typeof(StorageService).GetField("_shellHistoryGate", Private)!.GetValue(storage)!;
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            shell.FocusInput();
            await gate.WaitAsync();
            try
            {
                Send(window, input, "echo first>order.txt");
                Send(window, input, "echo second>>order.txt & exit 0");
                Assert.Empty(input.Text ?? "");
            }
            finally { gate.Release(); }
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.Equal(new[] { "first", "second" }, File.ReadAllLines(Path.Combine(profile, "order.txt"))
                .Select(line => line.TrimEnd()));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CmdReceivesTrailingBlankLineBeforeNextSubmission() => HeadlessTests.RunAsync(async profile =>
    {
        const string prompt = "rusttext-empty-answer:";
        const string batch = "set RUSTTEXT_ANSWER=initial\r\nset /p RUSTTEXT_ANSWER=" + prompt + "\r\n\r\n";
        var storage = StorageService.OpenForTesting(profile);
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
            shell.FocusInput();
            Send(window, input, batch);
            await HeadlessTests.WaitForAsync(() => output.Text.Split(prompt, StringSplitOptions.None).Length >= 3);
            Send(window, input, "echo %RUSTTEXT_ANSWER%>next.txt & exit 0");
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.Equal("initial", File.ReadAllText(Path.Combine(profile, "next.txt")).TrimEnd());
            var history = await storage.LoadShellHistoryAsync(ShellKind.Cmd, CancellationToken.None);
            Assert.Equal(batch.Replace("\r\n", "\n"), history[1]);
        }
        finally { window.Close(); }
    });

    private static void Send(Window window, TextBox input, string text, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        input.Text = text;
        window.KeyPress(Key.Enter, modifiers, PhysicalKey.Enter, "");
    }

    [Fact]
    public Task SessionExitIsReportedAfterTheShellOutput() => HeadlessTests.RunAsync(async profile =>
    {
        const string startupMessage = "Сеанс запущен";
        const string exitMessage = "[Терминал] Сеанс завершён · код 0";

        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var output = Assert.Single(shell.GetLogicalDescendants().OfType<TextEditor>());
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            await HeadlessTests.WaitForAsync(() => output.Text.Contains('>'));
            Assert.DoesNotContain(startupMessage, output.Text);
            Assert.DoesNotContain(shell.GetLogicalDescendants().OfType<TextBlock>(),
                label => label.Text == startupMessage);

            input.Text = "echo rusttext-shell-marker & exit 0";
            shell.FocusInput();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");

            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            var lines = output.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("rusttext-shell-marker", lines[^2]);
            Assert.Equal(exitMessage, lines[^1]);
        }
        finally
        {
            window.Close();
        }
    });
}
