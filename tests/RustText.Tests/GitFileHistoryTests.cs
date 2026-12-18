using System.Diagnostics;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

public sealed class GitFileHistoryTests
{
    [Fact]
    public async Task HistoryFollowsTheExactFileAcrossRename()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "sample[1].txt");
        try
        {
            await Git("init", "--quiet");
            await File.WriteAllTextAsync(Path.Combine(directory.Path, "old.txt"), "file history contents");
            await File.WriteAllTextAsync(Path.Combine(directory.Path, "sample1.txt"), "unrelated contents");
            await Git("add", "--", ".");
            await Git("commit", "-m", "original file");
            await Git("mv", "old.txt", "sample[1].txt");
            await Git("commit", "-m", "rename file");

            var history = await GitFileHistory.ReadAsync(path, CancellationToken.None);
            Assert.Contains("original file", history);
            Assert.Contains("rename file", history);
            Assert.Contains("file history contents", history);
            Assert.DoesNotContain("unrelated contents", history);
        }
        finally
        {
            // Git marks loose objects read-only on Windows.
            var objects = Path.Combine(directory.Path, ".git", "objects");
            if (Directory.Exists(objects))
            {
                foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
        }

        async Task Git(params string[] args)
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory.Path, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-c", "user.name=RustText Tests", "-c", "user.email=tests@example.invalid",
                    "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(directory.Path, "empty-hooks") }
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await stderr + await stdout);
        }
    }
}
