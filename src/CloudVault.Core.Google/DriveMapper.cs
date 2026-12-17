using GD = Google.Apis.Drive.v3.Data;
namespace CloudVault.Core.Google;

public static class DriveFields
{
    public const string FileFields =
      "id,name,mimeType,parents,size,md5Checksum,headRevisionId,version,createdTime,modifiedTime," +
      "trashed,explicitlyTrashed,shortcutDetails(targetId,targetMimeType),webViewLink," +
      "capabilities(canEdit,canDownload,canTrash,canRename),ownedByMe,appProperties";
    public const string ListFields = "nextPageToken,incompleteSearch,files(" + FileFields + ")";
    public const string ChangeFields = "nextPageToken,newStartPageToken,changes(changeType,removed,fileId,time,file(" + FileFields + "))";
    public const string AboutFields = "user(emailAddress,permissionId,displayName),storageQuota(limit,usage,usageInDrive,usageInDriveTrash)";
}

internal static class DriveMapper
{
    public static DriveFile Map(GD.File f)
    {
        string? cvop = null;
        f.AppProperties?.TryGetValue("cvop", out cvop);
        return new DriveFile(
            f.Id, f.Name ?? "", f.MimeType ?? "application/octet-stream", (IReadOnlyList<string>?)f.Parents?.ToList() ?? [],
            f.Size ?? 0, f.Md5Checksum, f.HeadRevisionId, f.Version,
            f.CreatedTimeDateTimeOffset, f.ModifiedTimeDateTimeOffset, f.Trashed ?? false,
            f.ShortcutDetails?.TargetId, f.WebViewLink,
            f.Capabilities?.CanEdit ?? true, f.Capabilities?.CanDownload ?? true, cvop);
    }
}
