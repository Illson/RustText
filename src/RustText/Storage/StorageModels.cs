using System.Text.Json.Serialization;
using RustText.Demo.Logs;

namespace RustText.Demo;

internal sealed record WorkspaceLayout(long GroupId, long[]? Tabs = null, long? ActiveTab = null, string? Split = null, double Ratio = 0.5, WorkspaceLayout? First = null, WorkspaceLayout? Second = null);
internal sealed record LogReadPreference(TextEncodingKind? Encoding);
internal sealed record SessionTab(long Id, string? Path, TextEncodingKind Encoding, int SelectionStart = 0, int SelectionLength = 0, bool Reversed = false, double ScrollX = 0, double ScrollY = 0, string? DraftRef = null, string? DraftSha256 = null, long? LogOffset = null, long? LineCount = null, long? LastWorkedMs = null, LineEndingKind LineEnding = LineEndingKind.Lf, byte[]? LineEndingMap = null, FileStamp? Stamp = null, LogTabState? Log = null)
{
    public TextEncodingKind? DiskEncoding { get; init; }
    // A peer's saved decoder is specific to its revision. Null inside the
    // preference means the original view used automatic detection.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LogReadPreference? OriginalLogRead { get; init; }
    public bool? AutoDetectEncoding { get; init; }
    public bool JsonValidationDisabled { get; init; }
    public LegacyFileStamp? LegacyStamp { get; init; }
    public bool SelectionUsesUtf8 { get; init; }
    public string? CustomTitle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TabColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPinned { get; init; }
    public string? UntitledName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SearchDraftId { get; init; }
    // Local ZIP restoration allocates a new tab number. The sender still knows the first one.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LocalArchiveOriginId { get; init; }
    public bool? DraftLogMode { get; init; }
    public long? DraftOffset { get; init; }
    public bool? AutoRefresh { get; init; }
    public long? ClosedAtMs { get; init; }
}
internal sealed record LegacyFileStamp(long Length, DateTime LastWriteUtc, DateTime? CreatedUtc);
internal sealed record ArchiveRevision(Guid ArchiveId, long Sequence);
internal sealed record DraftArchiveEntry(string Id, SessionTab Tab, long ClosedAtMs, long Bytes, string Sha256, string DisplayName, long ArchivedAtMs)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchiveRevision? DeliveredTo { get; init; }
}
internal sealed record DraftArchiveIndex(List<DraftArchiveEntry> Entries)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchiveRevision? Revision { get; init; }
    // ZIP ID -> receiving revision, only until the sender persists DeliveredTo.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, long>? PendingReceipts { get; init; }
    // Imported ZIPs carry tab numbers from a different session.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HashSet<string>? ImportedIds { get; init; }
}
// The receipt belongs to the last successful copy, not necessarily to the current source text.
internal sealed record DraftHandoff(long Sequence, string? ReplacedSha256, long? DestinationId = null,
    Guid? DocumentId = null, string? SentSha256 = null)
{
    // The replaced revision can have a different local ZIP origin from the newly issued tab number.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ReplacedOriginId { get; init; }
    // An index write can fail after acceptance. Never retry cleanup by hash alone.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplacedArchiveId { get; init; }
}
// The receiver keeps the batch until both recoverable source checkpoints can identify it.
internal sealed record IncomingDraft(string? Path, DraftHandoff Receipt);
internal sealed record DraftDelivery(Guid Id, Guid Branch, Dictionary<long, IncomingDraft> Drafts);
internal sealed record SessionState(List<SessionTab> Tabs, List<SessionTab>? ClosedTabs = null, int Active = 0, double WindowWidth = 1100, double WindowHeight = 760, bool Maximized = false, bool Wrap = false, double FontSize = FocusTheme.EditorFontSize, WorkspaceLayout? Layout = null, long? ActiveGroupId = null, Dictionary<long, long?>? DetachedDrafts = null)
{
    // Older writers reserved IDs before attempting the copy. Never treat those IDs as receipts.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClosedDraftMappingsConfirmed { get; init; }
    // Receipts issued before a rollback need evidence in the restored session.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid RecoveryBranch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<long, Guid>? DestinationBranches { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<long, DraftHandoff>? DestinationHandoffs { get; init; }
    // One high-water mark per recovery branch, not one retained ID per deleted document.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, long>? AcceptedHandoffs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid OutgoingHandoff { get; init; }
    // The prepared checkpoint can become the fallback before its individual receipts are current.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DraftDelivery? ConfirmedOutgoing { get; init; }
    // Local ZIP restoration changes a tab number, not its key in the outstanding batch.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<long, long>? OutgoingDraftIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, DraftDelivery>? PendingHandoffs { get; init; }
}
public sealed record UserSettings(int UntitledTabLimit = 10, int RecentFileLimit = 100, int VersionFileLimitBytes = 5 * 1024 * 1024, long VersionTotalLimitBytes = 100L * 1024 * 1024)
{
    internal const int MinimumTabRows = 1;
    internal const int DefaultWorkspaceHistoryLimit = 10;
    internal const int MaximumWorkspaceHistoryLimit = 200;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; init; }
    public string Theme { get; init; } = "focus";
    public string EditorFont { get; init; } = "default";
    public bool SmoothCaret { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GlassEnabled { get; init; }
    public int GlassIntensity { get; init; }
    public bool FileVersionsEnabled { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? VersionExcludedPaths { get; init; }

    internal bool SavesVersionsFor(string path) => FileVersionsEnabled &&
        VersionExcludedPaths?.Contains(path, FilePathIdentity.Comparer) != true;

    public bool ShowDraftLineCount { get; init; } = true;
    public bool CreateDraftOnExternalRefresh { get; init; } = true;
    public int MaxTabRows { get; init; } = MinimumTabRows;
    public bool CloseTabOnDoubleClick { get; init; } = true;
    public bool ShowTabSplitButtons { get; init; } = true;
    public bool AutoCheckUpdates { get; init; } = true;
    public bool AutoCheckUpdatesChoiceMade { get; init; }
    public bool UseUpdateMirror { get; init; } = true;
    public bool? OpenLargeFilesAsLog { get; init; }
    public int ArchiveClosedDraftAfterMinutes { get; init; } = 300;
    public int ArchivedDraftRetentionDays { get; init; } = 30;
    public bool ShowArchivedDrafts { get; init; } = true;
    public bool ShowToolbar { get; init; }
    public bool CollectStatistics { get; init; }
    public bool ShowWhitespace { get; init; }
    public bool WhitespaceOnlyInSelection { get; init; }
    public bool? WordWrap { get; init; }
    public double? FontSize { get; init; }
    public WorkspaceStartupMode WorkspaceStartupMode { get; init; } = WorkspaceStartupMode.LastUsed;
    public string? StartupWorkspaceId { get; init; }
    public int WorkspaceHistoryLimit { get; init; } = DefaultWorkspaceHistoryLimit;
}
internal sealed record RecentFileEntry(
    string Path,
    TextEncodingKind? Encoding,
    bool ViewAsLog = false,
    int SelectionStart = 0,
    int SelectionLength = 0,
    long? LogOffset = null,
    long? LineCount = null,
    long? LastWorkedMs = null,
    bool Reversed = false,
    double ScrollX = 0,
    double ScrollY = 0,
    bool JsonValidationDisabled = false,
    LogTabState? Log = null,
    bool SelectionUsesUtf8 = false)
{
    // An ordinary editor has no log bookmark. Keep the saved extent separate
    // so recording a file revision never changes how Recent opens the file.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavedFileRevision? SavedRevision { get; init; }
}
internal sealed record SavedFileRevision(LogFileIdentity Identity, long Size, int[] Digest);
public sealed record VersionSnapshot(string Id, string Path, long CapturedMillis, long Bytes, string Sha256, TextEncodingKind? Encoding)
{
    [JsonIgnore]
    internal bool IsLegacy { get; init; }
}

internal sealed record SearchHistoryEntry(string? Path, string Pattern, bool IsRegex, bool MatchCase, bool WholeWord,
    Guid? DraftId = null, Guid? SeriesId = null)
{
    // Keep ownership even when an all-tabs search has no file or draft scope.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? OriginTabId { get; init; }

    internal bool IsFor(string? path, Guid? draftId) =>
        DraftId == draftId && string.Equals(Path, path, StringComparison.OrdinalIgnoreCase);
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SessionState))]
[JsonSerializable(typeof(DraftArchiveIndex))]
[JsonSerializable(typeof(LogTabState))]
[JsonSerializable(typeof(UserSettings))]
[JsonSerializable(typeof(UsageTotals))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<SearchHistoryEntry>))]
[JsonSerializable(typeof(List<RecentFileEntry>))]
[JsonSerializable(typeof(List<VersionSnapshot>))]
internal partial class StorageJsonContext : JsonSerializerContext { }
