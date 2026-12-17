namespace CloudVault.Core.Google;

public sealed record DriveFile(
    string Id, string Name, string MimeType, IReadOnlyList<string> Parents,
    long Size, string? Md5, string? HeadRevisionId, long? Version,
    DateTimeOffset? CreatedTime, DateTimeOffset? ModifiedTime, bool Trashed,
    string? ShortcutTargetId, string? WebViewLink, bool CanEdit, bool CanDownload, string? AppPropertyCvop)
{
    public bool IsFolder => MimeType == "application/vnd.google-apps.folder";
}

public sealed record AboutInfo(string Email, string PermissionId, string DisplayName, long Limit, long Usage, long UsageInDrive, long UsageInDriveTrash);
public sealed record FilePage(IReadOnlyList<DriveFile> Files, string? NextPageToken);
public sealed record ChangeItem(string FileId, bool Removed, DriveFile? File, DateTimeOffset Time);
public sealed record ChangePage(IReadOnlyList<ChangeItem> Changes, string? NextPageToken, string? NewStartPageToken);
public sealed record MetadataPatch(string? Name = null, string? AddParent = null, string? RemoveParent = null, bool? Trashed = null, DateTimeOffset? ModifiedTime = null);
public sealed record UploadTarget(string? FileId, string? ParentId, string Name, string MimeType, DateTimeOffset? ModifiedTime, string IdempotencyKey);
public sealed record UploadProgress(bool Complete, long? NextOffset, DriveFile? File);

/// <summary>The only way code talks to Google (spec 9). One instance per account.</summary>
public interface IDriveGateway
{
    Task<AboutInfo> GetAboutAsync(CancellationToken ct);
    Task<DriveFile> GetFileAsync(string fileId, CancellationToken ct);
    Task<FilePage> ListAllFilesAsync(string? pageToken, CancellationToken ct);
    Task<string> GetStartPageTokenAsync(CancellationToken ct);
    Task<ChangePage> ListChangesAsync(string pageToken, CancellationToken ct);
    Task<DriveFile> CreateFolderAsync(string parentId, string name, string idemKey, CancellationToken ct);
    Task<DriveFile> UpdateMetadataAsync(string fileId, MetadataPatch patch, CancellationToken ct);
    Task<Stream> OpenRangeAsync(string fileId, long offset, long? length, CancellationToken ct);
    Task<Uri> StartResumableUploadAsync(UploadTarget target, long size, CancellationToken ct);
    Task<UploadProgress> UploadChunkAsync(Uri session, Stream data, long offset, long size, CancellationToken ct);
    Task<long?> QueryUploadOffsetAsync(Uri session, long size, CancellationToken ct);
    Task<IReadOnlyList<DriveFile>> FindByAppPropertyAsync(string key, string value, CancellationToken ct);
}
