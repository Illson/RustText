using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Headless;
using RustText.Demo.Platform;

[assembly: SupportedOSPlatform("windows")]
if (args is not [var profile]) throw new ArgumentException("MinimapRenderer <new profile directory>");
Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", Path.GetFullPath(profile));
Console.Error.WriteLine("probe-start native-bootstrap");
NativePayloadBootstrap.EnsureLoaded();
Console.Error.WriteLine("probe-start headless-session");
var session = HeadlessUnitTestSession.StartNew(typeof(RendererProbeApp));
Console.Error.WriteLine("probe-start dispatch");
try { await session.Dispatch(() => { MinimapRendererExperiments.Run(); return true; }, CancellationToken.None); }
finally { await Task.Run(session.Dispose); }

public sealed class RendererProbeApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RustText.Demo.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
