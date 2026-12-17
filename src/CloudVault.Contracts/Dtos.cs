using CloudVault.Core.Domain.Config;

namespace CloudVault.Contracts;

public sealed record CoreStatus(string? MountLetter, bool GlobalPaused, string Version, IReadOnlyList<string> Warnings, string CacheDirectory, int OpsRunning, int OpsQueued, int OpsFailed, int Conflicts, bool Crawling, double UploadBytesPerSec, double DownloadBytesPerSec);

public sealed record AccountInfo(string AccountId, string Label, string Email, string State, bool Paused, long QuotaLimit, long QuotaUsage, long QuotaDrive, long QuotaTrash, long UploadedTodayBytes, long UploadBudgetBytes, long ResetsInSeconds, int OpsQueued, int OpsRunning, int OpsFailed, string? LastError);

public sealed record QueueItem(long OpId, string AccountId, string Kind, string State, string Path, long BytesTotal, long BytesDone, int Attempts, string? LastError, long CreatedAt);
public sealed record QueuePage(IReadOnlyList<QueueItem> Items, int Total);

public sealed record HistoryItem(long Id, string? AccountId, long Timestamp, string Kind, string? Path, long Bytes, string Result, string? Message);
public sealed record HistoryPage(IReadOnlyList<HistoryItem> Items, int Total);

public sealed record CacheStats(string Directory, long MaxBytes, long UsedBytes, long PinnedBytes, long StagingBytes, long FreeDiskBytes, long CacheFilesCount);

public sealed record PinInfo(long PinId, long ItemId, string Path, bool Recursive, long BytesTotal, long BytesCached, long CreatedAt);
public sealed record PathStatus(bool Exists, bool IsFolder, bool Pinned, bool Dirty, double CachedFraction, string? AccountId);

public enum ConflictChoice { KeepMine, KeepTheirs, KeepBoth }
public sealed record ConflictInfo(long ConflictId, long ItemId, string Path, string Reason, long DetectedAt, string? ConflictCopyPath);
public sealed record RecoveredFile(string Name, string Path, long Bytes, long Modified);

public sealed record TrashEntry(string DriveId, string Name, long Size, long? TrashedTime, bool IsFolder);
public sealed record TrashPage(IReadOnlyList<TrashEntry> Items, string? NextPageToken);
public sealed record DeletePreview(string Token, IReadOnlyList<string> Names, long TotalBytes, int ExpiresInSeconds);
public sealed record DisconnectPreview(string AccountId, string Label, int UnsentFiles, long UnsentBytes, IReadOnlyList<string> UnsentNames, long CachedBytes);

public sealed record SettingsResult(IReadOnlyList<string> Warnings, bool RestartRequired);
public sealed record CacheLocationCheck(bool Ok, string? Message, long FreeBytes, long MaxAllowedGb);

/// <summary>Which ways of signing in this build offers: CloudVault's built-in Google sign-in, and/or a client the user imported.</summary>
public sealed record SignInOptions(bool BuiltInAvailable, bool OwnClientImported);

public sealed record AddAccountProgress(string FlowId, string Stage, string? Email, long Items, bool Done, string? Error);
public sealed record NotificationInfo(string Level, string Title, string Body, string? Action);

public sealed record PinPreview(long BytesToDownload, long FreeBytesAvailable, bool Allowed, string? Message);

public sealed record MoveSummary(int Files, int Folders, long Bytes, int Skipped, IReadOnlyList<string> SkippedNames);
