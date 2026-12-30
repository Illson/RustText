using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

// Keep the probes portable to the pre-fix test project. No hooks in the application.
[Collection(HeadlessCollection.Name)]
public sealed partial class EditorTransitions
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task<MainWindow> StartAsync(params string[] paths)
    {
        Ui.Initialize("ru");
        var window = new MainWindow(paths);
        window.Show();
        await HeadlessTests.WaitForAsync(() => (bool)Field(window, "_restoreFinished")!);
        return window;
    }

    private static async Task CloseAsync(MainWindow window)
    {
        window.Close();
        await HeadlessTests.WaitForAsync(() => !window.IsVisible);
    }

    private static object? Field(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static object Tab(MainWindow window) => typeof(MainWindow).GetProperty("ActiveTab", Private)!.GetValue(window)!;
    private static T Read<T>(object target, string name) => (T)target.GetType().GetProperty(name)!.GetValue(target)!;
    private static object? Invoke(MainWindow window, string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args);
    private static Task CallAsync(MainWindow window, string name, params object?[] args) => (Task)Invoke(window, name, args)!;

    private static void Press(MainWindow window, Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.Control)
    {
        window.KeyPress(key, modifiers, physical, null);
        window.KeyRelease(key, modifiers, physical, null);
    }
}
