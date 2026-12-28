using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RustText.Demo.Platform;

/// <summary>
/// Handles the versioned .NET bundle protocol and GitHub release history.
/// </summary>
public static partial class UpdateService
{
    private const string ApiUrl = "https://api.github.com/repos/Illson/RustText/releases/latest";
    private const string ReleaseHistoryApiUrl = "https://api.github.com/repos/Illson/RustText/releases";
    private const string ReleasePagePrefix = "https://github.com/Illson/RustText/releases/tag/";
    private const string AssetPrefix = "https://github.com/Illson/RustText/releases/download/";
    internal static readonly Uri LatestReleasePage = new("https://github.com/Illson/RustText/releases/latest");
    internal const string ArchiveName = "RustText.NET-win-x64.zip";
    private const string ChecksumName = ArchiveName + ".sha256";
    private const string HelperSwitch = "--rusttext-apply-dotnet-bundle";
    private const string StageDirectoryPrefix = ".rusttext-dotnet-update-";
    private const string UpdateLockName = ".rusttext-dotnet.update.lock";
    private const string CleanupPidVariable = "RUSTTEXT_DOTNET_UPDATE_HELPER_PID";
    private const string CleanupDirectoryVariable = "RUSTTEXT_DOTNET_UPDATE_STAGE_DIRECTORY";
    private const string RolledBackVersionVariable = "RUSTTEXT_DOTNET_UPDATE_ROLLED_BACK_VERSION";
    private const string LegacyRustCleanupPidVariable = "RUSTTEXT_UPDATE_HELPER_PID";
    private const string LegacyRustCleanupDirectoryVariable = "RUSTTEXT_UPDATE_STAGING_DIRECTORY";
    private const string LegacyRustStagingDirectoryPrefix = ".rusttext-update-";
    private const int MaximumReleaseJsonBytes = 256 * 1024;
    private const int MaximumReleaseHistoryPageBytes = 2 * 1024 * 1024;
    private const int ReleaseHistoryPageSize = 100;
    private const int MaximumReleaseHistoryPages = 100;
    private const int MaximumArchiveBytes = 128 * 1024 * 1024;
    private const int MaximumChecksumBytes = 512;
    private const int MaximumManifestBytes = 8 * 1024;
    private const long MaximumBundleFileBytes = 256L * 1024 * 1024;
    private const long MaximumBundleBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan ParentWaitLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReadyWaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartupCheckDelay = TimeSpan.FromMilliseconds(1500);

    private static readonly string[] SupportedBundleNames =
    [
        "rusttext.exe",
        "libSkiaSharp.dll",
        "libHarfBuzzSharp.dll",
        "av_libglesv2.dll"
    ];

    private static readonly Regex StableVersionPattern = new(@"\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ChecksumPattern = new(
        @"^\s*([0-9a-fA-F]{64})\s+\*?RustText\.NET-win-x64\.zip\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsWindowsServer { get; } = DetectWindowsServer();
    internal static string? RolledBackUpdateVersion { get; private set; }

    private static bool DetectWindowsServer()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\ProductOptions", "ProductType", null)
                is "ServerNT" or "LanmanNT";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Checks the latest stable .NET bundle release.</summary>
    public static Task<UpdateRelease?> CheckLatestAsync(string currentVersion, CancellationToken cancellationToken = default) =>
        CheckLatestAsync(currentVersion, useMirror: true, cancellationToken);

    public static async Task<UpdateRelease?> CheckLatestAsync(string currentVersion, bool useMirror, CancellationToken cancellationToken)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(20));
        return (await CheckWithMirrorAsync(currentVersion, client, updatesOnly: true, cancellationToken, () => useMirror)
            .ConfigureAwait(false)).AvailableUpdate;
    }

    internal static async Task<UpdateRelease?> CheckLatestAsync(
        string currentVersion,
        HttpClient client,
        CancellationToken cancellationToken = default)
    {
        var result = await WithDeadlineAsync(client, cancellationToken,
            token => CheckVersionCoreAsync(currentVersion, client, updatesOnly: true, token)).ConfigureAwait(false);
        return result.AvailableUpdate;
    }

    internal static async Task<UpdateCheckResult> CheckVersionAsync(
        string currentVersion, CancellationToken cancellationToken, Func<bool> useMirror)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(20));
        return await CheckWithMirrorAsync(currentVersion, client, updatesOnly: false, cancellationToken, useMirror).ConfigureAwait(false);
    }

    internal static Task<UpdateCheckResult> CheckVersionAsync(
        string currentVersion,
        HttpClient client,
        CancellationToken cancellationToken = default) =>
        WithDeadlineAsync(client, cancellationToken,
            token => CheckVersionCoreAsync(currentVersion, client, updatesOnly: false, token));

    private static async Task<UpdateCheckResult> CheckVersionCoreAsync(
        string currentVersion, HttpClient client, bool updatesOnly, CancellationToken cancellationToken, bool mirror = false, Func<bool>? useMirror = null)
    {
        var jsonBytes = mirror
            ? await ReadSignedManifestAsync(client, cancellationToken, useMirror).ConfigureAwait(false)
            : await GetLimitedBytesAsync(client, new Uri(ApiUrl), MaximumReleaseJsonBytes, cancellationToken).ConfigureAwait(false);
        return ParseLatestRelease(jsonBytes, currentVersion, updatesOnly, mirror);
    }

    internal static UpdateCheckResult ParseLatestRelease(byte[] jsonBytes, string currentVersion, bool updatesOnly, bool mirror)
    {
        var current = ParseVersion(currentVersion, allowTag: false);
        using var document = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions { MaxDepth = 24 });
        var root = document.RootElement;
        if (mirror && root.GetProperty("repository").GetString() != "Illson/RustText")
            throw new InvalidDataException("The update mirror returned another repository.");
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
        {
            if (mirror) throw new InvalidDataException("The update mirror returned an unstable release.");
            return new(null, null);
        }

        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidDataException("The release has no tag.");
        var version = ParseVersion(tag, allowTag: true);
        if (mirror && tag != "v" + version)
            throw new InvalidDataException("The update mirror returned a noncanonical tag.");
        var pageUri = new Uri(root.GetProperty("html_url").GetString() ?? string.Empty);
        if ((mirror ? pageUri.OriginalString : pageUri.AbsoluteUri) != ReleasePagePrefix + tag)
        {
            throw new InvalidDataException("The release page points outside the RustText repository.");
        }

        // CheckLatestAsync has always ignored assets for versions that cannot be installed.
        // A tag alone cannot identify a .NET release for the version display.
        var newer = CompareVersions(version, current) > 0;
        if (!newer && (updatesOnly || !root.TryGetProperty("assets", out _)))
        {
            return new(null, null);
        }

        var expectedArchive = new Uri($"{(mirror ? MirrorPrefix : AssetPrefix)}{tag}/{ArchiveName}");
        var expectedChecksum = new Uri($"{expectedArchive.AbsoluteUri}.sha256");
        var assets = root.GetProperty("assets");
        var archive = TryFindAsset(assets, ArchiveName);
        // Rust releases do not contain a .NET bundle. Ignore them instead of treating
        // their payload as an update for this application.
        if (archive is null)
        {
            return new(null, null);
        }

        var archiveInfo = archive.Value;
        var checksum = TryFindAsset(assets, ChecksumName);
        if ((mirror ? archiveInfo.Uri.OriginalString != expectedArchive.AbsoluteUri : archiveInfo.Uri != expectedArchive)
            || archiveInfo.Size is <= 0 or > MaximumArchiveBytes)
        {
            throw new InvalidDataException("The .NET update archive has an invalid URL or size.");
        }

        if (checksum is { } sidecar && ((mirror ? sidecar.Uri.OriginalString != expectedChecksum.AbsoluteUri : sidecar.Uri != expectedChecksum)
            || sidecar.Size is <= 0 or > MaximumChecksumBytes))
        {
            throw new InvalidDataException("The .NET update checksum has an invalid URL or size.");
        }

        var apiDigest = archiveInfo.Digest is null ? null : ParseApiDigest(archiveInfo.Digest);
        if (apiDigest is null && (mirror || checksum is null))
        {
            throw new InvalidDataException("The update archive has no SHA-256 digest.");
        }
        if (!newer)
        {
            return new(version, null);
        }

        var notes = GetOptionalString(root, "body");
        var update = new UpdateRelease(version, tag, pageUri, archiveInfo.Uri, checksum?.Uri, archiveInfo.Size, apiDigest, notes)
        {
            FromMirror = mirror,
            ChecksumSize = checksum?.Size,
            ChecksumDigest = checksum?.Digest is { } digest ? ParseApiDigest(digest) : null
        };
        return new(version, update);
    }

    /// <summary>Loads stable release notes from GitHub, newest first.</summary>
    public static async Task<IReadOnlyList<ReleaseNotes>> GetReleaseHistoryAsync(
        CancellationToken cancellationToken = default)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(30));
        return await GetReleaseHistoryAsync(client, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uses a caller-owned HTTP client so release-feed parsing can be tested without network access.</summary>
    internal static Task<IReadOnlyList<ReleaseNotes>> GetReleaseHistoryAsync(
        HttpClient client,
        CancellationToken cancellationToken = default) =>
        WithDeadlineAsync(client, cancellationToken, token => GetReleaseHistoryCoreAsync(client, token));

    private static async Task<IReadOnlyList<ReleaseNotes>> GetReleaseHistoryCoreAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var releases = new List<ReleaseNotes>();
        for (var page = 1; page <= MaximumReleaseHistoryPages; page++)
        {
            var uri = new Uri($"{ReleaseHistoryApiUrl}?per_page={ReleaseHistoryPageSize}&page={page}");
            var jsonBytes = await GetLimitedBytesAsync(client, uri, MaximumReleaseHistoryPageBytes, cancellationToken)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions { MaxDepth = 24 });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("GitHub returned an invalid release history.");
            }

            var pageCount = 0;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                pageCount++;
                if (release.ValueKind != JsonValueKind.Object ||
                    release.GetProperty("draft").GetBoolean() ||
                    release.GetProperty("prerelease").GetBoolean())
                {
                    continue;
                }

                var tag = GetOptionalString(release, "tag_name");
                if (tag is null)
                {
                    continue;
                }

                string version;
                try
                {
                    version = ParseVersion(tag, allowTag: true);
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                var pageUrl = new Uri(GetOptionalString(release, "html_url")
                    ?? throw new InvalidDataException("A stable GitHub release has no release page."));
                if (pageUrl.AbsoluteUri != ReleasePagePrefix + tag)
                {
                    throw new InvalidDataException("A GitHub release page points outside the RustText repository.");
                }

                releases.Add(new ReleaseNotes(version, pageUrl, GetOptionalString(release, "body")));
            }

            if (pageCount < ReleaseHistoryPageSize)
            {
                return releases;
            }
        }

        throw new InvalidDataException("GitHub release history exceeds the supported pagination limit.");
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"GitHub returned a non-string {propertyName} release field.");
        }

        return property.GetString();
    }

    /// <summary>Downloads and stages a verified single-executable or legacy four-file .NET bundle.</summary>
    public static Task<StagedUpdate> StageAsync(
        UpdateRelease release, string currentExecutable, CancellationToken cancellationToken = default) =>
        StageAsync(release, currentExecutable, cancellationToken, static () => true);

    public static Task<StagedUpdate> StageAsync(
        UpdateRelease release, string currentExecutable, bool useMirror, CancellationToken cancellationToken) =>
        StageAsync(release, currentExecutable, cancellationToken, () => useMirror);

    internal static async Task<StagedUpdate> StageAsync(
        UpdateRelease release, string currentExecutable, CancellationToken cancellationToken, Func<bool> useMirror)
    {
        using var client = CreateClient(TimeSpan.FromMinutes(2));
        using var mirror = CreateMirrorClient(TimeSpan.FromMinutes(2));
        return await StageWithMirrorAsync(release, currentExecutable, client, mirror, cancellationToken, useMirror).ConfigureAwait(false);
    }

    /// <summary>Uses a caller-owned HTTP client; internal so release verification can use an offline fixture handler.</summary>
    internal static Task<StagedUpdate> StageAsync(
        UpdateRelease release,
        string currentExecutable,
        HttpClient client,
        CancellationToken cancellationToken = default) =>
        WithDeadlineAsync(client, cancellationToken, token => StageCoreAsync(release, currentExecutable, client, token));

    private static async Task<StagedUpdate> StageCoreAsync(UpdateRelease release, string currentExecutable, HttpClient client,
        CancellationToken cancellationToken, Func<bool>? useMirror = null)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentExecutable);
        ValidateRelease(release);
        if (release.FromMirror) EnsureMirrorEnabled(useMirror);

        var executablePath = Path.GetFullPath(currentExecutable);
        if (!Path.GetFileName(executablePath).Equals("rusttext.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The .NET update protocol expects the installed executable to be named rusttext.exe.");
        }

        var installDirectory = Path.GetDirectoryName(executablePath)
            ?? throw new InvalidDataException("The installed executable has no parent directory.");
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("The installed RustText executable was not found.", executablePath);
        }

        var stagingDirectory = Path.Combine(installDirectory, StageDirectoryPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            var archivePath = Path.Combine(stagingDirectory, "download.zip");
            if (release.FromMirror) EnsureMirrorEnabled(useMirror);
            var downloadedSize = await DownloadToFileAsync(client, release.ArchiveUri, archivePath,
                MaximumArchiveBytes, cancellationToken).ConfigureAwait(false);
            if (downloadedSize != release.ArchiveSize)
            {
                throw new InvalidDataException("The downloaded .NET archive size differs from the release metadata.");
            }

            var archiveHash = await HashFileAsync(archivePath, cancellationToken).ConfigureAwait(false);
            if (release.ApiSha256 is not null && !archiveHash.Equals(release.ApiSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The .NET archive hash differs from the GitHub release digest.");
            }

            if (release.ChecksumUri is { } checksumUri)
            {
                if (release.FromMirror) EnsureMirrorEnabled(useMirror);
                var checksumBytes = await GetLimitedBytesAsync(client, checksumUri, MaximumChecksumBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (release.FromMirror && (release.ChecksumSize is long size && checksumBytes.Length != size ||
                    release.ChecksumDigest is { } digest &&
                        !Convert.ToHexString(SHA256.HashData(checksumBytes)).Equals(digest, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The mirror checksum file differs from the release metadata.");
                var checksumMatch = ChecksumPattern.Match(Encoding.UTF8.GetString(checksumBytes));
                if (!checksumMatch.Success || !archiveHash.Equals(checksumMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The .NET archive SHA-256 does not match its checksum file.");
                }
            }

            var bundleDirectory = Path.Combine(stagingDirectory, "bundle");
            Directory.CreateDirectory(bundleDirectory);
            var bundleFiles = await ExtractAndValidateBundleAsync(archivePath, bundleDirectory, cancellationToken)
                .ConfigureAwait(false);
            File.Delete(archivePath);

            var manifest = new BundleManifest(release.Version, archiveHash, bundleFiles);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, BundleManifestJsonContext.Default.BundleManifest);
            await File.WriteAllBytesAsync(Path.Combine(stagingDirectory, "bundle-manifest.json"), manifestBytes, cancellationToken)
                .ConfigureAwait(false);
            if (release.FromMirror) EnsureMirrorEnabled(useMirror);
            return new StagedUpdate(release.Version, installDirectory, stagingDirectory, archiveHash,
                Convert.ToHexString(SHA256.HashData(manifestBytes)));
        }
        catch
        {
            DeleteOwnedStagingDirectory(installDirectory, stagingDirectory);
            throw;
        }
    }

    /// <summary>
    /// Starts a copied companion instance and waits until it has validated its arguments and acquired the parent handle.
    /// The caller can then finish session saving and close the main application.
    /// </summary>
    public static async Task ApplyStagedAsync(
        StagedUpdate stagedUpdate,
        string currentExecutable,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stagedUpdate);
        var executablePath = Path.GetFullPath(currentExecutable);
        var installDirectory = Path.GetDirectoryName(executablePath)
            ?? throw new InvalidDataException("The installed executable has no parent directory.");
        ValidateStagedUpdate(stagedUpdate, executablePath, installDirectory);
        var manifest = ReadManifest(stagedUpdate.StagingDirectory, stagedUpdate.ManifestSha256);
        VerifyBundleManifest(stagedUpdate.BundleDirectory, manifest);

        var helperDirectory = Path.Combine(stagedUpdate.StagingDirectory, "helper");
        Directory.CreateDirectory(helperDirectory);
        foreach (var name in SupportedBundleNames)
        {
            var source = Path.Combine(installDirectory, name);
            if (name != "rusttext.exe" && !File.Exists(source))
            {
                continue;
            }

            if (!File.Exists(source))
            {
                throw new FileNotFoundException($"The installed .NET bundle is missing {name}.", source);
            }

            File.Copy(source, Path.Combine(helperDirectory, name), overwrite: false);
        }

        var readyPath = Path.Combine(stagedUpdate.StagingDirectory, ".helper-ready");
        var errorPath = Path.Combine(stagedUpdate.StagingDirectory, ".helper-error");
        var parent = Process.GetCurrentProcess();
        var parentStartTicks = parent.StartTime.ToUniversalTime().Ticks;
        var helper = Process.Start(new ProcessStartInfo(Path.Combine(helperDirectory, "rusttext.exe"))
        {
            WorkingDirectory = helperDirectory,
            UseShellExecute = false,
            ArgumentList =
            {
                HelperSwitch,
                readyPath,
                installDirectory,
                stagedUpdate.StagingDirectory,
                parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                parentStartTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                stagedUpdate.ManifestSha256
            }
        }) ?? throw new IOException("Could not start the .NET update helper.");

        using (helper)
        {
            var deadline = DateTime.UtcNow + ReadyWaitLimit;
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(errorPath))
                    {
                        throw new IOException(await File.ReadAllTextAsync(errorPath, cancellationToken).ConfigureAwait(false));
                    }

                    if (File.Exists(readyPath))
                    {
                        stagedUpdate.ApplyStarted = true;
                        return;
                    }

                    if (helper.HasExited)
                    {
                        throw new IOException($"The update helper exited before becoming ready with code {helper.ExitCode}.");
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(40), cancellationToken).ConfigureAwait(false);
                }

                throw new TimeoutException("The .NET update helper did not become ready in time.");
            }
            catch
            {
                if (!helper.HasExited)
                {
                    helper.Kill();
                    await helper.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
        }
    }

    /// <summary>Handles the companion mode before Avalonia starts. Returns null for ordinary application startup.</summary>
    public static int? TryHandleApplyArguments(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        StartStageCleanupFromEnvironment();
        if (args.Length == 0 || !args[0].Equals(HelperSwitch, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            ApplyFromHelperArguments(args);
            return 0;
        }
        catch (Exception exception)
        {
            TryWriteHelperError(args, exception.Message);
            return 1;
        }
    }

    internal static bool IsOwnedStagingDirectory(string installDirectory, string stagingDirectory)
    {
        var install = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var stage = Path.GetFullPath(stagingDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetDirectoryName(stage)?.Equals(install, StringComparison.OrdinalIgnoreCase) == true &&
            Path.GetFileName(stage).StartsWith(StageDirectoryPrefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static void DeleteOwnedStagingDirectory(string installDirectory, string stagingDirectory)
    {
        if (IsOwnedStagingDirectory(installDirectory, stagingDirectory) && Directory.Exists(stagingDirectory))
        {
            Directory.Delete(stagingDirectory, recursive: true);
        }
    }

    internal static bool IsLegacyRustStagingDirectory(string installDirectory, string stagingDirectory)
    {
        if (!Path.IsPathFullyQualified(installDirectory) || !Path.IsPathFullyQualified(stagingDirectory))
            return false;

        string install;
        string stage;
        try
        {
            install = NormalizeWindowsPathForComparison(installDirectory);
            stage = NormalizeWindowsPathForComparison(stagingDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }

        if (!string.Equals(Path.GetDirectoryName(stage), install, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(stage).StartsWith(LegacyRustStagingDirectoryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var attributes = File.GetAttributes(stage);
            return (attributes & FileAttributes.Directory) != 0 &&
                (attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static void CleanupLegacyRustStagingDirectory(string installDirectory, string stagingDirectory)
    {
        if (!IsLegacyRustStagingDirectory(installDirectory, stagingDirectory))
            return;

        var stage = NormalizeWindowsPathForComparison(stagingDirectory);
        foreach (var name in new[]
        {
            "replacement.exe",
            ".rusttext-previous.exe",
            ".helper-ready",
            "rusttext-updater.exe"
        })
        {
            if (!IsLegacyRustStagingDirectory(installDirectory, stage))
                return;

            var path = Path.Combine(stage, name);
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
                    File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (!IsLegacyRustStagingDirectory(installDirectory, stage))
            return;

        try
        {
            Directory.Delete(stage, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string NormalizeWindowsPathForComparison(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            path = path[4..];

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RustText.NET", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static async Task<T> WithDeadlineAsync<T>(HttpClient client, CancellationToken token, Func<CancellationToken, Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // HttpClient.Timeout ends at the headers when using ResponseHeadersRead.
        deadline.CancelAfter(client.Timeout);
        try { return await action(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested
            && (deadline.IsCancellationRequested || error.InnerException is TimeoutException))
        {
            throw new TimeoutException(Ui.Text("Истекло время ожидания ответа сервера обновлений."), error);
        }
    }

    private static async ValueTask<int> ReadResponseAsync(Stream input, Memory<byte> buffer, CancellationToken token)
    {
        try { return await input.ReadAsync(buffer, token).ConfigureAwait(false); }
        catch (IOException error)
        {
            // A TCP reset can surface as a plain IOException. Only wrap reads from the HTTP body.
            token.ThrowIfCancellationRequested();
            if (error is HttpIOException) throw;
            throw new HttpRequestException(error.Message, error);
        }
    }

    private static async Task<byte[]> GetLimitedBytesAsync(
        HttpClient client,
        Uri uri,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        using var response = await SendFollowingAllowedRedirectsAsync(client, uri, maximumBytes, cancellationToken)
            .ConfigureAwait(false);
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await ReadResponseAsync(input, buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > maximumBytes)
            {
                throw new InvalidDataException("The update response exceeds its size limit.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static async Task<long> DownloadToFileAsync(
        HttpClient client,
        Uri uri,
        string destination,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        using var response = await SendFollowingAllowedRedirectsAsync(client, uri, maximumBytes, cancellationToken)
            .ConfigureAwait(false);
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        long total = 0;
        while (true)
        {
            var read = await ReadResponseAsync(input, buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maximumBytes)
            {
                throw new InvalidDataException("The update archive exceeds its size limit.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
        return total;
    }

    private static async Task<HttpResponseMessage> SendFollowingAllowedRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (initialUri.AbsoluteUri.StartsWith(MirrorPrefix, StringComparison.Ordinal))
            return await SendMirrorRequestAsync(client, initialUri, maximumBytes, cancellationToken).ConfigureAwait(false);

        if (!IsAllowedInitialUri(initialUri))
        {
            throw new InvalidDataException("The update URL is outside the RustText GitHub release endpoints.");
        }

        var current = initialUri;
        for (var redirectCount = 0; redirectCount <= 5; redirectCount++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null)
                {
                    throw new InvalidDataException("GitHub returned a redirect without a location.");
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!IsAllowedRedirect(current))
                {
                    throw new InvalidDataException("GitHub redirected the update download outside the allowed hosts.");
                }

                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"GitHub returned HTTP {(int)status} ({status}).", null, status);
            }

            if (response.Content.Headers.ContentLength is long length && length > maximumBytes)
            {
                response.Dispose();
                throw new InvalidDataException("The update response exceeds its declared size limit.");
            }

            return response;
        }

        throw new InvalidDataException("GitHub exceeded the allowed redirect count.");
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static async Task<BundleFile[]> ExtractAndValidateBundleAsync(
        string archivePath,
        string bundleDirectory,
        CancellationToken cancellationToken)
    {
        await using var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is not (1 or 4))
        {
            throw new InvalidDataException("The .NET update archive must contain rusttext.exe, optionally with all three legacy native DLLs.");
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<BundleFile>(archive.Entries.Count);
        long totalLength = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (entry.Name.Length == 0 || name != entry.Name || name.Contains('/') || name.Contains('\\') ||
                !IsBundleFileName(name) || !found.Add(name) ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                entry.Length <= 0 || entry.Length > MaximumBundleFileBytes)
            {
                throw new InvalidDataException("The .NET update archive contains an unexpected or unsafe entry.");
            }

            totalLength = checked(totalLength + entry.Length);
            if (totalLength > MaximumBundleBytes)
            {
                throw new InvalidDataException("The extracted .NET bundle exceeds its size limit.");
            }

            var destination = Path.Combine(bundleDirectory, name);
            var copied = await ExtractEntryAsync(entry, destination, cancellationToken).ConfigureAwait(false);
            if (copied != entry.Length)
            {
                throw new InvalidDataException($"The extracted file size is invalid for {name}.");
            }

            VerifyPeX64(destination);

            result.Add(new BundleFile(name, copied, await HashFileAsync(destination, cancellationToken).ConfigureAwait(false)));
        }

        if (!IsSupportedFileSet(found))
        {
            throw new InvalidDataException("The .NET update archive contains an incomplete legacy bundle.");
        }

        return result.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async Task<long> ExtractEntryAsync(
        ZipArchiveEntry entry,
        string destination,
        CancellationToken cancellationToken)
    {
        await using var source = entry.Open();
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[256 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > entry.Length || total > MaximumBundleFileBytes)
            {
                throw new InvalidDataException("An extracted update file exceeded its declared size.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
        return total;
    }

    private static void VerifyPeX64(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 90)
        {
            throw new InvalidDataException("The .NET executable is too small to be a Windows PE image.");
        }

        Span<byte> dosHeader = stackalloc byte[64];
        stream.ReadExactly(dosHeader);
        if (dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
        {
            throw new InvalidDataException("The .NET executable is not a Windows PE image.");
        }

        var peOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dosHeader[60..64]);
        if (peOffset > 1024 * 1024 || peOffset + 26 > stream.Length)
        {
            throw new InvalidDataException("The .NET executable has an invalid PE header offset.");
        }

        stream.Position = peOffset;
        Span<byte> header = stackalloc byte[26];
        stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("PE\0\0"u8) ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[4..6]) != 0x8664 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[24..26]) != 0x20b)
        {
            throw new InvalidDataException("The .NET executable is not a Windows x64 PE32+ image.");
        }
    }

    private static (Uri Uri, long Size, string? Digest)? TryFindAsset(JsonElement assets, string expectedName)
    {
        JsonElement match = default;
        var found = false;
        foreach (var asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out var name) ||
                !string.Equals(name.GetString(), expectedName, StringComparison.Ordinal))
            {
                continue;
            }

            if (found)
            {
                throw new InvalidDataException($"The release contains duplicate {expectedName} assets.");
            }

            match = asset;
            found = true;
        }

        if (!found)
        {
            return null;
        }

        var url = new Uri(match.GetProperty("browser_download_url").GetString() ?? string.Empty);
        var size = match.GetProperty("size").GetInt64();
        var digest = match.TryGetProperty("digest", out var digestElement) && digestElement.ValueKind == JsonValueKind.String
            ? digestElement.GetString()
            : null;
        return (url, size, digest);
    }

    private static bool IsBundleFileName(string name) =>
        SupportedBundleNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static bool IsSupportedFileSet(IEnumerable<string> names)
    {
        var set = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        return set.Count == 1 && set.Contains("rusttext.exe") ||
            set.Count == SupportedBundleNames.Length && SupportedBundleNames.All(set.Contains);
    }

    private static bool IsSupportedManifestFileSet(BundleFile[] files) =>
        IsSupportedFileSet(files.Select(file => file.Name)) &&
        files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == files.Length;

    private static void ValidateRelease(UpdateRelease release)
    {
        var version = ParseVersion(release.Version, allowTag: false);
        var expectedTag = "v" + version;
        var prefix = release.FromMirror ? MirrorPrefix : AssetPrefix;
        if (release.TagName != expectedTag || release.ReleasePageUri.AbsoluteUri != ReleasePagePrefix + expectedTag ||
            release.ArchiveUri.AbsoluteUri != $"{prefix}{expectedTag}/{ArchiveName}" ||
            (release.ChecksumUri is { } checksum
                ? checksum.AbsoluteUri != $"{prefix}{expectedTag}/{ChecksumName}" : release.ApiSha256 is null) ||
            release.ArchiveSize is <= 0 or > MaximumArchiveBytes ||
            release.FromMirror && release.ApiSha256 is null ||
            release.ApiSha256 is not null && !IsSha256(release.ApiSha256))
        {
            throw new InvalidDataException("The update release metadata failed validation.");
        }
    }

    private static string ParseVersion(string value, bool allowTag)
    {
        var parsed = allowTag && value.StartsWith('v') ? value : "v" + value;
        if (!StableVersionPattern.IsMatch(parsed))
        {
            throw new InvalidDataException("The update version is not a stable three-part semantic version.");
        }

        return parsed[1..];
    }

    private static int CompareVersions(string left, string right)
    {
        var leftParts = left.Split('.').Select(uint.Parse).ToArray();
        var rightParts = right.Split('.').Select(uint.Parse).ToArray();
        for (var index = 0; index < 3; index++)
        {
            var comparison = leftParts[index].CompareTo(rightParts[index]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    private static string ParseApiDigest(string digest)
    {
        if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || !IsSha256(digest[7..]))
        {
            throw new InvalidDataException("GitHub returned an invalid archive digest.");
        }

        return digest[7..].ToUpperInvariant();
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static bool IsAllowedInitialUri(Uri uri) =>
        uri.AbsoluteUri == ApiUrl ||
        IsReleaseHistoryApiUri(uri) ||
        uri.AbsoluteUri.StartsWith(AssetPrefix, StringComparison.Ordinal) &&
        (uri.AbsoluteUri.EndsWith("/" + ArchiveName, StringComparison.Ordinal) ||
         uri.AbsoluteUri.EndsWith("/" + ChecksumName, StringComparison.Ordinal));

    private static bool IsReleaseHistoryApiUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != "api.github.com" ||
            uri.AbsolutePath != "/repos/Illson/RustText/releases")
        {
            return false;
        }

        var query = uri.Query;
        var pagePrefix = $"?per_page={ReleaseHistoryPageSize}&page=";
        if (!query.StartsWith(pagePrefix, StringComparison.Ordinal) ||
            !int.TryParse(query[pagePrefix.Length..], System.Globalization.CultureInfo.InvariantCulture, out var page))
        {
            return false;
        }

        return page is >= 1 and <= MaximumReleaseHistoryPages;
    }

    private static bool IsAllowedRedirect(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 &&
        new[]
        {
            "api.github.com",
            "github.com",
            "release-assets.githubusercontent.com",
            "objects.githubusercontent.com"
        }.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    private static void ValidateStagedUpdate(StagedUpdate staged, string executablePath, string installDirectory)
    {
        if (!staged.InstallDirectory.Equals(installDirectory, StringComparison.OrdinalIgnoreCase) ||
            !IsOwnedStagingDirectory(installDirectory, staged.StagingDirectory) ||
            Path.GetFileName(executablePath).Equals("rusttext.exe", StringComparison.OrdinalIgnoreCase) is false ||
            !IsSha256(staged.ArchiveSha256))
        {
            throw new InvalidDataException("The staged .NET update does not belong to this installation.");
        }
    }

    private static void VerifyBundleManifest(string bundleDirectory, BundleManifest manifest)
    {
        if (manifest.Files is null || manifest.Files.Any(item => item is null) || !IsSupportedManifestFileSet(manifest.Files))
        {
            throw new InvalidDataException("The staged bundle manifest does not match the release.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in manifest.Files)
        {
            if (!IsBundleFileName(item.Name) || !seen.Add(item.Name) ||
                item.Length <= 0 || item.Length > MaximumBundleFileBytes || !IsSha256(item.Sha256))
            {
                throw new InvalidDataException("The staged bundle manifest contains an invalid file entry.");
            }

            var path = Path.Combine(bundleDirectory, item.Name);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != item.Length ||
                !HashFileSync(path).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The staged bundle file failed validation: {item.Name}.");
            }

            total = checked(total + item.Length);
        }

        if (!IsSupportedFileSet(seen) || total > MaximumBundleBytes ||
            Directory.EnumerateFiles(bundleDirectory).Count() != manifest.Files.Length)
        {
            throw new InvalidDataException("The staged bundle is incomplete or contains unexpected files.");
        }

    }

    private static string HashFileSync(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void ApplyFromHelperArguments(string[] args)
    {
        if (args.Length != 7)
        {
            throw new InvalidDataException("The .NET update helper arguments are invalid.");
        }

        var readyPath = Path.GetFullPath(args[1]);
        var installDirectory = Path.GetFullPath(args[2]);
        var stageDirectory = Path.GetFullPath(args[3]);
        if (!IsOwnedStagingDirectory(installDirectory, stageDirectory) ||
            !readyPath.Equals(Path.Combine(stageDirectory, ".helper-ready"), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The .NET update helper paths failed validation.");
        }

        var helperExecutable = Path.GetFullPath(Environment.ProcessPath
            ?? throw new InvalidDataException("The helper executable path is unavailable."));
        if (!helperExecutable.Equals(Path.Combine(stageDirectory, "helper", "rusttext.exe"), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The .NET updater must run from its staged helper directory.");
        }

        var parentId = int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture);
        var parentStartTicks = long.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture);
        var targetExecutable = Path.Combine(installDirectory, "rusttext.exe");
        var manifest = ReadManifest(stageDirectory, args[6]);
        VerifyBundleManifest(Path.Combine(stageDirectory, "bundle"), manifest);

        using var parent = Process.GetProcessById(parentId);
        if (parent.StartTime.ToUniversalTime().Ticks != parentStartTicks ||
            !Path.GetFullPath(parent.MainModule?.FileName ?? string.Empty).Equals(targetExecutable, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The update parent process identity does not match the installed RustText process.");
        }

        try
        {
            // Acquire the install-wide lock before telling the parent it can close its windows.
            using var updateLock = new FileStream(Path.Combine(installDirectory, UpdateLockName),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using (var ready = new FileStream(readyPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                var bytes = Encoding.UTF8.GetBytes("ready");
                ready.Write(bytes);
                ready.Flush(flushToDisk: true);
            }

            if (!parent.WaitForExit((int)ParentWaitLimit.TotalMilliseconds))
            {
                throw new TimeoutException("The running RustText window did not close before the update timeout.");
            }

            ApplyBundleTransactionCore(installDirectory, stageDirectory, manifest,
                StartAndVerifyInstalledApplication,
                (executable, stage) => StartApplicationWithCleanup(executable, stage, manifest.Version).Dispose());
        }
        finally
        {
            CleanupUpdateLock(installDirectory);
        }
    }

    internal static void CleanupUpdateLock(string installDirectory, Action? beforeDelete = null)
    {
        var path = Path.Combine(installDirectory, UpdateLockName);
        const uint deleteAccess = 0x00010000;
        const uint genericRead = 0x80000000;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        const int fileDispositionInfo = 4;
        try
        {
            // Exclude helpers and writers; a rename must not redirect deletion to another file.
            using var updateLock = OpenUpdateLock(path, deleteAccess | genericRead, FileShare.Delete,
                IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
            if (updateLock.IsInvalid
                || (File.GetAttributes(updateLock) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                || RandomAccess.GetLength(updateLock) != 0)
                return;

            beforeDelete?.Invoke();
            byte deleteFile = 1;
            _ = SetFileInformationByHandle(updateLock, fileDispositionInfo, in deleteFile, sizeof(byte));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenUpdateLock(string path, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, in byte info, uint size);

    private static BundleManifest ReadManifest(string stageDirectory, string expectedHash)
    {
        using var input = File.OpenRead(Path.Combine(stageDirectory, "bundle-manifest.json"));
        if (input.Length is <= 0 or > MaximumManifestBytes)
            throw new InvalidDataException("The staged bundle manifest has an invalid size.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedHash, StringComparison.Ordinal))
            throw new InvalidDataException("The staged bundle manifest changed after download.");
        return JsonSerializer.Deserialize(bytes, BundleManifestJsonContext.Default.BundleManifest)
            ?? throw new InvalidDataException("The staged bundle manifest is invalid.");
    }

    internal static void ApplyBundleTransactionForTesting(
        StagedUpdate staged,
        Action<string, string> verifyStartup,
        Action<string, string> restartAfterRollback)
    {
        var manifest = ReadManifest(staged.StagingDirectory, staged.ManifestSha256);
        VerifyBundleManifest(staged.BundleDirectory, manifest);
        ApplyBundleTransactionCore(staged.InstallDirectory, staged.StagingDirectory, manifest, verifyStartup, restartAfterRollback);
    }

    private static void ApplyBundleTransactionCore(
        string installDirectory,
        string stageDirectory,
        BundleManifest manifest,
        Action<string, string> verifyStartup,
        Action<string, string> restartAfterRollback)
    {
        ArgumentNullException.ThrowIfNull(verifyStartup);
        ArgumentNullException.ThrowIfNull(restartAfterRollback);
        var bundleDirectory = Path.Combine(stageDirectory, "bundle");
        var backupDirectory = Path.Combine(stageDirectory, "backup");
        Directory.CreateDirectory(backupDirectory);
        var changed = new List<(string Name, bool HadOriginal)>();

        try
        {
            foreach (var item in manifest.Files)
            {
                var name = item.Name;
                var source = Path.Combine(bundleDirectory, name);
                var destination = Path.Combine(installDirectory, name);
                var backup = Path.Combine(backupDirectory, name);
                var hadOriginal = File.Exists(destination);
                if (hadOriginal)
                {
                    ReplaceBundleFile(source, destination, backup);
                }
                else
                {
                    File.Move(source, destination);
                }

                changed.Add((name, hadOriginal));
            }

            VerifyInstalledBundle(installDirectory, manifest);
            verifyStartup(Path.Combine(installDirectory, "rusttext.exe"), stageDirectory);
        }
        catch (Exception updateError)
        {
            try
            {
                RollBackBundle(installDirectory, backupDirectory, changed);
                restartAfterRollback(Path.Combine(installDirectory, "rusttext.exe"), stageDirectory);
            }
            catch (Exception rollbackError)
            {
                throw new IOException(
                    $"The .NET update failed and rollback also failed. The complete backup is preserved at '{backupDirectory}'. Update error: {updateError.Message} Rollback error: {rollbackError.Message}",
                    new AggregateException(updateError, rollbackError));
            }

            throw new IOException($"The .NET update failed. The previous bundle was restored. {updateError.Message}", updateError);
        }
    }

    private static void ReplaceBundleFile(string source, string destination, string backup)
    {
        // A scanner may still hold the executable after the parent exits. Wait only in the
        // helper, and never retry a partial replacement or overwrite an existing backup.
        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Replace(source, destination, backup);
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && error.HResult == sharingViolation
                && attempt < 20 && File.Exists(source) && File.Exists(destination) && !Path.Exists(backup))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void VerifyInstalledBundle(string installDirectory, BundleManifest manifest)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.Files)
        {
            if (!IsBundleFileName(item.Name) || !seen.Add(item.Name))
            {
                throw new InvalidDataException("The staged bundle manifest contains an invalid installed file entry.");
            }

            var path = Path.Combine(installDirectory, item.Name);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != item.Length ||
                !HashFileSync(path).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The installed .NET bundle file failed validation: {item.Name}.");
            }
        }

        if (!IsSupportedFileSet(seen))
        {
            throw new InvalidDataException("The installed .NET bundle is incomplete.");
        }

        VerifyPeX64(Path.Combine(installDirectory, "rusttext.exe"));
    }

    private static void StartAndVerifyInstalledApplication(string executablePath, string stageDirectory)
    {
        var process = StartApplicationWithCleanup(executablePath, stageDirectory);
        if (!process.WaitForExit((int)StartupCheckDelay.TotalMilliseconds))
        {
            process.Dispose();
            return;
        }

        var exitCode = process.ExitCode;
        process.Dispose();
        throw new IOException($"The updated RustText process exited during startup with code {exitCode}.");
    }

    private static Process StartApplicationWithCleanup(string executablePath, string stageDirectory, string? rolledBackVersion = null)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            UseShellExecute = false,
            Environment =
            {
                [CleanupPidVariable] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [CleanupDirectoryVariable] = stageDirectory
            }
        };
        if (rolledBackVersion is not null) startInfo.Environment[RolledBackVersionVariable] = rolledBackVersion;
        return Process.Start(startInfo) ?? throw new IOException("Could not start RustText after applying the .NET bundle.");
    }

    private static void RollBackBundle(string installDirectory, string backupDirectory, List<(string Name, bool HadOriginal)> changed)
    {
        for (var index = changed.Count - 1; index >= 0; index--)
        {
            var (name, hadOriginal) = changed[index];
            var destination = Path.Combine(installDirectory, name);
            var backup = Path.Combine(backupDirectory, name);
            if (hadOriginal)
            {
                if (File.Exists(destination))
                {
                    File.Replace(backup, destination, null);
                }
                else
                {
                    File.Move(backup, destination);
                }
            }
            else if (File.Exists(destination))
            {
                File.Delete(destination);
            }
        }
    }

    private static void StartStageCleanupFromEnvironment()
    {
        var processText = Environment.GetEnvironmentVariable(CleanupPidVariable);
        var stageDirectory = Environment.GetEnvironmentVariable(CleanupDirectoryVariable);
        var rolledBackVersion = Environment.GetEnvironmentVariable(RolledBackVersionVariable);
        var legacyProcessText = Environment.GetEnvironmentVariable(LegacyRustCleanupPidVariable);
        var legacyStageDirectory = Environment.GetEnvironmentVariable(LegacyRustCleanupDirectoryVariable);
        Environment.SetEnvironmentVariable(CleanupPidVariable, null);
        Environment.SetEnvironmentVariable(CleanupDirectoryVariable, null);
        Environment.SetEnvironmentVariable(RolledBackVersionVariable, null);
        Environment.SetEnvironmentVariable(LegacyRustCleanupPidVariable, null);
        Environment.SetEnvironmentVariable(LegacyRustCleanupDirectoryVariable, null);
        if (!int.TryParse(processText, out var processId) || processId <= 0 || string.IsNullOrWhiteSpace(stageDirectory))
        {
            StartLegacyRustStageCleanup(legacyProcessText, legacyStageDirectory);
            return;
        }

        var executable = Environment.ProcessPath;
        var installDirectory = executable is null ? null : Path.GetDirectoryName(Path.GetFullPath(executable));
        if (installDirectory is null || !IsOwnedStagingDirectory(installDirectory, stageDirectory))
        {
            StartLegacyRustStageCleanup(legacyProcessText, legacyStageDirectory);
            return;
        }

        RolledBackUpdateVersion = rolledBackVersion;
        _ = Task.Run(async () =>
        {
            try
            {
                using var helper = Process.GetProcessById(processId);
                await helper.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return;
            }

            // The helper may be a copy of an older version which left its lock behind.
            CleanupUpdateLock(installDirectory);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    DeleteOwnedStagingDirectory(installDirectory, stageDirectory);
                    return;
                }
                catch (IOException)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
        });
    }

    private static void StartLegacyRustStageCleanup(string? processText, string? stagingDirectory)
    {
        if (!int.TryParse(processText, out var processId) || processId <= 0 ||
            string.IsNullOrWhiteSpace(stagingDirectory))
        {
            return;
        }

        var executable = Environment.ProcessPath;
        var installDirectory = executable is null ? null : Path.GetDirectoryName(Path.GetFullPath(executable));
        if (installDirectory is null || !IsLegacyRustStagingDirectory(installDirectory, stagingDirectory))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var helper = Process.GetProcessById(processId);
                if (!helper.WaitForExit((int)ParentWaitLimit.TotalMilliseconds))
                    return;
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            for (var attempt = 0; attempt < 30; attempt++)
            {
                CleanupLegacyRustStagingDirectory(installDirectory, stagingDirectory);
                if (!Directory.Exists(NormalizeWindowsPathForComparison(stagingDirectory)))
                    return;
                await Task.Delay(1000).ConfigureAwait(false);
            }
        });
    }

    private static void TryWriteHelperError(string[] args, string message)
    {
        if (args.Length < 4)
        {
            return;
        }

        try
        {
            var readyPath = Path.GetFullPath(args[1]);
            var installDirectory = Path.GetFullPath(args[2]);
            var stageDirectory = Path.GetFullPath(args[3]);
            if (IsOwnedStagingDirectory(installDirectory, stageDirectory) &&
                readyPath.Equals(Path.Combine(stageDirectory, ".helper-ready"), StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(Path.Combine(stageDirectory, ".helper-error"), message, Encoding.UTF8);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

}
