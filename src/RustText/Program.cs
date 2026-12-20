using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using RustText.Demo.Editor;
using RustText.Demo.Platform;

namespace RustText.Demo;

internal static class Program
{
    private static long _measurementStart;
    private static int _firstFrame;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [CmdInputHost.Argument, var page] && uint.TryParse(page, out var codePage))
            return CmdInputHost.Run(codePage);

        if (ElevatedShellCommand.TryRunWorker(args) is { } elevatedExit)
        {
            return elevatedExit;
        }

        if (ElevatedDocumentSave.TryRunWorker(args) is { } saveExit) return saveExit;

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
            return RegisterFileAssociations(FileAssociations.RegisterCurrentUser);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        SingleInstanceCoordinator? coordinator;
        StorageService storage;
        try
        {
            storage = StorageService.OpenDefault();
            coordinator = SingleInstanceCoordinator.StartAsync(storage.RootDirectory,
                new LaunchRequest(Environment.CurrentDirectory, args),
                App.ForwardAsync).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException
            or ArgumentException or InvalidOperationException)
        {
            Ui.Initialize(null);
            Console.Error.WriteLine(Ui.TranslateLabel(error.Message));
            return 1;
        }

        if (coordinator is null)
        {
            return 0;
        }

        try
        {
            using var startup = StartupDocument.Start(args);
            var settings = InitializeLanguage(storage);
            try
            {
                NativePayloadBootstrap.EnsureLoaded();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException
                or System.ComponentModel.Win32Exception or DllNotFoundException or BadImageFormatException
                or System.Security.SecurityException or CryptographicException)
            {
                Console.Error.WriteLine(Ui.Format($"Не удалось подготовить графические библиотеки RustText. {error.Message}"));
                return 1;
            }

            FileAssociations.TryRegisterOnStartup(Environment.ProcessPath, Environment.GetEnvironmentVariable("RUSTTEXT_PROFILE_DIR"));
            return AppBuilder.Configure(() => new App { Startup = startup, StartupSettings = settings })
                .UsePlatformDetect()
                .StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static UserSettings? InitializeLanguage(StorageService? storage = null)
    {
        UserSettings? settings = null;
        try
        {
            settings = (storage?.LoadSettingsAsync() ?? StorageService.LoadDefaultSettingsAsync()).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Fall back to the system language. Session restore reports the error in the window.
        }
        Ui.Initialize(settings?.Language);
        return settings;
    }

    internal static int RegisterFileAssociations(Action<string> register)
    {
        try
        {
            InitializeLanguage();
            register(Environment.ProcessPath ?? throw new IOException(Ui.Text("Путь программы недоступен.")));
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException
            or System.ComponentModel.Win32Exception or ArgumentException or System.Security.SecurityException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static void MarkFirstLogFrame()
    {
        if (_measurementStart != 0 && Interlocked.Exchange(ref _firstFrame, 1) == 0)
        {
            Console.WriteLine($"RUSTTEXT first_log_frame_ms={(long)Stopwatch.GetElapsedTime(_measurementStart).TotalMilliseconds}");
        }
    }
}
