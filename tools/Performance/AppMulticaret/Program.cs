using System.Runtime.Versioning;
using System.Globalization;
using System.Reflection.PortableExecutable;
using Avalonia;
using Avalonia.Headless;
using RustText.Demo.Platform;

[assembly: SupportedOSPlatform("windows")]

if (args is not [var profile, var countText, var repetitionsText] || !Path.IsPathFullyQualified(profile)
    || !int.TryParse(countText, out var count) || count is < 1 or > 10000
    || !int.TryParse(repetitionsText, out var repetitions) || repetitions is < 1 or > 20)
    throw new ArgumentException("AppMulticaret <absolute new profile directory> <carets 1..10000> <repetitions 1..20>");
Directory.CreateDirectory(profile);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
Environment.SetEnvironmentVariable("RUSTTEXT_PROFILE_DIR", profile);
NativePayloadBootstrap.EnsureLoaded();
using (var stream = File.OpenRead(Environment.ProcessPath!))
using (var pe = new PEReader(stream))
    Console.WriteLine($"binary\t{pe.PEHeaders.CoffHeader.Machine}\tCLR={pe.PEHeaders.CorHeader is not null}");
var session = HeadlessUnitTestSession.StartNew(typeof(AppMulticaretBuilder));
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    await session.Dispatch(() =>
    {
        AppMulticaretExperiments.Run(count, repetitions);
        return true;
    }, timeout.Token);
}
finally { await Task.Run(session.Dispose); }

public sealed class AppMulticaretBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RustText.Demo.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
