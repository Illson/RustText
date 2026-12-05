using System.Runtime.InteropServices;

namespace RustText.Demo.Platform;

internal static partial class WindowsMotionSettings
{
    private const uint GetClientAreaAnimation = 0x1042;
    private const uint GetCaretTimeout = 0x2022;

    public static bool AnimationsEnabled => !OperatingSystem.IsWindows()
        || SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) == 0 || enabled != 0;

    public static double CaretTimeout => OperatingSystem.IsWindows()
        && SystemParametersInfo(GetCaretTimeout, 0, out var timeout, 0) != 0 && timeout > 0
        ? timeout : double.PositiveInfinity;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static partial int SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
}
