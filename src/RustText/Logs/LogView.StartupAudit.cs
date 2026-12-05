#if RUSTTEXT_STARTUP_AUDIT
using Avalonia.Controls;

namespace RustText.Demo.Logs;

internal sealed partial class LogView
{
    internal bool AuditFirstPageReady()
    {
        if (_busy || _page is not { Rows.Count: > 0 } || !_logText.IsVisible || _logText.Bounds.Width <= 0) return false;
        if (!(_logText.Text ?? "").Contains("BEGIN_SENTINEL", StringComparison.Ordinal))
            throw new InvalidOperationException("first visible page does not contain the fixture sentinel");
        _logText.SelectionStart = 0;
        _logText.SelectionEnd = Math.Min(14, (_logText.Text ?? "").Length);
        if (_logText.SelectionEnd == _logText.SelectionStart) throw new InvalidOperationException("selection command failed");
        StartupAudit.Mark("log-selection-probe-accepted", _logText.SelectionEnd);
        return true;
    }

    internal void AuditRestoreSelection() => _logText.SelectionEnd = 0;
}
#endif
