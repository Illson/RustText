using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RustText.Demo;
using RustText.Demo.Platform;
using Xunit;

namespace RustText.Tests;

public sealed class UpdaterTests
{
    [Fact]
    public async Task AutomaticUpdateChecksDefaultOnButHonorExplicitOptOutAndProfileOverride()
    {
        using var directory = new TempDirectory();
        var storage = StorageService.OpenForTesting(directory.Path);

        var newProfile = await storage.LoadSettingsAsync();
        Assert.True(newProfile.AutoCheckUpdates);
        Assert.True(newProfile.UseUpdateMirror);
        Assert.False(newProfile.AutoCheckUpdatesChoiceMade);
        Assert.True(MainWindow.ShouldRunAutomaticUpdateCheck(newProfile.AutoCheckUpdates, isWindows: true, profileOverride: null));
        Assert.False(MainWindow.ShouldRunAutomaticUpdateCheck(newProfile.AutoCheckUpdates, isWindows: false, profileOverride: null));
        Assert.False(MainWindow.ShouldRunAutomaticUpdateCheck(newProfile.AutoCheckUpdates, isWindows: true, profileOverride: "C:\\isolated"));

        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"untitled_tab_limit\":19}");
        var legacy = await storage.LoadSettingsAsync();
        Assert.True(legacy.AutoCheckUpdates);
        Assert.True(legacy.UseUpdateMirror);
        Assert.False(legacy.AutoCheckUpdatesChoiceMade);
        Assert.Equal(19, legacy.UntitledTabLimit);

        await File.WriteAllTextAsync(Path.Combine(storage.RootDirectory, "settings.json"), "{\"auto_check_updates\":false}");
        var ambiguousLegacyOptOut = await storage.LoadSettingsAsync();
        Assert.False(ambiguousLegacyOptOut.AutoCheckUpdates);
        Assert.False(ambiguousLegacyOptOut.AutoCheckUpdatesChoiceMade);
        Assert.False(MainWindow.ShouldRunAutomaticUpdateCheck(ambiguousLegacyOptOut.AutoCheckUpdates, isWindows: true, profileOverride: null));

        await storage.SaveSettingsAsync(ambiguousLegacyOptOut with { AutoCheckUpdatesChoiceMade = true });
        var optedOut = await storage.LoadSettingsAsync();
        Assert.False(optedOut.AutoCheckUpdates);
        Assert.True(optedOut.AutoCheckUpdatesChoiceMade);
        Assert.False(MainWindow.ShouldRunAutomaticUpdateCheck(optedOut.AutoCheckUpdates, isWindows: true, profileOverride: null));

        await storage.SaveSettingsAsync(optedOut with { AutoCheckUpdates = true });
        var optedIn = await storage.LoadSettingsAsync();
        Assert.True(optedIn.AutoCheckUpdates);
        Assert.True(optedIn.AutoCheckUpdatesChoiceMade);
        Assert.True(MainWindow.ShouldRunAutomaticUpdateCheck(optedIn.AutoCheckUpdates, isWindows: true, profileOverride: null));
    }

    [Fact]
    public void AutomaticUpdateCheckCadenceIsOneHour() =>
        Assert.Equal(TimeSpan.FromHours(1), MainWindow.AutomaticUpdateCheckInterval);

    [Theory]
    [InlineData(false, true, null, true)]
    [InlineData(false, true, "2.2.0", true)]
    [InlineData(false, true, "2.3.0", false)]
    [InlineData(false, false, null, false)]
    [InlineData(true, true, null, false)]
    public void BackgroundInstallationRequiresWindowsServerAndSkipsRolledBackRelease(
        bool manual, bool isWindowsServer, string? rolledBackVersion, bool expected) =>
        Assert.Equal(expected, MainWindow.ShouldInstallBackgroundUpdate(manual, isWindowsServer, "2.3.0", rolledBackVersion));

    [Fact]
    public void DismissedBackgroundReleaseStaysHiddenButNewerReleaseIsPresented()
    {
        var dismissed = Release("2.1.0");
        Assert.False(MainWindow.ShouldPresentBackgroundUpdate(dismissed, "2.1.0"));
        Assert.True(MainWindow.ShouldPresentBackgroundUpdate(dismissed, null));

        var newer = Release("2.2.0");
        Assert.True(MainWindow.ShouldPresentBackgroundUpdate(newer, "2.1.0"));
        Assert.False(MainWindow.ShouldPresentBackgroundUpdate(null, "2.1.0"));
    }

    private static UpdateRelease Release(string version) => new(
        version,
        $"v{version}",
        new Uri($"https://github.com/Illson/RustText/releases/tag/v{version}"),
        new Uri($"https://github.com/Illson/RustText/releases/download/v{version}/RustText.NET-win-x64.zip"),
        new Uri($"https://github.com/Illson/RustText/releases/download/v{version}/RustText.NET-win-x64.zip.sha256"),
        1,
        null,
        null);

    private const string ArchiveUrl = "https://github.com/Illson/RustText/releases/download/v1.2.3/RustText.NET-win-x64.zip";
    private const string ChecksumUrl = ArchiveUrl + ".sha256";
    private static readonly string[] LegacyFiles =
    [
        "rusttext.exe",
        "libSkiaSharp.dll",
        "libHarfBuzzSharp.dll",
        "av_libglesv2.dll"
    ];

    private static HttpClient ReleaseClient(string json) =>
        new(new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));

    [Theory]
    [InlineData("""{"draft":true,"prerelease":false}""")]
    [InlineData("""{"draft":false,"prerelease":true}""")]
    [InlineData("""
        {"draft":false,"prerelease":false,"tag_name":"v1.2.3","html_url":"https://github.com/Illson/RustText/releases/tag/v1.2.3",
         "assets":[{"name":"RustText-x64.zip","browser_download_url":"https://github.com/Illson/RustText/releases/download/v1.2.3/RustText-x64.zip","size":123}]}
        """)]
    public async Task VersionChecksIgnoreDraftsPrereleasesAndRustOnlyReleases(string json)
    {
        using var client = ReleaseClient(json);

        Assert.Equal(new UpdateCheckResult(null, null), await UpdateService.CheckVersionAsync("1.0.0", client));
        Assert.Null(await UpdateService.CheckLatestAsync("1.0.0", client));
    }

    [Fact]
    public async Task OlderVersionWithoutAssetsDoesNotIdentifyADotNetRelease()
    {
        using var client = ReleaseClient("""
            {"draft":false,"prerelease":false,"tag_name":"v1.2.3","html_url":"https://github.com/Illson/RustText/releases/tag/v1.2.3"}
            """);

        Assert.Null(await UpdateService.CheckLatestAsync("1.2.4", client));
        Assert.Equal(new UpdateCheckResult(null, null), await UpdateService.CheckVersionAsync("1.2.4", client));
    }

    [Theory]
    [InlineData("1.2.2", true)]
    [InlineData("1.2.3", false)]
    [InlineData("1.2.10", false)]
    public async Task CheckVersionReportsLatestBundleButOnlyOffersANewerVersion(string current, bool newer)
    {
        using var client = ReleaseClient($$"""
            {"draft":false,"prerelease":false,"tag_name":"v1.2.3","html_url":"https://github.com/Illson/RustText/releases/tag/v1.2.3",
             "body":"## Исправлено\n\n- Улучшено обновление.","assets":[
                {"name":"RustText.NET-win-x64.zip","browser_download_url":"{{ArchiveUrl}}","size":123},
                {"name":"RustText.NET-win-x64.zip.sha256","browser_download_url":"{{ChecksumUrl}}","size":64}]}
            """);

        var result = await UpdateService.CheckVersionAsync(current, client);

        Assert.Equal("1.2.3", result.LatestVersion);
        Assert.Equal(await UpdateService.CheckLatestAsync(current, client), result.AvailableUpdate);
        if (newer)
        {
            var release = Assert.IsType<UpdateRelease>(result.AvailableUpdate);
            Assert.Equal(result.LatestVersion, release.Version);
            Assert.Equal("## Исправлено\n\n- Улучшено обновление.", release.Notes);
        }
        else
        {
            Assert.Null(result.AvailableUpdate);
        }
    }

    [Fact]
    public async Task CheckVersionValidatesCurrentBundleEvenWhenNoUpdateIsOffered()
    {
        using var client = ReleaseClient($$"""
            {"draft":false,"prerelease":false,"tag_name":"v1.2.3","html_url":"https://github.com/Illson/RustText/releases/tag/v1.2.3",
             "assets":[{"name":"RustText.NET-win-x64.zip","browser_download_url":"{{ArchiveUrl}}","size":123}]}
            """);

        Assert.Null(await UpdateService.CheckLatestAsync("1.2.3", client));
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.CheckVersionAsync("1.2.3", client));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SingleArchiveRequiresAndVerifiesGitHubDigest(bool includeDigest, bool corruptDigest)
    {
        using var directory = new TempDirectory();
        var executable = Path.Combine(directory.Path, "rusttext.exe");
        var original = GetCurrentPeImage();
        await File.WriteAllBytesAsync(executable, original);
        var archive = CreateArchive(MutateUnusedPayloadByte(original), includeLegacyFiles: false);
        var digest = corruptDigest ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(archive));
        var digestProperty = includeDigest ? $",\"digest\":\"sha256:{digest}\"" : "";
        var payload = $$"""
            {"draft":false,"prerelease":false,"tag_name":"v1.2.3","html_url":"https://github.com/Illson/RustText/releases/tag/v1.2.3","assets":[{"name":"RustText.NET-win-x64.zip","browser_download_url":"{{ArchiveUrl}}","size":{{archive.Length}}{{digestProperty}}}]}
            """;
        using var client = new HttpClient(new FixtureHandler(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(uri.Host == "api.github.com" ? Encoding.UTF8.GetBytes(payload)
                : uri.AbsoluteUri == ArchiveUrl ? archive : throw new InvalidOperationException($"Unexpected request: {uri}"))
        }));

        if (!includeDigest)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.CheckLatestAsync("1.0.0", client));
            return;
        }

        var release = Assert.IsType<UpdateRelease>(await UpdateService.CheckLatestAsync("1.0.0", client));
        Assert.Null(release.ChecksumUri);
        if (corruptDigest)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.StageAsync(release, executable, client));
            Assert.Contains("GitHub release digest", error.Message);
            Assert.Single(Directory.GetFileSystemEntries(directory.Path));
        }
        else
        {
            await using var update = await UpdateService.StageAsync(release, executable, client);
            Assert.Equal(digest, update.ArchiveSha256);
        }
    }

    [Fact]
    public async Task GetReleaseHistoryIncludesStableRustAndDotNetReleasesAcrossPages()
    {
        var requestedPages = new List<int>();
        using var client = new HttpClient(new FixtureHandler(uri =>
        {
            var pageParameter = uri.Query.TrimStart('?').Split('&')
                .Single(part => part.StartsWith("page=", StringComparison.Ordinal));
            var page = int.Parse(pageParameter["page=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            requestedPages.Add(page);
            var json = page == 1
                ? """
                    [
                      {"draft":false,"prerelease":false,"tag_name":"v2.0.0","html_url":"https://github.com/Illson/RustText/releases/tag/v2.0.0","body":"Первый выпуск .NET."},
                      {"draft":false,"prerelease":false,"tag_name":"v1.0.0","html_url":"https://github.com/Illson/RustText/releases/tag/v1.0.0","body":"Первый выпуск Rust."},
                      {"draft":true,"prerelease":false,"tag_name":"v9.0.0","html_url":"https://github.com/Illson/RustText/releases/tag/v9.0.0","body":"Черновик."},
                      {"draft":false,"prerelease":true,"tag_name":"v8.0.0","html_url":"https://github.com/Illson/RustText/releases/tag/v8.0.0","body":"Предварительная версия."},
                      {"draft":false,"prerelease":false,"tag_name":"v3.0.0-rc.1","html_url":"https://github.com/Illson/RustText/releases/tag/v3.0.0-rc.1","body":"Не стабильная версия."},
                      {"draft":false,"prerelease":false,"tag_name":"nightly","html_url":"https://github.com/Illson/RustText/releases/tag/nightly","body":"Сборка разработки."}
                    ]
                    """
                : "[]";
            if (page == 1)
            {
                var ignoredReleases = string.Join(",", Enumerable.Repeat(
                    """{"draft":true,"prerelease":false,"tag_name":"v9.0.0","html_url":"https://github.com/Illson/RustText/releases/tag/v9.0.0","body":"Черновик."}""",
                    100 - 6));
                json = json.Insert(json.LastIndexOf(']'), "," + ignoredReleases);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json))
            };
        }));

        var history = await UpdateService.GetReleaseHistoryAsync(client);

        Assert.Equal(new[] { 1, 2 }, requestedPages);
        Assert.Collection(history,
            release =>
            {
                Assert.Equal("2.0.0", release.Version);
                Assert.Equal("Первый выпуск .NET.", release.Body);
                Assert.Equal("https://github.com/Illson/RustText/releases/tag/v2.0.0", release.PageUri.AbsoluteUri);
            },
            release =>
            {
                Assert.Equal("1.0.0", release.Version);
                Assert.Equal("Первый выпуск Rust.", release.Body);
            });
    }

    [Fact]
    public async Task GetReleaseHistoryRejectsReleasePageOutsideRustTextRepository()
    {
        const string json = """
            [{"draft":false,"prerelease":false,"tag_name":"v1.0.0","html_url":"https://example.com/releases/v1.0.0","body":"Notes"}]
            """;
        using var client = new HttpClient(new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json))
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateService.GetReleaseHistoryAsync(client));
    }

    [Fact]
    public void LegacyRustCleanupRemovesOnlyKnownFilesAndLeavesUnrelatedContents()
    {
        using var install = new TempDirectory();
        var stage = Path.Combine(install.Path, ".rusttext-update-test");
        Directory.CreateDirectory(stage);
        foreach (var name in new[] { "replacement.exe", ".rusttext-previous.exe", ".helper-ready", "rusttext-updater.exe" })
            File.WriteAllText(Path.Combine(stage, name), name);
        var unrelated = Path.Combine(stage, "user-data.bin");
        File.WriteAllText(unrelated, "keep");

        UpdateService.CleanupLegacyRustStagingDirectory(install.Path, stage);

        Assert.True(Directory.Exists(stage));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.Equal("user-data.bin", Path.GetFileName(Assert.Single(Directory.GetFiles(stage))));
    }

    [Fact]
    public void LegacyRustCleanupRemovesOwnedStageWhenItContainsOnlyKnownFiles()
    {
        using var install = new TempDirectory();
        var stage = Path.Combine(install.Path, ".rusttext-update-test");
        Directory.CreateDirectory(stage);
        foreach (var name in new[] { "replacement.exe", ".rusttext-previous.exe", ".helper-ready", "rusttext-updater.exe" })
            File.WriteAllText(Path.Combine(stage, name), name);

        UpdateService.CleanupLegacyRustStagingDirectory(install.Path, stage);

        Assert.False(Directory.Exists(stage));
    }

    [Fact]
    public void LegacyRustCleanupAcceptsExtendedWin32Paths()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var install = new TempDirectory();
        var normalStage = Path.Combine(install.Path, ".rusttext-update-test");
        Directory.CreateDirectory(normalStage);
        File.WriteAllText(Path.Combine(normalStage, "replacement.exe"), "temporary");
        var extendedInstall = @"\\?\" + Path.GetFullPath(install.Path);
        var extendedStage = @"\\?\" + Path.GetFullPath(normalStage);

        Assert.True(UpdateService.IsLegacyRustStagingDirectory(extendedInstall, extendedStage));
        UpdateService.CleanupLegacyRustStagingDirectory(extendedInstall, extendedStage);

        Assert.False(Directory.Exists(normalStage));
    }

    [Fact]
    public void LegacyRustCleanupRejectsOutsideAndUnexpectedDirectories()
    {
        using var install = new TempDirectory();
        using var outside = new TempDirectory();
        var outsideStage = Path.Combine(outside.Path, ".rusttext-update-outside");
        var unexpectedStage = Path.Combine(install.Path, "unrelated-update");
        Directory.CreateDirectory(outsideStage);
        Directory.CreateDirectory(unexpectedStage);
        var outsideFile = Path.Combine(outsideStage, "replacement.exe");
        var unexpectedFile = Path.Combine(unexpectedStage, "replacement.exe");
        File.WriteAllText(outsideFile, "keep");
        File.WriteAllText(unexpectedFile, "keep");

        UpdateService.CleanupLegacyRustStagingDirectory(install.Path, outsideStage);
        UpdateService.CleanupLegacyRustStagingDirectory(install.Path, unexpectedStage);
        Assert.False(UpdateService.IsLegacyRustStagingDirectory(install.Path, Path.GetFileName(unexpectedStage)));

        Assert.Equal("keep", File.ReadAllText(outsideFile));
        Assert.Equal("keep", File.ReadAllText(unexpectedFile));
    }

    [Fact]
    public void LegacyRustCleanupDoesNotFollowFileLinks()
    {
        using var install = new TempDirectory();
        using var destination = new TempDirectory();
        var stage = Path.Combine(install.Path, ".rusttext-update-test");
        Directory.CreateDirectory(stage);
        var destinationFile = Path.Combine(destination.Path, "preserve.bin");
        File.WriteAllText(destinationFile, "preserve");
        var link = Path.Combine(stage, "replacement.exe");
        try
        {
            File.CreateSymbolicLink(link, destinationFile);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        UpdateService.CleanupLegacyRustStagingDirectory(install.Path, stage);

        Assert.True(File.Exists(link));
        Assert.Equal("preserve", File.ReadAllText(destinationFile));
        Assert.True(Directory.Exists(stage));
    }

    [Fact]
    public void LegacyRustCleanupRejectsReparsePointStagingDirectory()
    {
        using var install = new TempDirectory();
        using var destination = new TempDirectory();
        var destinationFile = Path.Combine(destination.Path, "replacement.exe");
        File.WriteAllText(destinationFile, "preserve");
        var link = Path.Combine(install.Path, ".rusttext-update-link");
        try
        {
            Directory.CreateSymbolicLink(link, destination.Path);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        UpdateService.CleanupLegacyRustStagingDirectory(install.Path, link);

        Assert.True(Directory.Exists(link));
        Assert.Equal("preserve", File.ReadAllText(destinationFile));
    }

    [Fact]
    public async Task ReleaseCheckTimesOutWhileReadingTheResponseBody()
    {
        using var client = new HttpClient(new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledResponseStream())
        })) { Timeout = TimeSpan.FromSeconds(1) };

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            UpdateService.CheckLatestAsync("1.0.0", client).WaitAsync(guard.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("preserve")]
    public void UpdateCleanupRemovesOnlyAnUnusedEmptyLock(string contents)
    {
        using var directory = new TempDirectory();
        var lockPath = Path.Combine(directory.Path, ".rusttext-dotnet.update.lock");
        File.WriteAllText(lockPath, contents);
        using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            UpdateService.CleanupUpdateLock(directory.Path);
            Assert.True(File.Exists(lockPath));
        }

        UpdateService.CleanupUpdateLock(directory.Path);
        if (contents.Length == 0)
            Assert.False(File.Exists(lockPath));
        else
            Assert.Equal(contents, File.ReadAllText(lockPath));
    }

    [Fact]
    public void UpdateCleanupKeepsTheFileThatReplacesTheCheckedLock()
    {
        using var directory = new TempDirectory();
        var lockPath = Path.Combine(directory.Path, ".rusttext-dotnet.update.lock");
        var renamed = Path.Combine(directory.Path, "renamed.lock");
        File.WriteAllText(lockPath, "");

        UpdateService.CleanupUpdateLock(directory.Path, () =>
        {
            File.Move(lockPath, renamed);
            File.WriteAllText(lockPath, "replacement");
        });

        Assert.Equal("replacement", File.ReadAllText(lockPath));
        Assert.False(File.Exists(renamed));
    }

    [Fact]
    public void UpdateCleanupDoesNotFollowLockLinks()
    {
        using var directory = new TempDirectory();
        var lockPath = Path.Combine(directory.Path, ".rusttext-dotnet.update.lock");
        var target = Path.Combine(directory.Path, "empty.txt");
        File.WriteAllText(target, "");
        try { File.CreateSymbolicLink(lockPath, target); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }

        UpdateService.CleanupUpdateLock(directory.Path);

        Assert.Equal(target, new FileInfo(lockPath).LinkTarget);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task SingleExeBundleStagesAndUpdatesWithoutDeletingLegacySidecars()
    {
        using var directory = new TempDirectory();
        var original = GetCurrentPeImage();
        var updated = MutateUnusedPayloadByte(original);
        var staged = await StagePackageAsync(directory.Path, original, updated, includeLegacyFiles: false);
        await using (staged.Update)
        {
            Assert.Equal(new[] { "rusttext.exe" }, Directory.GetFiles(staged.Update.BundleDirectory)
                .Select(path => Path.GetFileName(path)!).OrderBy(name => name, StringComparer.Ordinal));

            var oldSidecars = new Dictionary<string, byte[]>();
            foreach (var name in LegacyFiles.Skip(1))
            {
                var path = Path.Combine(directory.Path, name);
                var bytes = Encoding.UTF8.GetBytes("old sidecar " + name);
                await File.WriteAllBytesAsync(path, bytes);
                oldSidecars.Add(name, bytes);
            }

            var started = false;
            UpdateService.ApplyBundleTransactionForTesting(staged.Update,
                (exe, _) =>
                {
                    Assert.Equal(updated, File.ReadAllBytes(exe));
                    started = true;
                },
                (_, _) => throw new Xunit.Sdk.XunitException("Rollback must not run after successful startup."));

            Assert.True(started);
            foreach (var (name, bytes) in oldSidecars)
            {
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(directory.Path, name)));
            }
        }
    }

    [Fact]
    public async Task LegacyFourFileBundleAppliesAllFiles()
    {
        using var directory = new TempDirectory();
        var original = GetCurrentPeImage();
        var updated = MutateUnusedPayloadByte(original);
        var staged = await StagePackageAsync(directory.Path, original, updated, includeLegacyFiles: true);
        await using (staged.Update)
        {
            Assert.Equal(LegacyFiles.OrderBy(name => name, StringComparer.Ordinal),
                Directory.GetFiles(staged.Update.BundleDirectory).Select(path => Path.GetFileName(path)!)
                    .OrderBy(name => name, StringComparer.Ordinal));

            var verified = false;
            UpdateService.ApplyBundleTransactionForTesting(staged.Update,
                (exe, _) =>
                {
                    Assert.Equal(updated, File.ReadAllBytes(exe));
                    foreach (var name in LegacyFiles.Skip(1))
                    {
                        Assert.Equal(updated, File.ReadAllBytes(Path.Combine(directory.Path, name)));
                    }
                    verified = true;
                },
                (_, _) => throw new Xunit.Sdk.XunitException("Rollback must not run after successful startup."));
            Assert.True(verified);
        }
    }

    [Fact]
    public async Task ChangedStagingManifestIsRejectedBeforeTheInstallIsTouched()
    {
        using var directory = new TempDirectory();
        var original = GetCurrentPeImage();
        var staged = await StagePackageAsync(directory.Path, original, MutateUnusedPayloadByte(original), includeLegacyFiles: false);
        await using var update = staged.Update;
        await File.AppendAllTextAsync(Path.Combine(update.StagingDirectory, "bundle-manifest.json"), "\n");

        var error = Assert.Throws<InvalidDataException>(() => UpdateService.ApplyBundleTransactionForTesting(update,
            (_, _) => Assert.Fail("Startup must not run."), (_, _) => Assert.Fail("Rollback must not run.")));
        Assert.Contains("changed after download", error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(directory.Path, "rusttext.exe")));
    }

    [Fact]
    public async Task BriefSharingViolationAfterParentExitDoesNotRollBackUpdate()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TempDirectory();
        var original = GetCurrentPeImage();
        var updated = MutateUnusedPayloadByte(original);
        var staged = await StagePackageAsync(directory.Path, original, updated, includeLegacyFiles: false);
        await using var update = staged.Update;
        var path = Path.Combine(directory.Path, "rusttext.exe");
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(250);
            reader.Dispose();
        });
        var started = false;
        try
        {
            UpdateService.ApplyBundleTransactionForTesting(update, (exe, _) =>
            {
                Assert.Equal(updated, File.ReadAllBytes(exe));
                started = true;
            }, (_, _) => Assert.Fail("A transient sharing violation should not trigger rollback."));
        }
        finally { await release; }
        Assert.True(started);
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(update.StagingDirectory, "backup", "rusttext.exe")));
    }

    [Fact]
    public async Task PersistentSharingViolationRestoresEarlierBundleFilesAndRestartsOriginal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TempDirectory();
        var original = GetCurrentPeImage();
        var updated = MutateUnusedPayloadByte(original);
        var staged = await StagePackageAsync(directory.Path, original, updated, includeLegacyFiles: true);
        await using var update = staged.Update;
        var path = Path.Combine(directory.Path, "rusttext.exe");
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var restarted = false;
        var error = Assert.Throws<IOException>(() => UpdateService.ApplyBundleTransactionForTesting(update,
            (_, _) => Assert.Fail("The locked executable must not be replaced."),
            (exe, _) =>
            {
                Assert.Equal(original, File.ReadAllBytes(exe));
                Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.Path)));
                restarted = true;
            }));
        Assert.True(restarted);
        Assert.Equal(unchecked((int)0x80070020), error.InnerException?.HResult);
    }

    [Fact]
    public async Task FailedStartupRestoresPreviousExeAndInvokesRollbackRestart()
    {
        using var directory = new TempDirectory();
        var original = GetCurrentPeImage();
        var updated = MutateUnusedPayloadByte(original);
        var staged = await StagePackageAsync(directory.Path, original, updated, includeLegacyFiles: false);
        await using (staged.Update)
        {
            var restarted = false;
            var exception = Assert.Throws<IOException>(() => UpdateService.ApplyBundleTransactionForTesting(
                staged.Update,
                (_, _) => throw new IOException("simulated startup failure"),
                (exe, _) =>
                {
                    Assert.Equal(original, File.ReadAllBytes(exe));
                    restarted = true;
                }));

            Assert.Contains("previous bundle was restored", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(restarted);
            Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(directory.Path, "rusttext.exe")));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task MirrorIsConsultedOnlyForTransientGitHubStatus(HttpStatusCode status, bool usesMirror)
    {
        using var github = new HttpClient(new FixtureHandler(_ => new HttpResponseMessage(status)));
        var mirrorRequests = 0;
        using var mirror = new HttpClient(new FixtureHandler(uri =>
        {
            mirrorRequests++;
            Assert.Equal("https://updates.keep2space.ru/rusttext/latest.json", uri.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.Found);
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            UpdateService.CheckWithMirrorAsync("1.0.0", github, mirror, true, CancellationToken.None));
        Assert.Equal(usesMirror ? 1 : 0, mirrorRequests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task MirrorUnavailablePreservesGitHubTlsOrTimeoutAndHonorsOptOut(bool tls, bool enabled)
    {
        Exception original = tls ? new System.Security.Authentication.AuthenticationException("GitHub TLS")
            : new TaskCanceledException("GitHub deadline", new TimeoutException());
        using var github = new HttpClient(new FixtureHandler(_ => throw original));
        var calls = 0;
        using var mirror = new HttpClient(new FixtureHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var error = await Record.ExceptionAsync(() =>
            UpdateService.CheckWithMirrorAsync("1.0.0", github, mirror, true, CancellationToken.None, () => enabled));
        if (tls) Assert.Same(original, error);
        else Assert.IsType<TimeoutException>(error);
        Assert.Equal(enabled ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TurningOffMirrorDuringCheckStopsTheRemainingRequests(int disableAfter)
    {
        var enabled = true;
        var mirrorRequests = 0;
        using var github = new HttpClient(new FixtureHandler(_ =>
        {
            if (disableAfter == 0) enabled = false;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        using var mirror = new HttpClient(new FixtureHandler(_ =>
        {
            if (++mirrorRequests == disableAfter) enabled = false;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }));
        var error = await Record.ExceptionAsync(() =>
            UpdateService.CheckWithMirrorAsync("1.0.0", github, mirror, true, CancellationToken.None, () => enabled));
        if (disableAfter == 0) Assert.IsType<HttpRequestException>(error);
        else Assert.Equal(Ui.Text("Зеркало обновлений отключено."), Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(disableAfter, mirrorRequests);
    }

    [Fact]
    public async Task DisabledMirrorDoesNotDownloadFromCachedMirrorRelease()
    {
        using var github = new HttpClient(new FixtureHandler(_ => throw new InvalidOperationException("Unexpected GitHub request")));
        using var mirror = new HttpClient(new FixtureHandler(_ => throw new InvalidOperationException("Unexpected mirror request")));
        var release = Release("1.2.3") with
        {
            FromMirror = true,
            ArchiveUri = new Uri("https://updates.keep2space.ru/rusttext/v1.2.3/RustText.NET-win-x64.zip"),
            ChecksumUri = null,
            ApiSha256 = new string('0', 64)
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateService.StageWithMirrorAsync(release, "rusttext.exe", github, mirror, CancellationToken.None, () => false));
        Assert.Equal(Ui.Text("Зеркало обновлений отключено."), error.Message);
    }

    [Fact]
    public void MirrorSignatureRequiresOriginalBytesAndExpectedKey()
    {
        using var rsa = RSA.Create(3072);
        var json = Encoding.UTF8.GetBytes("""{"tag_name":"v1.2.3"}""");
        var signature = rsa.SignData(json, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        var fingerprint = Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
        var pem = rsa.ExportSubjectPublicKeyInfoPem();
        Assert.True(UpdateService.VerifyMirrorSignature(json, signature, pem, fingerprint));
        Assert.False(UpdateService.VerifyMirrorSignature([..json, 10], signature, pem, fingerprint));
        Assert.False(UpdateService.VerifyMirrorSignature(json, signature, pem, new string('0', 64)));
        Assert.False(UpdateService.VerifyMirrorSignature(json, signature[..^1], pem, fingerprint));
    }

    [Fact]
    public async Task MirrorArchiveFallbackKeepsGitHubVersionAndDigest()
    {
        using var directory = new TempDirectory();
        var exe = Path.Combine(directory.Path, "rusttext.exe");
        var image = GetCurrentPeImage();
        await File.WriteAllBytesAsync(exe, image);
        var archive = CreateArchive(image, includeLegacyFiles: false);
        var release = Release("1.2.3") with
        {
            ChecksumUri = null, ArchiveSize = archive.Length, ApiSha256 = Convert.ToHexString(SHA256.HashData(archive))
        };
        using var github = new HttpClient(new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        const string mirrorUrl = "https://updates.keep2space.ru/rusttext/v1.2.3/RustText.NET-win-x64.zip";
        using var mirror = new HttpClient(new FixtureHandler(uri =>
        {
            Assert.Equal(mirrorUrl, uri.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
        }));
        await using var staged = await UpdateService.StageWithMirrorAsync(release, exe, github, mirror, CancellationToken.None);
        Assert.Equal("1.2.3", staged.Version);
        Assert.Equal(image, await File.ReadAllBytesAsync(Path.Combine(staged.BundleDirectory, "rusttext.exe")));

        var wrongHash = release with { ApiSha256 = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateService.StageWithMirrorAsync(wrongHash, exe, github, mirror, CancellationToken.None));
        Assert.Single(Directory.GetDirectories(directory.Path));
    }

    [Theory]
    [InlineData("Illson/RustText", "1.2.2", true)]
    [InlineData("Illson/RustText", "1.2.3", false)]
    [InlineData("Another/RustText", "1.2.2", false)]
    public void MirrorManifestRequiresExpectedRepositoryAndNewerRelease(string repository, string current, bool hasUpdate)
    {
        var json = Encoding.UTF8.GetBytes($$"""
            {"repository":"{{repository}}","draft":false,"prerelease":false,"tag_name":"v1.2.3",
             "html_url":"https://github.com/Illson/RustText/releases/tag/v1.2.3",
             "assets":[{"name":"RustText.NET-win-x64.zip","size":123,"digest":"sha256:{{new string('a',64)}}",
              "browser_download_url":"https://updates.keep2space.ru/rusttext/v1.2.3/RustText.NET-win-x64.zip"}]}
            """);
        if (repository != "Illson/RustText")
        {
            Assert.Throws<InvalidDataException>(() => UpdateService.ParseLatestRelease(json, current, true, true));
            return;
        }
        var result = UpdateService.ParseLatestRelease(json, current, true, true);
        Assert.Equal(hasUpdate, result.AvailableUpdate?.FromMirror == true);
    }

    private static async Task<(StagedUpdate Update, byte[] Archive)> StagePackageAsync(
        string installDirectory,
        byte[] original,
        byte[] updated,
        bool includeLegacyFiles)
    {
        await File.WriteAllBytesAsync(Path.Combine(installDirectory, "rusttext.exe"), original);
        var archive = CreateArchive(updated, includeLegacyFiles);
        var digest = Convert.ToHexString(SHA256.HashData(archive));
        var checksum = Encoding.ASCII.GetBytes(digest + "  RustText.NET-win-x64.zip\n");
        using var client = new HttpClient(new FixtureHandler(uri =>
        {
            var body = uri.AbsoluteUri == ArchiveUrl ? archive : uri.AbsoluteUri == ChecksumUrl ? checksum : null;
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }));
        var release = new UpdateRelease("1.2.3", "v1.2.3",
            new Uri("https://github.com/Illson/RustText/releases/tag/v1.2.3"),
            new Uri(ArchiveUrl), new Uri(ChecksumUrl), archive.Length, digest);
        var update = await UpdateService.StageAsync(release, Path.Combine(installDirectory, "rusttext.exe"), client);
        return (update, archive);
    }

    private static byte[] CreateArchive(byte[] executable, bool includeLegacyFiles)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var names = includeLegacyFiles ? LegacyFiles : ["rusttext.exe"];
            foreach (var name in names)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                using var stream = entry.Open();
                stream.Write(executable);
            }
        }

        return output.ToArray();
    }

    private static byte[] GetCurrentPeImage()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Current test process path is unavailable.");
        return File.ReadAllBytes(path);
    }

    private static byte[] MutateUnusedPayloadByte(byte[] image)
    {
        var result = image.ToArray();
        result[^1] ^= 0x5A;
        return result;
    }

    private sealed class FixtureHandler(Func<Uri, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responseFactory(request.RequestUri ?? throw new InvalidOperationException("Missing request URI.")));
        }
    }

    private sealed class StalledResponseStream : MemoryStream
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
