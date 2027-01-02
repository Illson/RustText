using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData("success")]
    [InlineData("writeFailure")]
    [InlineData("closeWhileQueued")]
    public Task TransferKeepsOneEditableFileDraftAcrossRestarts(string firstAttempt) => HeadlessTests.RunAsync(async profile =>
    {
        const string draft = "правка до переноса";
        const string latest = draft + " + после переноса";
        var path = Path.Combine(profile, "edited.txt");
        var neighbor = Path.Combine(profile, "neighbor.txt");
        var original = "исходный\r\n"u8.ToArray();
        var other = "сосед\n"u8.ToArray();
        await File.WriteAllBytesAsync(path, original);
        await File.WriteAllBytesAsync(neighbor, other);
        var target = await new WorkspaceCatalogStore(profile).CreateAsync("Target");
        var window = await StartAsync(neighbor);
        try
        {
            await CallAsync(window, "OpenPathAsync", path, false, null);
            var tab = Tab(window);
            Assert.Equal(path, Read<string>(tab, "Path"));
            Read<TextEditor>(tab, "Editor").Text = draft;
            await CallAsync(window, "SaveSessionAsync");
            await TransferCheckAsync(false, draft);

            // Закрытие в очереди отменяет перенос до записи, но сохраняет исходный сеанс.
            var workspace = Field(window, "_workspace")!;
            var gate = Read<SemaphoreSlim>(workspace, "WorkspaceSwitchGate");
            using (var blocked = firstAttempt == "writeFailure"
                ? File.Open(Path.Combine(TransferDestination().RootDirectory, "session", "session.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null)
            {
                await gate.WaitAsync();
                Task move;
                try
                {
                    move = CallAsync(window, "MoveTabToWorkspaceAsync", tab, target.Id);
                    Assert.False(move.IsCompleted);
                    if (firstAttempt == "closeWhileQueued") window.Close();
                }
                finally { gate.Release(); }
                if (blocked is not null) await Assert.ThrowsAsync<IOException>(() => move);
                else await move;
            }

            var moved = firstAttempt == "success";
            if (firstAttempt == "closeWhileQueued") await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            else
            {
                if (moved) Assert.Equal(neighbor, Read<string>(Tab(window), "Path"));
                else Assert.Same(tab, TransferAssertDraft(draft));
                await TransferCheckAsync(moved, draft);
                await CloseAsync(window);
            }
            await TransferCheckAsync(moved, draft);
            window = await StartAsync();
            if (!moved)
            {
                var recovered = TransferAssertDraft(draft);
                await CallAsync(window, "MoveTabToWorkspaceAsync", recovered, target.Id);
            }
            Assert.Equal(neighbor, Read<string>(Tab(window), "Path"));
            await TransferCheckAsync(true, draft);

            await CallAsync(window, "SwitchWorkspaceAsync", target.Id);
            var received = TransferAssertDraft(draft);
            Read<TextEditor>(received, "Editor").Text = latest;
            await CallAsync(window, "SaveSessionAsync");
            await TransferCheckAsync(true, latest);
            await CallAsync(window, "SaveSessionAsync");
            await TransferCheckAsync(true, latest);
            await CloseAsync(window);
            window = await StartAsync();
            TransferAssertDraft(latest);
            await TransferCheckAsync(true, latest);
        }
        finally { if (window.IsVisible) await CloseAsync(window); }

        StorageService TransferDestination() => StorageService.OpenWorkspace(profile, target.Id, WorkspaceCatalogStore.PrimaryWindowId);

        object TransferAssertDraft(string expected)
        {
            var active = Tab(window);
            Assert.Equal(path, Read<string>(active, "Path"));
            var editor = Read<TextEditor>(active, "Editor");
            Assert.True(editor.IsEnabled);
            Assert.True(Read<bool>(active, "Dirty"));
            Assert.Equal(expected, editor.Text);
            return active;
        }

        async Task TransferCheckAsync(bool moved, string expected)
        {
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal(other, await File.ReadAllBytesAsync(neighbor));
            var source = StorageService.OpenDefault();
            var destination = TransferDestination();
            var before = Assert.IsType<SessionState>(await source.LoadSessionAsync());
            var after = await destination.LoadSessionAsync() ?? new SessionState([]);
            Assert.Single(before.Tabs, item => item.Path == neighbor);
            var saved = Assert.Single((moved ? after : before).Tabs, item => item.Path == path);
            Assert.Single(before.Tabs.Concat(before.ClosedTabs ?? []).Concat(after.Tabs).Concat(after.ClosedTabs ?? []),
                item => item.Path == path);
            Assert.Equal(expected, await (moved ? destination : source).LoadDraftAsync(saved));
        }
    });
}
