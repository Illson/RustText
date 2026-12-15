using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using AvaloniaEdit;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ExternalEncodingRefreshTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task AutoRefreshShowsTheDecodingErrorInTheCurrentLanguage()
    {
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "external-nul.txt");
        await File.WriteAllTextAsync(path, "invalid\0text");
        var original = Ui.Language;
        try
        {
            Ui.Initialize("ru");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => DocumentFiles.ReadAsync(path));
            Assert.Equal("Файл содержит нулевые символы.", error.Message);

            Ui.Initialize("en");
            var status = MainWindow.FormatAutoRefreshError(error);
            Assert.Equal("Could not refresh the file. The file contains null characters.", status);
            Ui.Initialize("ru");
            Assert.Equal("Не удалось обновить файл. Файл содержит нулевые символы.", Ui.TranslateLabel(status));
        }
        finally { Ui.Initialize(original); }
    }

    [Fact]
    public Task AutoRefreshRevalidatesWhenExplicitEncodingChangesToAutomatic() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "encoding-mode.txt");
        await File.WriteAllBytesAsync(path, [0xC6]); // "Ж" in Windows-1251; invalid UTF-8.
        var window = await OpenEditorWindowAsync(path, TextEncodingKind.Windows1251);
        try
        {
            var tab = Property(window, "ActiveTab")!;
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(tab, "Editor"));
            var stamp = Assert.IsType<FileStamp>(Property(tab, "Stamp"));
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Private)!;
            refresh.Invoke(window, [tab, false]);
            tab.GetType().GetProperty("AutoDetectEncoding")!.SetValue(tab, true);
            refresh.Invoke(window, [tab, true]);

            await HeadlessTests.WaitForAsync(() => Property(tab, "DiskStatus") is string status
                && status.Contains("не соответствует Utf8", StringComparison.Ordinal));
            Assert.Same(editor, Property(tab, "Editor"));
            Assert.Equal("Ж", editor.Text);
            Assert.Equal(stamp, Property(tab, "Stamp"));
        }
        finally
        {
            await CloseWindowAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SavedStampDoesNotBypassValidationOfNulBytes(bool restoreDraft) => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "saved-nul.txt");
        await File.WriteAllTextAsync(path, "initial");
        var window = await OpenEditorWindowAsync(path, null);
        try
        {
            var tab = Property(window, "ActiveTab")!;
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Private)!;
            refresh.Invoke(window, [tab, false]);
            var editor = Assert.IsAssignableFrom<TextEditor>(Property(tab, "Editor"));
            editor.Text = "saved\0text";
            await InvokeTask(window, "SaveAsync", false);
            var stamp = Assert.IsType<FileStamp>(Property(tab, "Stamp"));
            Assert.Equal("saved\0text", await File.ReadAllTextAsync(path));
            if (restoreDraft)
            {
                editor.Text = "local draft";
                await CloseWindowAsync(window);
                window = await OpenEditorWindowAsync(null, null);
                tab = Property(window, "ActiveTab")!;
                editor = Assert.IsAssignableFrom<TextEditor>(Property(tab, "Editor"));
            }

            Assert.Equal(stamp, Property(tab, "Stamp"));
            refresh.Invoke(window, [tab, true]);
            await HeadlessTests.WaitForAsync(() => Property(tab, "DiskStatus") is string status
                && status.Contains("нулевые символы", StringComparison.Ordinal));
            Assert.Same(editor, Property(tab, "Editor"));
            Assert.Equal(restoreDraft ? "local draft" : "saved\0text", editor.Text);
        }
        finally
        {
            await CloseWindowAsync(window);
        }
    });

    [Fact]
    public Task AutoDetectedEditorRefreshesToUtf16AndSavesTheNewBom() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "external-auto-encoding.txt");
        await File.WriteAllTextAsync(path, "initial text", new UTF8Encoding(false));
        var window = await OpenEditorWindowAsync(path, null);
        try
        {
            var tab = Property(window, "ActiveTab")!;
            await File.WriteAllTextAsync(path, "новый текст", Encoding.Unicode);

            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor editor
                && editor.Text == "новый текст"
                && Equals(Property(tab, "Encoding"), TextEncodingKind.Utf16LittleEndian));

            var editor = (TextEditor)Property(tab, "Editor")!;
            editor.Document.Insert(editor.Document.TextLength, "!");
            await InvokeTask(window, "SaveAsync", false);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal([0xFF, 0xFE], bytes[..2]);
            Assert.Equal("новый текст!", Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
        }
        finally
        {
            await CloseWindowAsync(window);
        }
    });

    [Fact]
    public Task AutoRefreshKeepsDirtyTextWhenJoiningAnEditorInTheNewEncoding() => HeadlessTests.RunAsync(async profile =>
    {
        var workspace = await new WorkspaceCatalogStore(profile).CreateAsync("Second editor");
        var path = Path.Combine(profile, "encoding-change.txt");
        await File.WriteAllTextAsync(path, "original");
        var first = await OpenEditorWindowAsync(path, null);
        MainWindow? second = null;
        try
        {
            var tab = Property(first, "ActiveTab")!;
            var refresh = typeof(MainWindow).GetMethod("SetTabAutoRefresh", Private)!;
            refresh.Invoke(first, [tab, false]);
            ((TextEditor)Property(tab, "Editor")!).Text = "unsaved edits";
            await File.WriteAllTextAsync(path, "новый файл", Encoding.Unicode);

            await InvokeTask(first, "OpenWorkspaceWindowAsync", workspace.Id);
            second = Assert.IsType<MainWindow>(typeof(MainWindow).GetMethod("FindOtherWindow", Private)!.Invoke(first, null));
            await HeadlessTests.WaitForAsync(() => (bool)Field(second, "_restoreFinished"));
            await second.ReceivePathsAsync([path], activate: false);
            var newEditor = (TextEditor)Property(Property(second, "ActiveTab")!, "Editor")!;
            refresh.Invoke(first, [tab, true]);

            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor editor
                && ReferenceEquals(editor.Document, newEditor.Document));
            var tabs = ((System.Collections.IDictionary)Field(first, "_tabs")).Values.Cast<object>();
            var draft = Assert.Single(tabs, item => Property(item, "Path") is null);
            Assert.Equal("unsaved edits", ((TextEditor)Property(draft, "Editor")!).Text);
            Assert.Equal("новый файл", newEditor.Text);
        }
        finally
        {
            if (second is not null) await CloseWindowAsync(second);
            await CloseWindowAsync(first);
        }
    });

    [Fact]
    public Task RestoredAutoDetectedEditorTracksANewBomEncoding() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "auto-encoding.txt");
        await File.WriteAllTextAsync(path, "initial text", new UTF8Encoding(false));
        var firstWindow = await OpenEditorWindowAsync(path, null);
        await CloseWindowAsync(firstWindow);

        await File.WriteAllTextAsync(path, "новый текст", Encoding.Unicode);
        var restoredWindow = await OpenEditorWindowAsync(null, null);
        try
        {
            var tab = Property(restoredWindow, "ActiveTab")!;
            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor editor
                && editor.Text == "новый текст"
                && Equals(Property(tab, "Encoding"), TextEncodingKind.Utf16LittleEndian));

            Assert.Equal("новый текст", ((TextEditor)Property(tab, "Editor")!).Text);
        }
        finally
        {
            await CloseWindowAsync(restoredWindow);
        }
    });

    [Fact]
    public Task RestoredWindows1251ChoiceRemainsExplicitForExternalChanges() => HeadlessTests.RunAsync(async profile =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var windows1251 = Encoding.GetEncoding(1251);
        var path = Path.Combine(profile, "explicit-encoding.txt");
        await File.WriteAllBytesAsync(path, windows1251.GetBytes("исходный текст"));
        var firstWindow = await OpenEditorWindowAsync(path, TextEncodingKind.Windows1251);
        await CloseWindowAsync(firstWindow);

        var restoredWindow = await OpenEditorWindowAsync(null, null);
        try
        {
            var tab = Property(restoredWindow, "ActiveTab")!;
            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor editor
                && editor.Text == "исходный текст");
            await File.WriteAllBytesAsync(path, windows1251.GetBytes("новый текст"));
            await HeadlessTests.WaitForAsync(() => ((TextEditor)Property(tab, "Editor")!).Text == "новый текст");

            var editor = (TextEditor)Property(tab, "Editor")!;
            editor.Document.Insert(editor.Document.TextLength, "!");
            await InvokeTask(restoredWindow, "SaveAsync", false);
            Assert.Equal(windows1251.GetBytes("новый текст!"), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            await CloseWindowAsync(restoredWindow);
        }
    });

    [Fact]
    public Task ExplicitLogEncodingSurvivesReloadAndReturnToEditor() => HeadlessTests.RunAsync(async profile =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var windows1251 = Encoding.GetEncoding(1251);
        var path = Path.Combine(profile, "explicit-log-encoding.log");
        await File.WriteAllTextAsync(path, "initial text", new UTF8Encoding(false));
        var window = await OpenEditorWindowAsync(path, null);
        try
        {
            var tab = Property(window, "ActiveTab")!;
            await InvokeTask(window, "ToggleLogModeAsync", tab);
            var initialLog = Assert.IsType<RustText.Demo.Logs.LogView>(Property(tab, "Log"));
            await initialLog.InitialPageLoad;
            initialLog.SetAutoRefresh(false);

            await File.WriteAllBytesAsync(path, windows1251.GetBytes("новый текст"));
            await InvokeTask(window, "ReloadAsync", tab, TextEncodingKind.Windows1251);
            var reloadedLog = Assert.IsType<RustText.Demo.Logs.LogView>(Property(tab, "Log"));
            await reloadedLog.InitialPageLoad;
            Assert.Equal(TextEncodingKind.Windows1251, Property(tab, "Encoding"));

            await InvokeTask(window, "ToggleLogModeAsync", tab);
            await HeadlessTests.WaitForAsync(() => Property(tab, "Editor") is TextEditor editor
                && editor.Text == "новый текст");

            var editor = (TextEditor)Property(tab, "Editor")!;
            editor.Document.Insert(editor.Document.TextLength, "!");
            await InvokeTask(window, "SaveAsync", false);
            Assert.Equal(windows1251.GetBytes("новый текст!"), await File.ReadAllBytesAsync(path));
        }
        finally
        {
            await CloseWindowAsync(window);
        }
    });

    private static async Task<MainWindow> OpenEditorWindowAsync(string? path, TextEncodingKind? encoding)
    {
        var window = new MainWindow();
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished"));
        if (path is not null)
        {
            await InvokeTask(window, "OpenPathAsync", path, false, encoding);
        }
        else
        {
            await HeadlessTests.WaitForAsync(() => Property(window, "ActiveTab") is { } tab
                && Property(tab, "Editor") is TextEditor);
        }
        return window;
    }

    private static async Task CloseWindowAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_closed"));
    }

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, Private)!.GetValue(owner)!;

    private static object? Property(object owner, string name) =>
        owner.GetType().GetProperty(name, Private | BindingFlags.Public)!.GetValue(owner);

    private static async Task InvokeTask(object owner, string name, params object?[] arguments)
    {
        var task = (Task)(owner.GetType().GetMethod(name, Private | BindingFlags.Public)!
            .Invoke(owner, arguments) ?? throw new InvalidOperationException($"{name} returned null."));
        await task;
    }
}
