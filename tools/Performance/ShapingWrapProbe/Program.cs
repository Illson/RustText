using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using RustText.Demo.Platform;

if (args is not [var profile]) throw new ArgumentException("Usage: ShapingWrapProbe <new temporary profile>");
Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", Path.GetFullPath(profile));
NativePayloadBootstrap.EnsureLoaded();
Console.WriteLine($"runtime\t{RuntimeInformation.FrameworkDescription}\t{RuntimeInformation.ProcessArchitecture}\tDynamicCode={RuntimeFeature.IsDynamicCodeSupported}");
var session = HeadlessUnitTestSession.StartNew(typeof(ShapingProbeApp));
try { await session.Dispatch(() => { ShapingWrapExperiments.Run(); return true; }, CancellationToken.None); }
finally { await Task.Run(session.Dispose); }

public sealed class ShapingProbeApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RustText.Demo.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
