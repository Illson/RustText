using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using RustText.Demo;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ShellHistoryReadinessTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "cmd /D /Q <nul & ")]
    [InlineData(false, "cmd /D /Q /K rem <nul & ")]
    [InlineData(false, "cmd /D /Q <nul\n")]
    public Task CmdCannotReplayIntoInteractiveInput(bool queued, string prefix) => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, StorageService.OpenForTesting(profile), ["echo replay"]);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            shell.FocusInput();
            // The initial prompt, an intermediate prompt and prompt-like output must not enable replay.
            if (queued) Send(window, input, "echo first");
            Send(window, input, prefix + "set /p RUSTTEXT_ANSWER=answer:^>");
            var run = await OpenHistoryAsync(shell);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.EndsWith("answer:>", StringComparison.Ordinal));
            Assert.False(run.IsEnabled);
            Assert.True(ButtonNamed(shell, "ShellHistoryInsert").IsEnabled);
            Assert.True(ButtonNamed(shell, "ShellHistoryCopy").IsEnabled);
            CloseHistory(window);
            Send(window, input, "manual");
            Send(window, input, "echo RESULT=[%RUSTTEXT_ANSWER%]");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("RESULT=[manual]"));
            Assert.DoesNotContain("echo replay", shell.Output.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CmdReenablesReplayAfterProcessingAWholeBlock() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, StorageService.OpenForTesting(profile), ["echo replay"]);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            shell.FocusInput();
            Send(window, input, "echo first & echo middle\necho last");
            var run = await OpenHistoryAsync(shell);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("last") && run.IsEnabled);
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("echo replay"));
            Assert.DoesNotContain('\u001b', shell.Output.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SlowPowerShellPromptDoesNotArmReplayBetweenQueuedCommands() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile),
            ["Write-Output replay"]);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains('>'));
            shell.FocusInput();
            // Hold the next prompt longer than the old replay timer. Don't delay or replace stdin.
            Send(window, input, """
                class SlowPrompt : System.IO.StringWriter {
                    [void] Write([string] $value) {
                        if ($value.StartsWith('PS ')) {
                            [Console]::Error.WriteLine('delaying-prompt')
                            [System.Threading.Thread]::Sleep(1200)
                        }
                        [Console]::Error.Write($value)
                    }
                }
                [Console]::SetOut([SlowPrompt]::new())
                """);
            Send(window, input, "[Console]::Error.WriteLine('reading-now'); [Console]::Error.WriteLine('answer-' + [Console]::ReadLine())");
            var run = await OpenHistoryAsync(shell);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("delaying-prompt"));
            await HeadlessTests.WaitForAsync(() => run.IsEnabled || shell.Output.Text.Contains("reading-now"));
            Assert.False(run.IsEnabled);
            CloseHistory(window);
            Send(window, input, "manual");
            run = await OpenHistoryAsync(shell);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("answer-manual") && run.IsEnabled);
        }
        finally { window.Close(); }
    });

    private static void Send(Window window, TextBox input, string text)
    {
        input.Text = text;
        window.KeyPress(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, "");
        window.KeyRelease(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, "");
    }

    private static Button ButtonNamed(ShellTab shell, string name) =>
        shell.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == name);

    private static async Task<Button> OpenHistoryAsync(ShellTab shell)
    {
        var open = ButtonNamed(shell, "ShellHistory");
        await HeadlessTests.WaitForAsync(() => open.IsEnabled);
        open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return ButtonNamed(shell, "ShellHistoryRun");
    }

    private static void CloseHistory(Window window)
    {
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
    }
}
