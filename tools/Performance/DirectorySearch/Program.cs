using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using RustText.Demo;
using RustText.Demo.Editor;

if (args is ["--verify", var verifyDirectory, var verifyRg]) await Verify(verifyDirectory, verifyRg);
else if (args is ["--make-corpus", var corpusDirectory, var count]) MakeCorpus(corpusDirectory, int.Parse(count, CultureInfo.InvariantCulture));
else if (args is ["--make-large", var largeDirectory]) MakeLargeCorpus(largeDirectory);
else if (args is ["--measure", var root, var measureRg, var variant, var pattern, var regex])
    await Measure(root, measureRg, variant, pattern, bool.Parse(regex), false);
else if (args is ["--cancel", var cancelRoot, var cancelRg, var cancelVariant])
    await Measure(cancelRoot, cancelRg, cancelVariant, "needle", false, true);
else throw new ArgumentException("--verify new-directory rg | --make-corpus new-directory count | --make-large new-directory | --measure root rg pipeline|rg pattern regex | --cancel root rg pipeline|rg");

static async Task Measure(string root, string measureRg, string variant, string pattern, bool regex, bool cancelRun)
{
    using var resources = new Resources();
    var options = new DirectoryContract(root, measureRg, new(pattern, regex, true, false), ProcessHook: resources.Child);
    using var cancellation = new CancellationTokenSource();
    long canceledAt = 0;
    await using var timer = new Timer(_ =>
    {
        Volatile.Write(ref canceledAt, Stopwatch.GetTimestamp());
        cancellation.Cancel();
    });
    using var process = Process.GetCurrentProcess();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var allocated = GC.GetTotalAllocatedBytes(true); var cpu = process.TotalProcessorTime; var first = -1.0;
    var start = Stopwatch.GetTimestamp();
    void Publish(IReadOnlyList<DirectoryHit> batch, string? invalidated)
    {
        if (batch.Count > 0 && first < 0)
        { first = Stopwatch.GetElapsedTime(start).TotalMilliseconds; if (cancelRun) timer.Change(20, Timeout.Infinite); }
    }
    var result = variant == "pipeline" ? await DirectoryPipeline.SearchAsync(options, cancellation.Token, publishBatch: Publish)
        : await RipgrepReference.SearchAsync(options, cancellation.Token, publish: Publish);
    var completedAt = Stopwatch.GetTimestamp();
    var requestedAt = Volatile.Read(ref canceledAt);
    var ms = Stopwatch.GetElapsedTime(start, completedAt).TotalMilliseconds;
    var bytes = GC.GetTotalAllocatedBytes(true) - allocated; process.Refresh();
    var counters = resources.Finish();
    Console.WriteLine(FormattableString.Invariant($"directory-result\t{variant}\t{first:F6}\t{ms:F6}\t{bytes}\t{process.PrivateMemorySize64}\t{process.PeakWorkingSet64}\t{(process.TotalProcessorTime - cpu).TotalMilliseconds:F6}\t{result.Matches}\t{result.Sum}\t{result.Xor}\t{result.Files}\t{result.Bytes}\t{result.MaximumPaths}\t{result.MaximumResults}\t{result.Hits.Length}\t{result.Partial}\t{result.Errors}"));
    Console.WriteLine("resources\t" + JsonSerializer.Serialize(counters, ResourceJsonContext.Default.Snapshot));
    if (cancelRun)
    {
        if (!result.Canceled || requestedAt == 0 || requestedAt > completedAt)
            throw new InvalidOperationException("cancel case completed before cancellation");
        var cancelMs = Stopwatch.GetElapsedTime(requestedAt, completedAt).TotalMilliseconds;
        Console.WriteLine(FormattableString.Invariant($"cancellation\t{cancelMs:F6}\t{result.Canceled}"));
    }
    else if (result.Partial || result.Canceled) throw new InvalidOperationException(string.Join(';', result.Messages));
}

static async Task Verify(string directory, string rg)
{
    directory = Path.GetFullPath(directory);
    if (Directory.Exists(directory)) throw new IOException("Use a new fixture directory");
    Directory.CreateDirectory(directory);
    var checks = 0;
    void Write(string path, string text) { path = Path.Combine(directory, path); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text, new UTF8Encoding(false)); }
    try
    {
        Write(".gitignore", "*.skip\n!keep.skip\nbuild/\n!build/keep.txt\n/root-only.txt\nsub/*.tmp\n!prefer.txt\n\\#escaped.txt\n\\!escaped.txt\n");
        Write(".ignore", "prefer.txt\n");
        foreach (var name in new[] { "keep.txt", "keep.skip", "drop.skip", "root-only.txt", "prefer.txt", "#escaped.txt", "!escaped.txt", "build/keep.txt", "sub/a.tmp", "sub/deep/b.tmp", "sub/root-only.txt", "sub/nested.skip", ".hidden.txt", ".secret/file.txt" }) Write(name, "needle42\nКириллица🙂 needle43\n");
        Write("sub/.gitignore", "!nested.skip\n");
        File.WriteAllBytes(Path.Combine(directory, "utf8-bom.txt"), DocumentFiles.Encode("🙂 needle44\r\n", TextEncodingKind.Utf8Bom, LineEndingKind.CrLf));
        File.WriteAllBytes(Path.Combine(directory, "utf16le.txt"), DocumentFiles.Encode("🙂 needle45\r\n", TextEncodingKind.Utf16LittleEndian, LineEndingKind.CrLf));
        File.WriteAllBytes(Path.Combine(directory, "utf16be.txt"), DocumentFiles.Encode("🙂 needle46\n", TextEncodingKind.Utf16BigEndian, LineEndingKind.Lf));
        File.WriteAllBytes(Path.Combine(directory, "binary.bin"), [0, 110, 101, 101, 100, 108, 101]);
        Write("late-binary.bin", "needle42\n" + new string('x', 16384) + "\0needle43\n");
        Write("mixed.txt", "needle47\rneedle48\r\nneedle49\n");
        foreach (var hidden in new[] { false, true })
        foreach (var regex in new[] { false, true })
        {
            var options = new DirectoryContract(directory, rg, new(regex ? "needle[0-9]{2}" : "needle", regex, true, false), Hidden: hidden, RetainedResults: 1000);
            var actual = await DirectoryPipeline.SearchAsync(options);
            var reference = await RipgrepReference.SearchAsync(options, canonicalizeMixedEndings: true);
            Equal(actual, reference, "ignore/encoding/canonical ranges");
            Require(actual.Hits.All(h => DirectoryPipeline.Revalidate(directory, h)), "revalidation");
            Require(actual.Hits.Any(h => h.Path == "utf16le.txt") && actual.Hits.Any(h => h.Path == "utf16be.txt"), "UTF16 mistaken for binary");
            Require(actual.Hits.All(h => h.Path != "binary.bin" && h.Path != "build/keep.txt" && h.Path != "prefer.txt"), "ignored/binary result");
            var expectedPaths = new[] { "keep.txt", "keep.skip", "sub/deep/b.tmp", "sub/root-only.txt", "sub/nested.skip", "utf8-bom.txt", "utf16le.txt", "utf16be.txt", "mixed.txt" }
                .Concat(hidden ? [".hidden.txt", ".secret/file.txt"] : []).Order(StringComparer.Ordinal);
            Require(actual.Hits.Select(h => h.Path).Distinct().Order(StringComparer.Ordinal).SequenceEqual(expectedPaths), "independent ignore expectation");
            Require(actual.MaximumPaths <= options.QueueCapacity && actual.MaximumResults <= options.QueueCapacity, "queue cap");
            checks += 6;
        }
        var globs = new DirectoryContract(directory, rg, new("needle", false, true, false), Globs: ["*.txt", "!utf16*"], Hidden: true);
        Equal(await DirectoryPipeline.SearchAsync(globs), await RipgrepReference.SearchAsync(globs, canonicalizeMixedEndings: true), "user globs"); checks++;
        var withSeparator = directory + Path.DirectorySeparatorChar;
        var originalRoot = await DirectoryPipeline.SearchAsync(globs);
        Equal(await DirectoryPipeline.SearchAsync(globs with { Root = withSeparator }), originalRoot, "trailing root separator"); checks++;
        var driveRoot = Path.GetPathRoot(directory)!;
        var hitAtDriveRoot = originalRoot.Hits.First() with
        {
            Path = Path.GetRelativePath(driveRoot, Path.Combine(directory, originalRoot.Hits.First().Path))
        };
        Require(DirectoryPipeline.Revalidate(driveRoot, hitAtDriveRoot), "drive-root containment"); checks++;
        var subdirectory = Path.Combine(directory, "sub");
        var outsideSubdirectory = originalRoot.Hits.First(hit => hit.Path == "keep.txt") with { Path = "../keep.txt" };
        Require(!DirectoryPipeline.Revalidate(subdirectory, outsideSubdirectory), "path must stay inside root"); checks++;
        var cpDirectory = Path.Combine(directory, "cp-only"); Directory.CreateDirectory(cpDirectory);
        File.WriteAllBytes(Path.Combine(cpDirectory, "file.txt"), DocumentFiles.Encode("Кириллица needle50\n", TextEncodingKind.Windows1251, LineEndingKind.Lf));
        var cp = new DirectoryContract(cpDirectory, rg, new("needle", false, true, false), TextEncodingKind.Windows1251);
        Equal(await DirectoryPipeline.SearchAsync(cp), await RipgrepReference.SearchAsync(cp, canonicalizeMixedEndings: true), "CP1251 override"); checks++;
        var strict = await DirectoryPipeline.SearchAsync(cp with { EncodingOverride = null });
        Require(strict.Partial && strict.Errors > 0 && strict.Matches == 0, "invalid UTF8 implicit fallback"); checks++;
        // This deliberately invalid UTF8 file must not contaminate later error-attribution fixtures.
        File.Delete(Path.Combine(cpDirectory, "file.txt")); Directory.Delete(cpDirectory);
        var clean = await DirectoryPipeline.SearchAsync(globs);
        Require(!clean.Partial && clean.Errors == 0, "baseline before error fixtures"); checks++;
        var lockPath = Path.Combine(directory, "locked.txt"); Write("locked.txt", "needle51\n");
        using (var locked = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var partial = await DirectoryPipeline.SearchAsync(globs);
            Require(partial.Partial && partial.Errors == 1 && partial.Matches > 0
                && partial.Messages.Any(message => message.StartsWith("locked.txt:", StringComparison.Ordinal))
                && partial.Hits.All(hit => hit.Path != "locked.txt"), "sharing denial must name/exclude locked.txt"); checks++;
        }
        Write("acl-denied.txt", "needle51\n");
        var aclFile = new FileInfo(Path.Combine(directory, "acl-denied.txt"));
        var originalAcl = aclFile.GetAccessControl().GetSecurityDescriptorBinaryForm(); var restrictedAcl = aclFile.GetAccessControl();
        using (var identity = WindowsIdentity.GetCurrent())
        {
            restrictedAcl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny));
            try
            {
                aclFile.SetAccessControl(restrictedAcl);
                var denied = await DirectoryPipeline.SearchAsync(globs);
                Require(denied.Partial && denied.Errors == 1 && denied.Hits.All(h => h.Path != "acl-denied.txt")
                    && denied.Messages.Any(message => message.StartsWith("acl-denied.txt:", StringComparison.Ordinal)), "ACL denial must name/exclude acl-denied.txt");
                Console.WriteLine("acl\tverified-denied-file"); checks++;
            }
            finally
            {
                var restoredAcl = new FileSecurity();
                restoredAcl.SetSecurityDescriptorBinaryForm(originalAcl, AccessControlSections.Access);
                aclFile.SetAccessControl(restoredAcl);
            }
        }
        var afterAcl = await DirectoryPipeline.SearchAsync(globs);
        Require(!afterAcl.Partial && afterAcl.Errors == 0 && afterAcl.Hits.Any(hit => hit.Path == "acl-denied.txt"), "ACL restoration baseline"); checks++;
        Write("vanish.txt", "needle52\n"); var deleted = 0;
        var deletion = await DirectoryPipeline.SearchAsync(globs with { Hook = (path, phase) => { if (path == "vanish.txt" && phase == "before-open" && Interlocked.Exchange(ref deleted, 1) == 0) File.Delete(Path.Combine(directory, path)); } });
        Console.WriteLine($"deletion-observation\tdeleted={deleted}\tpartial={deletion.Partial}\terrors={deletion.Errors}\tmessages={string.Join(';', deletion.Messages)}\thits={deletion.Hits.Count(hit => hit.Path == "vanish.txt")}");
        Require(deleted == 1 && deletion.Partial && deletion.Errors == 1 && deletion.Matches > 0
            && deletion.Messages.Any(message => message.StartsWith("vanish.txt:", StringComparison.Ordinal))
            && deletion.Hits.All(hit => hit.Path != "vanish.txt"), "delete race must name/exclude vanish.txt"); checks++;
        Write("rotate.txt", "needle53\n"); var rotated = 0; var rotatedPaths = new List<string>();
        var rotation = await DirectoryPipeline.SearchAsync(globs with { Hook = (path, phase) =>
        {
            if (path != "rotate.txt" || phase != "opened" || Interlocked.Exchange(ref rotated, 1) != 0) return;
            var full = Path.Combine(directory, path); var modified = File.GetLastWriteTimeUtc(full);
            File.Move(full, Path.Combine(directory, ".held-rotate.old")); File.WriteAllText(full, "changed!\n", new UTF8Encoding(false)); File.SetLastWriteTimeUtc(full, modified);
        } }, publishBatch: (_, path) => { if (path is not null) rotatedPaths.Add(path); });
        Require(rotation.Partial && rotation.Errors == 1 && rotation.Messages.Contains("changed: rotate.txt")
            && rotatedPaths.Contains("rotate.txt") && rotation.Hits.All(h => h.Path != "rotate.txt"), "rotation retract"); checks++;
        Write("append.txt", "needle54\n"); var appended = 0; var appendedPaths = new List<string>();
        var append = await DirectoryPipeline.SearchAsync(globs with { Hook = (path, phase) =>
        {
            if (path == "append.txt" && phase == "opened" && Interlocked.Exchange(ref appended, 1) == 0) File.AppendAllText(Path.Combine(directory, path), "needle55\n");
        } }, publishBatch: (_, path) => { if (path is not null) appendedPaths.Add(path); });
        Require(append.Partial && append.Errors == 1 && append.Messages.Contains("changed: append.txt")
            && appendedPaths.Contains("append.txt") && append.Hits.All(h => h.Path != "append.txt"), "append retract"); checks++;
        Write("truncate.txt", "needle56\n"); var truncated = 0;
        var truncate = await DirectoryPipeline.SearchAsync(globs with { Hook = (path, phase) =>
        {
            if (path == "truncate.txt" && phase == "opened" && Interlocked.Exchange(ref truncated, 1) == 0) File.WriteAllText(Path.Combine(directory, path), "");
        } });
        Require(truncated == 1 && truncate.Partial && truncate.Errors == 1 && truncate.Hits.All(h => h.Path != "truncate.txt")
            && truncate.Messages.Any(message => message.StartsWith("truncate.txt:", StringComparison.Ordinal)), "truncate must name/exclude truncate.txt"); checks++;
        var stable = (await DirectoryPipeline.SearchAsync(globs)).Hits.First();
        File.WriteAllText(Path.Combine(directory, stable.Path), "new bytes\n");
        Require(!DirectoryPipeline.Revalidate(directory, stable), "stale selected range"); checks++;
        Write("dense.txt", string.Concat(Enumerable.Repeat("needle ", 6000)) + "\n");
        var maximumBatch = 0;
        var bounded = await DirectoryPipeline.SearchAsync(globs with { QueueCapacity = 1, Workers = 1, RetainedResults = 3 }, publishBatch: (batch, _) => maximumBatch = Math.Max(maximumBatch, batch.Count));
        Require(bounded.Partial && bounded.MaximumPaths <= 1 && bounded.MaximumResults <= 1 && bounded.Hits.Length <= 3 && maximumBatch <= 32, "bounded dense result"); checks++;
        Write("oversized.txt", new string('x', 1024 * 1024 + 1) + "needle\nneedle\n");
        var oversized = await DirectoryPipeline.SearchAsync(globs with { RetainedResults = 10000 });
        Require(oversized.Partial && oversized.LongLines == 1 && oversized.Hits.Any(h => h.Path == "oversized.txt" && h.Line == 2), "oversized line skip/resume"); checks++;
        using (var cancel = new CancellationTokenSource())
        {
            cancel.CancelAfter(30);
            var canceled = await DirectoryPipeline.SearchAsync(globs with { QueueCapacity = 1, Workers = 1 }, cancel.Token, (batch, _) => Thread.Sleep(5));
            Require(canceled.Canceled, "cancellation was not observed");
            checks++;
        }
        var junction = Path.Combine(directory, "cycle");
        var junctionInfo = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        junctionInfo.Arguments = $"/d /c mklink /J \"{junction}\" \"{directory}\"";
        using (var create = Process.Start(junctionInfo)!)
        {
            await create.WaitForExitAsync();
            if (create.ExitCode == 0)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var noFollow = await DirectoryPipeline.SearchAsync(globs, timeout.Token);
                    Require(!noFollow.Canceled && noFollow.Hits.All(h => !h.Path.StartsWith("cycle/", StringComparison.Ordinal)), "junction followed"); checks++;
                    Console.WriteLine("junction\tverified-no-follow");
                }
                finally { Directory.Delete(junction); }
            }
            else Console.WriteLine("junction\tunavailable\t" + (await create.StandardError.ReadToEndAsync()).Trim());
        }
        Console.WriteLine($"verified\tdirectory={checks}\tignore/glob/encoding/ranges/partial/rotation/cancel/bounds");
    }
    finally
    {
        var resolved = Path.GetFullPath(directory);
        if (resolved != directory || (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0) throw new IOException("cleanup root changed");
        ValidateCleanup(resolved);
        Directory.Delete(resolved, recursive: true);
    }
}
static void Equal(DirectoryOutcome actual, DirectoryOutcome expected, string label)
{
    static string Key(DirectoryHit hit) => $"{hit.Path}|{hit.Line}|{hit.Start}|{hit.Length}";
    var first = actual.Hits.Select(Key).Order(StringComparer.Ordinal).ToArray(); var second = expected.Hits.Select(Key).Order(StringComparer.Ordinal).ToArray();
    Require(!actual.Partial && !expected.Partial && actual.Matches == expected.Matches && first.SequenceEqual(second), label + ": " + string.Join(',', first.Except(second)) + " vs " + string.Join(',', second.Except(first)));
}
static void MakeCorpus(string root, int count)
{
    root = Path.GetFullPath(root); if (Directory.Exists(root)) throw new IOException("New corpus directory required"); Directory.CreateDirectory(root);
    if (count is < 1 or > 100000) throw new ArgumentOutOfRangeException(nameof(count));
    for (var i = 0; i < count; i++)
    {
        var directory = Path.Combine(root, $"d{i / 1000:D3}"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, $"file{i:D6}.txt"), $"prefix needle{i:D6} alpha\n", new UTF8Encoding(false));
    }
    Console.WriteLine($"corpus\t{count}\t{root}");
}
static void MakeLargeCorpus(string root)
{
    root = Path.GetFullPath(root); if (Directory.Exists(root)) throw new IOException("New corpus directory required"); Directory.CreateDirectory(root);
    var row = Encoding.UTF8.GetBytes(new string('x', 1023) + "\n");
    foreach (var mib in new[] { 1, 8, 40 })
    {
        using var file = File.Create(Path.Combine(root, $"large{mib:D2}.txt"));
        for (var i = 0; i < mib * 1024; i++) file.Write(row);
        file.Write("needle123456\n"u8);
    }
    Console.WriteLine($"large-corpus\t{root}");
}
static void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }
static void ValidateCleanup(string root)
{
    foreach (var entry in Directory.EnumerateFileSystemEntries(root))
    {
        var attributes = File.GetAttributes(entry);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("cleanup reparse point");
        if ((attributes & FileAttributes.Directory) != 0) ValidateCleanup(entry);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Resources.Snapshot))]
internal partial class ResourceJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
