using System.Reflection;
using Avalonia.Controls;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class UpdatePreferenceTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task StartupAutomaticallyEnablesLegacyUpdateChecks() => HeadlessTests.RunAsync(async profile =>
    {
        if (!OperatingSystem.IsWindows()) return;

        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings { AutoCheckUpdates = false });
        var window = new MainWindow();
        window.Show();

        try
        {
            await HeadlessTests.WaitForAsync(() =>
            {
                var settings = (UserSettings)Property(window, "Settings")!;
                return settings.AutoCheckUpdates && settings.AutoCheckUpdatesChoiceMade;
            });
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);

            Assert.Empty(window.OwnedWindows);
            var persisted = await storage.LoadSettingsAsync();
            Assert.True(persisted.AutoCheckUpdates);
            Assert.True(persisted.AutoCheckUpdatesChoiceMade);
            Assert.True(MainWindow.ShouldRunAutomaticUpdateCheck(persisted.AutoCheckUpdates,
                isWindows: true, profileOverride: null));

            AssertAutomaticTimerCanBeScheduled(window, expected: true);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    [Fact]
    public Task BackgroundUpdateFailureExplainsTheProblemWithoutOpeningDialogsOrLeakingDetails() =>
        HeadlessTests.RunAsync(async _ =>
        {
            var release = new RustText.Demo.Platform.UpdateRelease("2.8.28", "v2.8.28",
                new Uri("https://github.com/Illson/RustText/releases/tag/v2.8.28"),
                new Uri("https://github.com/Illson/RustText/releases/download/v2.8.28/RustText.NET-win-x64.zip"),
                null, 123, new string('A', 64));
            Exception failure = new HttpRequestException("private URL", null, System.Net.HttpStatusCode.Forbidden);
            var window = new MainWindow([]) { StageUpdate = (_, _, _) => throw failure };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
                var details = window.FindControl<Button>("UpdateNoticeDetails")!;
                void Present() => typeof(MainWindow).GetMethod("PresentUpdate", Private)!.Invoke(window, [release]);
                Task Install() => (Task)typeof(MainWindow).GetMethod("HandleUpdateAsync", Private)!.Invoke(window, [release, true])!;
                Present();
                await Install();
                var hint = Assert.IsType<string>(ToolTip.GetTip(details));
                Assert.Contains("HTTP 403", hint);
                Assert.DoesNotContain("private URL", hint);
                Assert.Empty(window.OwnedWindows);
                Present();
                Assert.DoesNotContain("HTTP 403", Assert.IsType<string>(ToolTip.GetTip(details)));
                failure = new UnauthorizedAccessException("private path");
                await Assert.ThrowsAsync<UnauthorizedAccessException>(Install);
                hint = Assert.IsType<string>(ToolTip.GetTip(details));
                Assert.Contains("0x80070005", hint);
                Assert.DoesNotContain("private path", hint);
                Assert.True(window.IsEnabled && details.IsEnabled);
                Assert.Empty(window.OwnedWindows);
                var dialog = new Window();
                try
                {
                    dialog.Show(window);
                    await Install();
                    Assert.Contains(Ui.Text("Завершите операции во всех окнах и сохраните или отмените правки страницы перед обновлением."),
                        Assert.IsType<string>(ToolTip.GetTip(details)));
                }
                finally { dialog.Close(); }
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => !window.IsVisible);
            }
        });

    [Fact]
    public Task StartupPreservesConfirmedOptOut() => HeadlessTests.RunAsync(async profile =>
    {
        if (!OperatingSystem.IsWindows()) return;

        var storage = StorageService.OpenForTesting(profile);
        await storage.SaveSettingsAsync(new UserSettings
        {
            AutoCheckUpdates = false,
            AutoCheckUpdatesChoiceMade = true
        });
        var window = new MainWindow();
        window.Show();

        try
        {
            await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);

            Assert.Empty(window.OwnedWindows);
            var settings = (UserSettings)Property(window, "Settings")!;
            Assert.False(settings.AutoCheckUpdates);
            Assert.True(settings.AutoCheckUpdatesChoiceMade);

            var persisted = await storage.LoadSettingsAsync();
            Assert.False(persisted.AutoCheckUpdates);
            Assert.True(persisted.AutoCheckUpdatesChoiceMade);
            AssertAutomaticTimerCanBeScheduled(window, expected: false);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
            window.Close();
            await HeadlessTests.WaitForAsync(() => !window.IsVisible);
        }
    });

    private static void AssertAutomaticTimerCanBeScheduled(MainWindow window, bool expected)
    {
        const string profileOverride = "RUSTTEXT_PROFILE_DIR";
        var previous = Environment.GetEnvironmentVariable(profileOverride);
        Environment.SetEnvironmentVariable(profileOverride, null);
        try
        {
            typeof(MainWindow).GetMethod("SynchronizeAutomaticUpdateTimer", Private)!
                .Invoke(window, [false, false]);
            var workspace = Field(window, "_workspace")!;
            Assert.Equal(expected, Field(workspace, "AutomaticUpdateTimer") is not null);
            Assert.False((bool)Field(workspace, "AutomaticUpdateStartupCheckAttempted")!);
        }
        finally
        {
            Environment.SetEnvironmentVariable(profileOverride, previous);
        }
    }

    private static object? Field(object target, string name) =>
        target.GetType().GetField(name, Private | BindingFlags.Public)!.GetValue(target);

    private static object? Property(object target, string name) =>
        target.GetType().GetProperty(name, Private | BindingFlags.Public)!.GetValue(target);
}
