using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal static class Program
{
    private static long _measurementStart;
    private static int _firstFrame;

    [STAThread]
    public static int Main(string[] args)
    {
        StartupAudit.Mark("managed-entry");
        if (args is [CmdInputHost.Argument, var page] && uint.TryParse(page, out var codePage))
            return CmdInputHost.Run(codePage);

        if (ElevatedShellCommand.TryRunWorker(args) is { } elevatedExit)
        {
            return elevatedExit;
        }

        if (ConsoleCapture.TryRunWorker(args) is { } consoleExit)
        {
            return consoleExit;
        }

        if (Environment.GetEnvironmentVariable("RUSTTEXT_MEASURE") is not null)
        {
            _measurementStart = Stopwatch.GetTimestamp();
        }

        if (UpdateService.TryHandleApplyArguments(args) is { } updateExit)
        {
            return updateExit;
        }

        if (args is ["--register-file-associations"])
        {
            try
            {
                FileAssociations.RegisterCurrentUser(Environment.ProcessPath ?? throw new IOException("Путь программы недоступен."));
                return 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                or System.ComponentModel.Win32Exception or ArgumentException or System.Security.SecurityException)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        SingleInstanceCoordinator? coordinator;
        try
        {
            StartupAudit.Mark("profile-start");
            var storage = StorageService.OpenDefault();
            StartupAudit.Mark("profile-ready");
            coordinator = SingleInstanceCoordinator.StartAsync(storage.RootDirectory,
                new LaunchRequest(Environment.CurrentDirectory, args),
                App.ForwardAsync).GetAwaiter().GetResult();
            StartupAudit.Mark("single-instance-ready");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException
            or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        if (coordinator is null)
        {
            return 0;
        }

        try
        {
            try
            {
                StartupAudit.Mark("native-payload-start");
                NativePayloadBootstrap.EnsureLoaded();
                StartupAudit.Mark("native-payload-ready");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                or System.ComponentModel.Win32Exception or DllNotFoundException or BadImageFormatException
                or System.Security.SecurityException or CryptographicException)
            {
                Console.Error.WriteLine($"Не удалось подготовить графические библиотеки RustText. {error.Message}");
                return 1;
            }

            FileAssociations.TryRegisterOnStartup(Environment.ProcessPath, Environment.GetEnvironmentVariable("RUSTTEXT_PROFILE_DIR"));
            StartupAudit.Mark("avalonia-start");
            return AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal static void MarkFirstLogFrame()
    {
        StartupAudit.Mark("first-log-animation-callback");
        if (_measurementStart != 0 && Interlocked.Exchange(ref _firstFrame, 1) == 0)
        {
            Console.WriteLine($"RUSTTEXT first_log_frame_ms={(long)Stopwatch.GetElapsedTime(_measurementStart).TotalMilliseconds}");
        }
    }
}
