using System.Diagnostics;

namespace RustText.Demo;

// Diagnostic only. Calls are omitted entirely unless RustTextStartupAudit=true.
internal static class StartupAudit
{
    [Conditional("RUSTTEXT_STARTUP_AUDIT")]
    internal static void Mark(string phase, long value = 0)
    {
#if RUSTTEXT_STARTUP_AUDIT
        if (Environment.GetEnvironmentVariable("RUSTTEXT_STARTUP_AUDIT") != "1") return;
        Console.WriteLine(FormattableString.Invariant($"startup-audit\t{phase}\t{Stopwatch.GetTimestamp()}\t{Environment.ProcessId}\t{Environment.CurrentManagedThreadId}\t{value}"));
#endif
    }

    [Conditional("RUSTTEXT_STARTUP_AUDIT")]
    internal static void Detail(string name, string? value)
    {
#if RUSTTEXT_STARTUP_AUDIT
        if (Environment.GetEnvironmentVariable("RUSTTEXT_STARTUP_AUDIT") != "1") return;
        var safe = (value ?? "unavailable").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        Console.WriteLine($"startup-detail\t{name}\t{safe}");
#endif
    }
}
