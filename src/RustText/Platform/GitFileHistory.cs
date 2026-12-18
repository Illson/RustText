using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RustText.Demo.Platform;

internal static class GitFileHistory
{
    private const int MaximumOutputCharacters = 256 * 1024;

    internal static async Task<string> ReadAsync(string path, CancellationToken token)
    {
        var file = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(file) ?? throw new IOException(Ui.Text("У файла нет каталога."));
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        var executable = paths.Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, name))
            .FirstOrDefault(File.Exists);
        if (executable is null) throw new IOException(Ui.Text("Git не найден в PATH."));

        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList =
            {
                "--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false", "log", "--follow", "-50",
                "--no-ext-diff", "--no-textconv", "--no-notes", "--no-show-signature", "--color=never", "--patch",
                "--format=%h  %as  %an%n%s", "--", Path.GetFileName(file)
            }
        };
        foreach (var key in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException(Ui.Text("Не удалось запустить Git."));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output = ReadAsync(process.StandardOutput, MaximumOutputCharacters, deadline.Token);
            var errors = ReadAsync(process.StandardError, 4096, deadline.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException(Ui.Format($"Git не смог прочитать историю файла. {(await errors).Text.Trim()}"));

            var (text, truncated) = await output.ConfigureAwait(false);
            return truncated ? text + "\n\n" + Ui.Text("Достигнут предел предварительного просмотра.") : text;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException(Ui.Text("Истекло время ожидания истории Git."));
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            var remaining = limit - output.Length;
            output.Append(buffer, 0, Math.Min(count, remaining));
            truncated |= count > remaining;
        }
        return (output.ToString(), truncated);
    }
}
