using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ShellTabTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void ShellActivitySurvivesSplitSignalsAndPreservesOrdinaryOutput()
    {
        var reader = new ShellActivityReader();
        var states = new List<bool>();
        var output = new System.Text.StringBuilder();
        var acknowledgements = 0;
        var text = $"a\u001b[0m{reader.Prefix}Btext{reader.Prefix}E{reader.Prefix}R";
        foreach (var character in text)
            output.Append(reader.Read(character.ToString(), states.Add, () => acknowledgements++));
        Assert.Equal(1, acknowledgements);
        output.Append(reader.Read($"{reader.Prefix}Bmore{reader.Prefix}E!\u001b]", states.Add));
        output.Append(reader.Finish());
        Assert.Equal([true, false, true, false], states);
        Assert.Equal("a\u001b[0mtextmore!\u001b]", output.ToString());
    }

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
                        await HeadlessTests.WaitForAsync(() => elevated.IsEnabled);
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

    [Theory]
    [InlineData(true, "1..3 |\r\n    ForEach-Object { $_ * 2 }\r\n")]
    [InlineData(false, "set A=42\necho %A%\n")]
    public Task ElevationSendsTheWholeBlockAndKeepsItOnCancel(bool powerShell, string block) =>
        HeadlessTests.RunAsync(async profile =>
        {
            var kind = powerShell ? ShellKind.PowerShell : ShellKind.Cmd;
            var storage = StorageService.OpenForTesting(profile);
            using var shell = new ShellTab(kind, profile, 14, storage, []);
            var window = new Window { Content = shell };
            window.Show();
            try
            {
                var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
                var elevated = shell.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "От администратора"));
                input.Text = " \n ";
                Assert.False(elevated.IsEnabled);
                input.Text = block;
                await HeadlessTests.WaitForAsync(() => elevated.IsEnabled);
                var sent = new List<(ShellKind Kind, string Text)>();
                Task<int?> Run(ShellKind target, string text, Func<string, Task> append, CancellationToken token)
                {
                    Assert.False(input.IsEnabled);
                    Assert.False(elevated.IsEnabled);
                    sent.Add((target, text));
                    return Task.FromResult<int?>(sent.Count == 1 ? null : 0);
                }

                await shell.RunElevatedAsync(Run);
                Assert.Equal((kind, block), Assert.Single(sent));
                Assert.Equal(block, input.Text);
                Assert.True(elevated.IsEnabled);
                await shell.RunElevatedAsync(Run);
                Assert.Equal(2, sent.Count);
                Assert.Equal((kind, block), sent[1]);
                Assert.Empty(input.Text ?? "");
                Assert.False(elevated.IsEnabled);
                Assert.Empty(await storage.LoadShellHistoryAsync(kind, CancellationToken.None));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task PowerShellShowsOneAnswerForPastedIfElseAndKeepsTheCommandVisible() =>
        HeadlessTests.RunAsync(async profile =>
        {
            const string script = """
                $zipPath = Join-Path (Get-Location) 'probe.zip'

                # Check the downloaded size before unpacking.
                if ((Get-Item $zipPath).Length -lt 10MB) {
                    Write-Host "Ошибка: скачалась страница размером $((Get-Item $zipPath).Length) байт." -ForegroundColor Red
                } else {
                    throw ('unexpected-' + 'else')
                }
                """;
            var folder = Directory.CreateDirectory(Path.Combine(profile, "working directory with spaces")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(folder, "probe.zip"), new byte[540485]);
            using var shell = new ShellTab(ShellKind.PowerShell, folder, 14, StorageService.OpenForTesting(profile), []);
            var window = new Window { Content = shell, Width = 480, Height = 350 };
            window.Show();
            try
            {
                var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
                var output = shell.Output;
                await HeadlessTests.WaitForAsync(() => output.Text.EndsWith("> "));
                var prompt = output.Text;
                shell.FocusInput();
                await window.Clipboard!.SetTextAsync(script.ReplaceLineEndings("\r\n") + "\r\n");
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
                await HeadlessTests.WaitForAsync(() => input.Text?.Contains("unexpected-") == true);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                const string answer = "Ошибка: скачалась страница размером 540485 байт.";
                await HeadlessTests.WaitForAsync(() => output.Text.Contains(answer) && output.Text.EndsWith(prompt));
                var transcript = output.Text.ReplaceLineEndings("\n");
                Assert.Equal(prompt + "\n" + script.ReplaceLineEndings("\n") + "\n" + answer + "\n" + prompt, transcript);
                window.UpdateLayout();
                var last = shell.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "ShellLastCommand");
                Assert.True(last.IsVisible && last.Bounds.Height > 0);
                input.Text = "draft";
                Click(window, last);
                var flyout = Assert.IsType<Flyout>(last.Flyout);
                await HeadlessTests.WaitForAsync(() => flyout.IsOpen);
                var content = Assert.IsType<ScrollViewer>(flyout.Content);
                Assert.Equal(script.ReplaceLineEndings("\n") + "\n", Assert.IsType<SelectableTextBlock>(content.Content).Text);
                flyout.Hide();
                Assert.Equal("draft", input.Text);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ElevatedCommandCompletionKeepsFocusInOtherPane() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var editor = new TextBox();
        Grid.SetColumn(editor, 1);
        var panes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { shell, editor } };
        var window = new Window { Content = panes, Width = 1000, Height = 350 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            shell.FocusInput();
            input.Text = "Start-Sleep -Seconds 5";
            var exit = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = shell.RunElevatedAsync((_, _, _, _) => exit.Task);
            Assert.False(input.IsEnabled);
            editor.Focus();
            window.KeyTextInput("first");
            exit.SetResult(0);
            await running;

            Assert.True(input.IsEnabled);
            Assert.True(editor.IsFocused);
            window.KeyTextInput("rest");
            Assert.Equal("firstrest", editor.Text);
            Assert.Empty(input.Text ?? "");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HistoryPanelPreviewsCommandsAndRestoresDraftUntilRun() => HeadlessTests.RunAsync(async profile =>
    {
        const string command = "1..3 |\n    ForEach-Object { \"item_$($_)\" }";
        const string draft = "unsent draft";
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile),
            ["Write-Output 42", command]);
        var window = new Window { Content = shell, Width = 650, Height = 250 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var buttons = shell.GetLogicalDescendants().OfType<Button>().ToList();
            var history = buttons.Single(button => button.Name == "ShellHistory");
            var run = buttons.Single(button => button.Classes.Contains("focus-primary"));
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains('>'));
            input.Text = draft;
            async Task InsertAsync(int index, string expected)
            {
                var previous = input.Text;
                window.UpdateLayout();
                Click(window, history);
                HistoryControl<ListBox>(shell, "ShellHistoryList").SelectedIndex = index;
                window.UpdateLayout();
                Assert.Equal(expected, HistoryControl<SelectableTextBlock>(shell, "ShellHistoryText").Text);
                Assert.Equal(previous, input.Text);
                Click(window, HistoryControl<Button>(shell, "ShellHistoryInsert"));
                await HeadlessTests.WaitForAsync(() => input.IsFocused);
                Assert.Equal(expected, input.Text);
            }

            await InsertAsync(1, command);
            Assert.DoesNotContain("item_1", shell.Output.Text);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            Assert.Equal("Write-Output 42", input.Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal(draft, input.Text);

            await InsertAsync(0, "Write-Output 42");
            input.Text = "unsent second draft";
            await InsertAsync(1, command);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal("unsent second draft", input.Text);

            var longLine = new string('x', 240);
            input.Text = longLine;
            input.CaretIndex = longLine.Length;
            window.UpdateLayout();
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            Assert.Equal(longLine, input.Text);
            Assert.True(input.CaretIndex < longLine.Length);
            window.KeyPress(Key.Up, RawInputModifiers.Control, PhysicalKey.ArrowUp, "");
            window.KeyPress(Key.Up, RawInputModifiers.Control, PhysicalKey.ArrowUp, "");
            Assert.Equal(command, input.Text);
            window.UpdateLayout();
            Assert.True(input.Bounds.Width > window.Bounds.Width * 0.9);
            Click(window, run);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("item_3"));
            Assert.True(input.IsFocused);
            Assert.Empty(input.Text ?? "");
            Send(window, input, "exit 0");
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.False(run.IsEnabled);
            Assert.True(history.IsEnabled);
            window.UpdateLayout();
            Click(window, history);
            Assert.False(HistoryControl<Button>(shell, "ShellHistoryInsert").IsEnabled);
            Assert.False(HistoryControl<Button>(shell, "ShellHistoryRun").IsEnabled);
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistoryCopy"));
            Assert.Equal("exit 0", await window.Clipboard!.TryGetTextAsync());
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HistorySearchCopiesAndRunsTheFullBlockWithoutChangingDraft() => HeadlessTests.RunAsync(async profile =>
    {
        var command = "rem " + new string('x', 240) + "\nset RUSTTEXT_CHECK=history-\necho %RUSTTEXT_CHECK%ok\n";
        const string draft = "echo unsent\necho second line";
        var storage = StorageService.OpenForTesting(profile);
        await storage.RecordShellCommandAsync(ShellKind.Cmd, command, CancellationToken.None);
        var history = await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo other", CancellationToken.None);
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, history);
        var window = new Window { Content = shell, Width = 380, Height = 400 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var open = HistoryControl<Button>(shell, "ShellHistory");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains('>'));
            input.Text = draft;
            window.UpdateLayout();
            Click(window, open);
            var search = HistoryControl<TextBox>(shell, "ShellHistorySearch");
            var list = HistoryControl<ListBox>(shell, "ShellHistoryList");
            Assert.Equal(2, list.ItemCount);
            search.Text = "missing";
            await HeadlessTests.WaitForAsync(() => list.ItemCount == 0);
            Assert.False(HistoryControl<Button>(shell, "ShellHistoryCopy").IsEnabled);
            Assert.False(HistoryControl<Button>(shell, "ShellHistoryRun").IsEnabled);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            await HeadlessTests.WaitForAsync(() => input.IsFocused);
            Assert.Equal(draft, input.Text);

            window.UpdateLayout();
            Click(window, open);
            HistoryControl<TextBox>(shell, "ShellHistorySearch").Text = "rusttext_check";
            var preview = HistoryControl<SelectableTextBlock>(shell, "ShellHistoryText");
            await HeadlessTests.WaitForAsync(() => preview.Text == command);
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistoryCopy"));
            Assert.Equal(command, (await window.Clipboard!.TryGetTextAsync())?.ReplaceLineEndings("\n"));
            Assert.DoesNotContain("history-ok", shell.Output.Text);
            Assert.Equal(draft, input.Text);
            window.UpdateLayout();
            var run = HistoryControl<Button>(shell, "ShellHistoryRun");
            var point = run.TranslatePoint(new Point(run.Bounds.Width / 2, run.Bounds.Height / 2), window)!.Value;
            Click(window, run);
            window.UpdateLayout();
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("history-ok"));
            Assert.True(input.IsFocused);
            Assert.Equal(draft, input.Text);
            Assert.DoesNotContain("unsent", shell.Output.Text);
            var saved = await storage.LoadShellHistoryAsync(ShellKind.Cmd, CancellationToken.None);
            Assert.Equal(command, saved[0]);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task HistoryFilterAndActionsFitNarrowPane() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, StorageService.OpenForTesting(profile), ["echo saved"]);
        var window = new Window { Content = shell, Width = 380, Height = 450 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistory"));
            window.UpdateLayout();
            var search = HistoryControl<TextBox>(shell, "ShellHistorySearch");
            window.KeyTextInput("saved");
            foreach (var width in new[] { 205, 160, 380 })
            {
                shell.Width = width;
                window.UpdateLayout();
                Assert.Equal(width, shell.Bounds.Width);
                Assert.Equal("saved", search.Text);
                var scroll = Assert.Single(search.GetVisualDescendants().OfType<ScrollViewer>());
                Assert.True(scroll.Viewport.Width >= 40);
                foreach (var action in new[] { "Copy", "Insert", "Run", "Close" })
                {
                    var button = HistoryControl<Button>(shell, "ShellHistory" + action);
                    var x = button.TranslatePoint(default, shell)!.Value.X;
                    Assert.InRange(x, 0, width - button.Bounds.Width);
                }
            }
        }
        finally { window.Close(); }
    });

    private static T HistoryControl<T>(ShellTab shell, string name) where T : Control =>
        shell.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReturningToOpenHistoryRestoresKeyboardNavigation(bool closeOther) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo saved-old", CancellationToken.None);
        await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo saved-new", CancellationToken.None);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            var shell = await OpenCmdAsync(window);
            var header = ActiveHeader(window);
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            input.Text = "echo draft";
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistory"));
            var filter = HistoryControl<TextBox>(shell, "ShellHistorySearch");
            window.KeyTextInput("sav");
            Assert.Equal("sav", filter.Text);
            Press(Key.N, PhysicalKey.N, RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => !header.IsSelected);
            if (closeOther) Press(Key.W, PhysicalKey.W, RawInputModifiers.Control);
            else await SelectHeaderAsync(window, header);

            await HeadlessTests.WaitForAsync(() => header.IsSelected && filter.IsFocused);
            window.KeyTextInput("ed");
            Assert.Equal("saved", filter.Text);
            Press(Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal("echo saved-old", HistoryControl<SelectableTextBlock>(shell, "ShellHistoryText").Text);
            if (closeOther)
            {
                Press(Key.Enter, PhysicalKey.Enter);
                Assert.Equal("echo saved-old", input.Text);
            }
            Press(Key.Escape, PhysicalKey.Escape);
            Assert.True(input.IsFocused);
            Assert.Equal("echo draft", input.Text);
            Assert.DoesNotContain("echo saved-old", shell.Output.Text);
            Assert.DoesNotContain("echo draft", shell.Output.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }

        void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPress(key, modifiers, physical, "");
            window.KeyRelease(key, modifiers, physical, "");
        }
    });

    private static TabItem ActiveHeader(MainWindow window)
    {
        var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
        return (TabItem)tab.GetType().GetProperty("Item")!.GetValue(tab)!;
    }

    private static async Task SelectHeaderAsync(MainWindow window, TabItem header)
    {
        var point = await HeadlessTests.VisibleTabHeaderPointAsync(window, header);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        await HeadlessTests.WaitForAsync(() => header.IsSelected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HistoryReflectsCommandsSavedInAnotherTab(bool panelOpen) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        if (panelOpen) await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo saved", CancellationToken.None);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            var first = await OpenCmdAsync(window);
            var header = ActiveHeader(window);
            var input = Assert.Single(first.GetLogicalDescendants().OfType<TextBox>());
            input.Text = "echo draft";
            var open = HistoryControl<Button>(first, "ShellHistory");
            window.UpdateLayout();
            if (panelOpen)
            {
                Click(window, open);
                HistoryControl<TextBox>(first, "ShellHistorySearch").Text = "echo";
            }
            else Assert.False(open.IsEnabled);

            var second = await OpenCmdAsync(window);
            Assert.NotSame(first, second);
            second.FocusInput();
            Assert.Single(second.GetLogicalDescendants().OfType<TextBox>()).Text = "echo newer";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            await HeadlessTests.WaitForAsync(() => second.Output.Text.Contains("echo newer"));
            await SelectHeaderAsync(window, header);
            window.UpdateLayout();
            Assert.True(open.IsEnabled);
            if (!panelOpen) Click(window, open);
            var list = HistoryControl<ListBox>(first, "ShellHistoryList");
            var filter = HistoryControl<TextBox>(first, "ShellHistorySearch");
            var preview = HistoryControl<SelectableTextBlock>(first, "ShellHistoryText");
            Assert.Equal(panelOpen ? 2 : 1, list.ItemCount);
            if (panelOpen)
            {
                Assert.Equal("echo", filter.Text);
                Assert.Equal("echo saved", preview.Text);
                Assert.Equal(1, list.SelectedIndex);
            }
            filter.Text = "newer";
            Assert.Equal("echo newer", preview.Text);
            Assert.Equal("echo draft", input.Text);
            Assert.DoesNotContain("echo newer", first.Output.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateSaveInAnotherTabKeepsHistoryKeyboardNavigation(bool focusRun) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        foreach (var command in new[] { "echo oldest", "echo selected", "echo recent" })
            await storage.RecordShellCommandAsync(ShellKind.Cmd, command, CancellationToken.None);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            var first = await OpenCmdAsync(window);
            var header = ActiveHeader(window);
            var input = Assert.Single(first.GetLogicalDescendants().OfType<TextBox>());
            input.Text = "echo draft";
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(first, "ShellHistory"));
            var list = HistoryControl<ListBox>(first, "ShellHistoryList");
            var second = await OpenCmdAsync(window);
            // Hold the write until the user returns to the first tab and focuses a row.
            var shared = typeof(MainWindow).GetField("_storage", Private)!.GetValue(window);
            var gate = (SemaphoreSlim)typeof(StorageService).GetField("_shellHistoryGate", Private)!.GetValue(shared)!;
            await gate.WaitAsync();
            try
            {
                second.FocusInput();
                Send(window, Assert.Single(second.GetLogicalDescendants().OfType<TextBox>()), "echo newest");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                await SelectHeaderAsync(window, header);
                await HeadlessTests.WaitForAsync(() => first.HistorySearch!.IsFocused);
                window.UpdateLayout();
                Click(window, Assert.IsType<ListBoxItem>(list.ContainerFromIndex(1)));
                Assert.True(list.IsKeyboardFocusWithin);
                if (focusRun) Assert.True(HistoryControl<Button>(first, "ShellHistoryRun").Focus());
            }
            finally { gate.Release(); }

            await HeadlessTests.WaitForAsync(() => list.ItemCount == 4);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
            Assert.Equal("echo selected", HistoryControl<SelectableTextBlock>(first, "ShellHistoryText").Text);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal("echo oldest", input.Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal("echo draft", input.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task LateInitialReadDoesNotOverwriteANewerSave() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, []);
        var snapshot = await storage.LoadShellHistoryAsync(ShellKind.Cmd, CancellationToken.None);
        await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo newer", CancellationToken.None);
        var open = HistoryControl<Button>(shell, "ShellHistory");
        await HeadlessTests.WaitForAsync(() => open.IsEnabled);
        shell.SetInitialHistory(snapshot);
        Assert.True(open.IsEnabled);
        open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("echo newer", HistoryControl<SelectableTextBlock>(shell, "ShellHistoryText").Text);
    });

    [Fact]
    public Task EvictionInAnotherTabCannotChangeTheInputOrArmAnotherCommand() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var commands = Enumerable.Range(1, 100).Select(i => $"echo item-{i}").ToList();
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "cmd-history.json"),
            System.Text.Json.JsonSerializer.Serialize(commands));
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, commands);
        var window = new Window { Content = shell, Width = 850, Height = 350 };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            input.Text = "echo draft";
            var open = HistoryControl<Button>(shell, "ShellHistory");
            window.UpdateLayout();
            Click(window, open);
            HistoryControl<ListBox>(shell, "ShellHistoryList").SelectedIndex = 99;
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistoryInsert"));
            Assert.Equal("echo item-100", input.Text);
            window.UpdateLayout();
            Click(window, open);
            var list = HistoryControl<ListBox>(shell, "ShellHistoryList");
            list.SelectedIndex = 99;
            foreach (var command in new[] { "echo new", "echo newer" })
            {
                await storage.RecordShellCommandAsync(ShellKind.Cmd, command, CancellationToken.None);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal("echo item-100", input.Text);
                Assert.Equal(-1, list.SelectedIndex);
                Assert.False(HistoryControl<Button>(shell, "ShellHistoryRun").IsEnabled);
                Assert.False(HistoryControl<Button>(shell, "ShellHistoryInsert").IsEnabled);
                Assert.True(string.IsNullOrEmpty(HistoryControl<SelectableTextBlock>(shell, "ShellHistoryText").Text));
            }
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal("echo item-100", input.Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal("echo draft", input.Text);
        }
        finally { window.Close(); }
    });

    private static async Task<ShellTab> OpenCmdAsync(MainWindow window)
    {
        await HeadlessTests.WaitForAsync(() => (bool)typeof(MainWindow).GetField("_restoreFinished", Private)!.GetValue(window)!);
        await (Task)typeof(MainWindow).GetMethod("OpenShellAsync", Private)!.Invoke(window, [ShellKind.Cmd])!;
        await HeadlessTests.WaitForAsync(() => window.GetVisualDescendants().OfType<ShellTab>().Any());
        var shell = Assert.Single(window.GetVisualDescendants().OfType<ShellTab>());
        await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains('>'));
        return shell;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ClosingWorkspaceSearchReturnsToHistoryWithoutSendingTheDraft(bool searchFirst) => HeadlessTests.RunAsync(async profile =>
    {
        const string saved = "echo saved";
        const string draft = "echo hidden-draft";
        var storage = StorageService.OpenForTesting(profile);
        await storage.RecordShellCommandAsync(ShellKind.Cmd, saved, CancellationToken.None);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            var shell = await OpenCmdAsync(window);
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            input.Text = draft;
            shell.FocusInput();
            void OpenSearch()
            {
                window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
                window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
                Assert.True(window.FindControl<Border>("PanelHost")!.IsVisible);
            }

            if (searchFirst) OpenSearch();
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistory"));
            var filter = HistoryControl<TextBox>(shell, "ShellHistorySearch");
            if (!searchFirst) OpenSearch();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.True(filter.IsFocused);
            Assert.False(input.Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal(saved, input.Text);
            Assert.True(input.IsFocused);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal(draft, input.Text);
            Assert.DoesNotContain(draft, shell.Output.Text);
            Assert.Equal([saved], await storage.LoadShellHistoryAsync(ShellKind.Cmd, CancellationToken.None));
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyExplicitOutputNavigationUncoversTheTerminal(bool focusEditor) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo saved", CancellationToken.None);
        var window = new MainWindow([]);
        window.Show();
        try
        {
            var shell = await OpenCmdAsync(window);
            var tab = typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window);
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            input.Text = "echo draft";
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistory"));
            var filter = HistoryControl<TextBox>(shell, "ShellHistorySearch");
            Assert.True(filter.IsFocused);

            var offset = shell.Output.Text.IndexOf('>');
            typeof(MainWindow).GetMethod("SelectText", Private)!.Invoke(window, [tab, offset, 1, focusEditor, shell.Output]);
            Assert.Equal(">", shell.Output.SelectedText);
            Assert.Equal(focusEditor, shell.Output.IsEffectivelyEnabled);
            Assert.Equal(focusEditor, shell.Output.TextArea.IsFocused);
            Assert.Equal(!focusEditor, filter.IsFocused);
            Assert.Equal("echo draft", input.Text);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public Task ReplayPreservesTheRecalledOccurrenceOfADuplicate(int replayIndex) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        List<string> commands = ["echo A", "echo B", "echo C", "echo B", "echo D"];
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "cmd-history.json"),
            System.Text.Json.JsonSerializer.Serialize(commands));
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, commands);
        var window = new Window { Content = shell, Width = 850, Height = 350 };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            var open = HistoryControl<Button>(shell, "ShellHistory");
            input.Text = "draft";
            window.UpdateLayout();
            Click(window, open);
            HistoryControl<ListBox>(shell, "ShellHistoryList").SelectedIndex = 3;
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistoryInsert"));
            Assert.Equal("echo B", input.Text);
            window.UpdateLayout();
            Click(window, open);
            HistoryControl<ListBox>(shell, "ShellHistoryList").SelectedIndex = replayIndex;
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistoryRun"));
            await HeadlessTests.WaitForAsync(() => open.IsEnabled && shell.Output.Text.Contains(commands[replayIndex]));
            Assert.Equal("echo B", input.Text);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            Assert.Equal("echo D", input.Text);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal("draft", input.Text);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HistoryEnterRecallsWithoutSubmittingAndReplayKeepsTheOriginalDraft(bool focusButton) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var commands = Enumerable.Range(1, 100).Select(i => $"echo item-{i}").ToList();
        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "cmd-history.json"),
            System.Text.Json.JsonSerializer.Serialize(commands));
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, commands);
        var window = new Window { Content = shell, Width = 850, Height = 350 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var open = HistoryControl<Button>(shell, "ShellHistory");
            input.Text = "draft";
            window.UpdateLayout();
            Click(window, open);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            var search = HistoryControl<TextBox>(shell, "ShellHistorySearch");
            search.Text = "item-100";
            if (focusButton) Assert.True(HistoryControl<Button>(shell, "ShellHistoryInsert").Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal("draft", input.Text);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal("echo item-100", input.Text);
            Assert.True(input.IsFocused);
            window.UpdateLayout();
            Click(window, open);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            window.UpdateLayout();
            Click(window, HistoryControl<Button>(shell, "ShellHistoryRun"));
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("echo item-2") && input.Text == "draft");
            Assert.DoesNotContain("item-100", shell.Output.Text);
            Assert.True(input.IsFocused);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task UpAndDownRecallWholeBlocksUntilEditedAndRestoreDraft() => HeadlessTests.RunAsync(async profile =>
    {
        const string latest = "1..3 |\n    ForEach-Object { $_ * 2 }";
        const string older = "Write-Output 42";
        var storage = StorageService.OpenForTesting(profile);
        await storage.RecordShellCommandAsync(ShellKind.PowerShell, older, CancellationToken.None);
        await storage.RecordShellCommandAsync(ShellKind.PowerShell, latest, CancellationToken.None);
        var saved = await storage.LoadShellHistoryAsync(ShellKind.PowerShell, CancellationToken.None);
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, storage, saved);
        var window = new Window { Content = shell, Width = 480, Height = 350 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            shell.FocusInput();
            input.Text = "draft";
            void Up() => window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            void Down() => window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            Up();
            Assert.Equal(latest, input.Text);
            Up();
            Assert.Equal(older, input.Text);
            Down();
            Assert.Equal(latest, input.Text);
            Down();
            Assert.Equal("draft", input.Text);
            Up();
            input.Text += " # edit";
            input.CaretIndex = input.Text.Length;
            window.UpdateLayout();
            Up();
            Assert.Equal(latest + " # edit", input.Text);
            Assert.True(input.CaretIndex < input.Text.Length);
            Assert.DoesNotContain(older, shell.Output.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TerminalKeepsOutputAndActionsVisibleInShortPane() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell, Width = 800, Height = 155 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var buttons = shell.GetLogicalDescendants().OfType<Button>().ToList();
            var enter = buttons.Single(button => button.Classes.Contains("focus-primary"));
            var privateSend = buttons.Single(button => button.Classes.Contains("focus-outline"));
            var elevate = buttons.Single(button => Equals(button.Content, "От администратора"));
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.EndsWith("> "));
            shell.FocusInput();
            Send(window, input, "Write-Output 42");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("\n42") && shell.Output.Text.EndsWith("> "));
            window.UpdateLayout();
            AssertOutputVisible();
            Assert.Contains(shell.Output.TextArea.TextView.VisualLines,
                line => shell.Output.Document.GetText(line.FirstDocumentLine) == "42");

            input.Text = string.Join('\n', Enumerable.Repeat("# draft", 10));
            await HeadlessTests.WaitForAsync(() => elevate.IsEnabled);
            window.UpdateLayout();
            AssertOutputVisible();
            foreach (var button in new[] { enter, privateSend, elevate })
            {
                var middle = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                var bottom = button.TranslatePoint(new Point(0, button.Bounds.Height), shell)!.Value.Y;
                Assert.InRange(bottom, 1, shell.Bounds.Height);
                Assert.True(window.InputHitTest(middle) is Visual hit && (hit == button || button.IsVisualAncestorOf(hit)));
            }

            Click(window, enter);
            Assert.Empty(input.Text);
            // The input clears immediately. The command appears in the output after the history write finishes.
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("# draft"));

            void AssertOutputVisible()
            {
                var view = shell.Output.TextArea.TextView;
                Assert.True(view.Bounds.Height >= view.DefaultLineHeight,
                    $"Output view is {view.Bounds.Height} px tall, expected at least {view.DefaultLineHeight} px.");
                Assert.NotEmpty(view.VisualLines);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TerminalKeepsReadingPositionUntilEndIsClicked() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell, Width = 650, Height = 320 };
        window.Show();
        try
        {
            var output = shell.Output;
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var buttons = shell.GetLogicalDescendants().OfType<Button>().ToList();
            var end = buttons.Single(button => button.Content is string text && text.EndsWith("Конец"));
            var wrap = buttons.OfType<ToggleButton>().Single();
            Click(window, wrap);
            shell.SetAppearance(16, false, null);
            Assert.True(output.WordWrap);
            Assert.Equal(16, input.FontSize);
            Assert.Equal(16, output.FontSize);
            shell.FocusInput();
            Send(window, input, "1..200");
            await HeadlessTests.WaitForAsync(() => output.Text.Contains("\n200") && output.Text.EndsWith("> ")
                && output.VerticalOffset > 0 && shell.IsFollowingOutput);
            window.UpdateLayout();
            Assert.Contains(output.TextArea.TextView.VisualLines, line => output.Document.GetText(line.FirstDocumentLine) == "198");
            var preview = shell.GetLogicalDescendants().OfType<TextBlock>().Single(b => b.Name == "ShellCommandPreview");
            Assert.Equal("1..200", preview.Text);
            Assert.True(preview.IsEffectivelyVisible && preview.Bounds.Width > 0);
            output.ScrollToHome();
            await HeadlessTests.WaitForAsync(() => output.VerticalOffset == 0);
            Send(window, input, "Write-Output ('new' + 'line')");
            await HeadlessTests.WaitForAsync(() => output.Text.Contains("newline") && output.Text.EndsWith("> "));
            window.UpdateLayout();
            Assert.Equal(0, output.VerticalOffset);
            output.Select(0, 2);
            Click(window, end);
            Assert.Equal(0, output.SelectionLength);
            await HeadlessTests.WaitForAsync(() => shell.IsFollowingOutput);
            window.UpdateLayout();
            Assert.Contains(output.TextArea.TextView.VisualLines, line => output.Document.GetText(line.FirstDocumentLine) == "newline");
            output.Select(output.Document.TextLength - 2, 2);
            var selected = output.SelectedText;
            var offset = output.VerticalOffset;
            shell.FocusInput();
            Send(window, input, "Write-Output ('more' + 'output')");
            await HeadlessTests.WaitForAsync(() => output.Text.Contains("moreoutput"));
            window.UpdateLayout();
            Assert.Equal(selected, output.SelectedText);
            Assert.Equal(offset, output.VerticalOffset);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TrimmingOutputKeepsVisibleText(bool select) => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell, Width = 650, Height = 340 };
        window.Show();
        try
        {
            var output = shell.Output;
            var view = output.TextArea.TextView;
            var scroll = Assert.Single(output.GetVisualDescendants().OfType<ScrollViewer>());
            var append = typeof(ShellTab).GetMethod("Append", Private)!;
            static string Rows(int start, int count) =>
                string.Concat(Enumerable.Range(start, count).Select(i => $"{i:D6} abcdefghijklmnopq\n"));

            await HeadlessTests.WaitForAsync(() => output.Text.EndsWith("> "));
            output.Document.Text = Rows(1, 10_000);
            window.UpdateLayout();
            scroll.Offset = new Vector(0, view.GetVisualTopByDocumentLine(4495) + 2);
            if (select) output.Select(output.Document.GetLineByNumber(4500).Offset, 6);
            window.UpdateLayout();
            string FirstRow() => output.Document.GetText(view.VisualLines[0].FirstDocumentLine);
            var before = FirstRow();
            Assert.StartsWith("004495", before);
            append.Invoke(shell, [Rows(10_001, 100)]);
            window.UpdateLayout();
            Assert.StartsWith("000101", output.Text);
            Assert.Equal(before, FirstRow());
            if (select) Assert.Equal("004500", output.SelectedText);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task EchoAtTheOutputLimitKeepsTheVisibleWrappedRow() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), [], wordWrap: true);
        var window = new Window { Content = shell, Width = 650, Height = 340 };
        window.Show();
        try
        {
            var output = shell.Output;
            var view = output.TextArea.TextView;
            var scroll = Assert.Single(output.GetVisualDescendants().OfType<ScrollViewer>());
            var appendCommand = typeof(ShellTab).GetMethod("AppendCommand", Private)!;
            await HeadlessTests.WaitForAsync(() => output.Text.EndsWith("> "));
            var first = string.Concat(Enumerable.Range(1, 1000).Select(i => $"{i:D5}"));
            output.Document.Text = first + "\n" + string.Concat(Enumerable.Repeat(new string('x', 48) + "\n", 4999))
                + new string('x', 48);
            Assert.Equal(250_000, output.Document.TextLength);
            window.UpdateLayout();
            scroll.Offset = new Vector(0, view.DefaultLineHeight * 20 + 2);
            window.UpdateLayout();
            var before = FirstVisibleText();
            Assert.Contains(before, first);
            appendCommand.Invoke(shell, [new string('y', 500) + "\r\n"]);
            window.UpdateLayout();
            Assert.Equal(before, FirstVisibleText());

            string FirstVisibleText()
            {
                var start = view.GetPositionFloor(new Point(0, view.VerticalOffset))!.Value;
                return output.Document.GetText(output.Document.GetOffset(start.Location), 20);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TrimmingPartOfAWrappedLineKeepsTheVisibleRow() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), [], wordWrap: true);
        var window = new Window { Content = shell, Width = 650, Height = 340 };
        window.Show();
        try
        {
            var output = shell.Output;
            var view = output.TextArea.TextView;
            var scroll = Assert.Single(output.GetVisualDescendants().OfType<ScrollViewer>());
            var append = typeof(ShellTab).GetMethod("Append", Private)!;
            await HeadlessTests.WaitForAsync(() => output.Text.EndsWith("> "));
            var first = string.Concat(Enumerable.Range(1, 1000).Select(i => $"{i:D5}"));
            output.Document.Text = first + "\n" + string.Concat(Enumerable.Repeat(new string('x', 48) + "\n", 4999));
            window.UpdateLayout();
            scroll.Offset = new Vector(0, view.DefaultLineHeight * 20 + 2);
            window.UpdateLayout();

            string FirstVisibleText()
            {
                var start = view.GetPositionFloor(new Point(0, view.VerticalOffset))!.Value;
                return output.Document.GetText(output.Document.GetOffset(start.Location), 20);
            }
            var before = FirstVisibleText();
            Assert.Contains(before, first);
            for (var i = 0; i < 10; i++)
            {
                append.Invoke(shell, ["0123456789"]);
                window.UpdateLayout();
            }
            Assert.Equal(before, FirstVisibleText());
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("ShellHistoryClose", "echo draft")]
    [InlineData("ShellHistoryInsert", "echo saved")]
    [InlineData("ShellHistoryRun", "echo draft")]
    public Task HistoryClickIgnoresHeldEnter(string action, string expected) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var history = await storage.RecordShellCommandAsync(ShellKind.Cmd, "echo saved", CancellationToken.None);
        using var shell = new ShellTab(ShellKind.Cmd, profile, 14, storage, history);
        var window = new Window { Content = shell, Width = 850, Height = 350 };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            var open = HistoryControl<Button>(shell, "ShellHistory");
            input.Text = "echo draft";
            window.UpdateLayout();
            Click(window, open);
            window.UpdateLayout();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Click(window, HistoryControl<Button>(shell, action));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            await HeadlessTests.WaitForAsync(() => open.IsEnabled);
            Assert.Equal(expected, input.Text);
            Assert.True(input.IsFocused);
            Assert.DoesNotContain("echo draft", shell.Output.Text);
            if (action == "ShellHistoryRun") Assert.Contains("echo saved", shell.Output.Text);
            else Assert.DoesNotContain("echo saved", shell.Output.Text);
            Send(window, input, "echo next");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("echo next"));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PowerShellHistoryCannotReplayIntoPendingInputBeforeFirstPrompt(bool queued) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        var history = await storage.RecordShellCommandAsync(ShellKind.PowerShell, "Write-Output saved", CancellationToken.None);
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, storage, history);
        var window = new Window { Content = shell, Width = 850, Height = 350 };
        window.Show();
        try
        {
            var input = Assert.Single(shell.GetLogicalDescendants().OfType<TextBox>());
            var open = HistoryControl<Button>(shell, "ShellHistory");
            async Task<Button> OpenHistoryAsync()
            {
                await HeadlessTests.WaitForAsync(() => open.IsEnabled);
                open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return HistoryControl<Button>(shell, "ShellHistoryRun");
            }

            shell.FocusInput();
            // Open history in the same dispatcher turn, before PowerShell reports activity.
            const string command = "[Console]::Write('waiting'); Write-Output ('answer-' + [Console]::ReadLine())";
            if (queued) Send(window, input, "Start-Sleep -Milliseconds 200", RawInputModifiers.Control);
            Send(window, input, command, RawInputModifiers.Control);
            var run = await OpenHistoryAsync();
            Assert.False(run.IsEnabled);
            var enabledWhilePending = false;
            run.PropertyChanged += (_, e) =>
            {
                if (e.Property == Button.IsEnabledProperty && run.IsEnabled) enabledWhilePending = true;
            };
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("waiting"));
            Assert.False(enabledWhilePending);
            Assert.False(run.IsEnabled);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Send(window, input, "manual", RawInputModifiers.Control);
            run = await OpenHistoryAsync();
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("answer-manual") && run.IsEnabled);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Send(window, input, "");
            run = await OpenHistoryAsync();
            await HeadlessTests.WaitForAsync(() => run.IsEnabled);
            Assert.Equal(history, await storage.LoadShellHistoryAsync(ShellKind.PowerShell, CancellationToken.None));
        }
        finally { window.Close(); }
    });

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    [Fact]
    public Task PowerShellShowsElapsedTimeUntilInteractiveCommandReturns() => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, storage, []);
        var window = new Window { Content = shell, Width = 450, Height = 320 };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var progress = shell.GetLogicalDescendants().OfType<ProgressBar>().Single();
            var timer = shell.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "ShellElapsed");
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains('>'));
            Assert.False(progress.IsVisible);
            var top = shell.Output.Bounds.Top;
            shell.FocusInput();
            const string command = "[Console]::Write('PS fake> ')\n$answer = [Console]::ReadLine()";
            Send(window, input, command);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.EndsWith("fake> ", StringComparison.Ordinal)
                && timer.IsVisible && timer.Text is not (null or "" or "00:00"));
            window.UpdateLayout();
            Assert.True(progress.IsVisible && progress.IsIndeterminate);
            Assert.Equal(top, shell.Output.Bounds.Top);
            Assert.True(input.IsEnabled);
            Click(window, HistoryControl<Button>(shell, "ShellHistory"));
            Assert.False(HistoryControl<Button>(shell, "ShellHistoryRun").IsEnabled);
            Assert.True(HistoryControl<Button>(shell, "ShellHistoryCopy").IsEnabled);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Send(window, input, "private-reply", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => !progress.IsVisible);
            Assert.False(timer.IsVisible);
            Assert.DoesNotContain("private-reply", shell.Output.Text);
            var last = shell.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "ShellLastCommand");
            var viewer = Assert.IsType<ScrollViewer>(Assert.IsType<Flyout>(last.Flyout).Content);
            Assert.Equal(command, Assert.IsType<SelectableTextBlock>(viewer.Content).Text);
            Assert.Equal([command], await storage.LoadShellHistoryAsync(ShellKind.PowerShell, CancellationToken.None));
            Send(window, input, "Start-Sleep -Seconds 1\nthrow ('test-' + 'error')");
            await HeadlessTests.WaitForAsync(() => progress.IsVisible);
            await HeadlessTests.WaitForAsync(() => !progress.IsVisible && shell.Output.Text.Contains("test-error"));
            Assert.DoesNotContain('\u001b', shell.Output.Text);
            Send(window, input, "exit 0");
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.False(progress.IsVisible);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("$token = 'private-test-value'\nWrite-Error ('test-' + 'message')", "test-message")]
    [InlineData("& {\n  $token = 'private-test-value'\n  Write-Error ('test-' + 'message')\n}", "test-message")]
    [InlineData("$token = 'private-test-value'; Get-Item 'NoSuchDrive:\\x'", "NoSuchDrive")]
    [InlineData("$token = 'private-test-value'; if (", "IfStatementMissingCondition")]
    public Task PowerShellErrorsDoNotEchoPrivateInput(string command, string message) => HeadlessTests.RunAsync(async profile =>
    {
        var storage = StorageService.OpenForTesting(profile);
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, storage, []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            shell.FocusInput();
            Send(window, input, command, RawInputModifiers.Control);
            Send(window, input, "exit 0", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.Contains(message, shell.Output.Text);
            Assert.Empty(await storage.LoadShellHistoryAsync(ShellKind.PowerShell, CancellationToken.None));
            Assert.False(shell.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "ShellLastCommand").IsVisible);
            Assert.DoesNotContain("private-test-value", shell.Output.Text);
            Assert.DoesNotContain("rustTextActivity", shell.Output.Text);
            Assert.DoesNotContain("CLIXML", shell.Output.Text);
            Assert.DoesNotContain('\u001b', shell.Output.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PowerShellKeepsActivitySignalsAfterClearingVariables() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var progress = shell.GetLogicalDescendants().OfType<ProgressBar>().Single();
            shell.FocusInput();
            Send(window, input, "Remove-Variable * -ErrorAction SilentlyContinue", RawInputModifiers.Control);
            Send(window, input, "$null = [Console]::ReadLine(); Write-Output ('probe-' + 'done')", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => progress.IsVisible);
            Send(window, input, "continue", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => shell.Output.Text.Contains("probe-done") && !progress.IsVisible);
            Assert.DoesNotContain("rustTextActivity", shell.Output.Text);
            Assert.True(input.IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PowerShellPreservesNativeStderrUnderStopPreference() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            shell.FocusInput();
            Send(window, input, """
                $ErrorActionPreference = 'Stop'
                & cmd.exe /D /C 'echo native-warning 1>&2 & echo native-output'
                Write-Host ('after-' + 'native')
                """, RawInputModifiers.Control);
            Send(window, input, "exit 0", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => !input.IsEnabled);
            Assert.Contains("native-warning", shell.Output.Text);
            Assert.Contains("native-output", shell.Output.Text);
            Assert.Contains("after-native", shell.Output.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PowerShellKeepsActivitySignalsInUtf8WhenOutputEncodingChanges() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var progress = shell.GetLogicalDescendants().OfType<ProgressBar>().Single();
            shell.FocusInput();
            Send(window, input, "[Console]::OutputEncoding = [Text.Encoding]::Unicode; $null = [Console]::ReadLine()");
            await HeadlessTests.WaitForAsync(() => progress.IsVisible);
            Send(window, input, "done", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => !progress.IsVisible);
            Assert.True(input.IsEnabled);

            Send(window, input, """
                $codePage = [Console]::OutputEncoding.CodePage
                $null = [Console]::ReadLine()
                [Console]::OutputEncoding = $OutputEncoding
                [Console]::Write("codepage=$codePage")
                """);
            await HeadlessTests.WaitForAsync(() => progress.IsVisible);
            Send(window, input, "done", RawInputModifiers.Control);
            await HeadlessTests.WaitForAsync(() => !progress.IsVisible && shell.Output.Text.Contains("codepage=1200"));
            Assert.DoesNotContain('\u001b', shell.Output.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task PowerShellStopsActivityOnTabCloseDuringSilentCommand() => HeadlessTests.RunAsync(async profile =>
    {
        using var shell = new ShellTab(ShellKind.PowerShell, profile, 14, StorageService.OpenForTesting(profile), []);
        var window = new Window { Content = shell };
        window.Show();
        try
        {
            var input = shell.GetLogicalDescendants().OfType<TextBox>().Single();
            var progress = shell.GetLogicalDescendants().OfType<ProgressBar>().Single();
            shell.FocusInput();
            Send(window, input, "Start-Sleep -Seconds 30");
            await HeadlessTests.WaitForAsync(() => progress.IsVisible);
            shell.Dispose();
            Assert.False(progress.IsVisible);
            Assert.False(progress.IsIndeterminate);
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
                var preview = shell.GetLogicalDescendants().OfType<TextBlock>().Single(b => b.Name == "ShellCommandPreview");
                Assert.Equal("echo first>order.txt", preview.Text);
                Send(window, input, "echo second>>order.txt & exit 0");
                Assert.Equal("echo second>>order.txt & exit 0", preview.Text);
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
