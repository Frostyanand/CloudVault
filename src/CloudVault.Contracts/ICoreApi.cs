using CloudVault.Core.Domain.Config;

namespace CloudVault.Contracts;

/// <summary>The one API Tray, the shell extension and tools use to talk to Core (spec 19.2).</summary>
public interface ICoreApi
{
    Task<CoreStatus> GetStatusAsync();
    Task<IReadOnlyList<AccountInfo>> GetAccountsAsync();

    Task PauseAllAsync(); Task ResumeAllAsync();
    Task PauseAccountAsync(string accountId); Task ResumeAccountAsync(string accountId);
    Task SyncNowAsync(string? accountId);

    /// <param name="client">"builtin" (CloudVault's shared Google sign-in) or "own" (the OAuth client the user imported).</param>
    Task<string> BeginAddAccountAsync(string client);
    Task<SignInOptions> GetSignInOptionsAsync();
    Task<AddAccountProgress> GetAddAccountProgressAsync(string flowId);
    Task CancelAddAccountAsync(string flowId);
    Task ReauthenticateAsync(string accountId);
    Task<DisconnectPreview> PreviewDisconnectAsync(string accountId);
    Task DisconnectAsync(string accountId, bool discardUnsent);
    Task RenameAccountLabelAsync(string accountId, string label);
    Task ImportOAuthClientAsync(string jsonPath);
    Task<bool> HasOAuthClientAsync();

    Task<QueuePage> GetQueueAsync(string? accountId, string? stateFilter, int skip, int take);
    Task RetryOperationAsync(long opId); Task CancelOperationAsync(long opId);
    Task<HistoryPage> GetHistoryAsync(string? accountId, int skip, int take);

    Task<CacheStats> GetCacheStatsAsync();
    Task<PinPreview> PreviewPinAsync(string windowsPath);
    Task PinAsync(string windowsPath); Task UnpinAsync(string windowsPath);
    Task<IReadOnlyList<PinInfo>> GetPinsAsync();
    Task FreeUpSpaceAsync(string windowsPath);
    Task<PathStatus> GetPathStatusAsync(string windowsPath);

    Task<IReadOnlyList<ConflictInfo>> GetConflictsAsync();
    Task ResolveConflictAsync(long conflictId, ConflictChoice choice);
    Task<IReadOnlyList<RecoveredFile>> GetRecoveredFilesAsync();
    Task<TrashPage> ListTrashAsync(string accountId, string? pageToken);
    Task RestoreFromTrashAsync(string accountId, string driveId);
    Task<DeletePreview> PreviewDeleteForeverAsync(string accountId, IReadOnlyList<string> driveIds);
    Task DeleteForeverAsync(string accountId, IReadOnlyList<string> driveIds, string confirmationToken);
    Task<MoveSummary> MoveToAccountAsync(IReadOnlyList<string> windowsPaths, string targetAccountId, string targetFolderPath);

    Task<CloudVaultConfig> GetSettingsAsync();
    Task<SettingsResult> UpdateSettingsAsync(CloudVaultConfig settings);
    Task<CacheLocationCheck> CheckCacheLocationAsync(string directory);
    Task<string> ExportDiagnosticsAsync();
    Task<bool> GetStartAtLogonAsync();
    Task SetStartAtLogonAsync(bool enabled);
    Task OpenLogsFolderAsync();
    Task ExitCoreAsync();
}

/// <summary>Notifications Core sends to connected clients (spec 19.3). Methods are invoked by JSON-RPC name.</summary>
public interface ICoreEvents
{
    void StatusChanged();
    void AccountChanged(string accountId);
    void TransferProgress(long opId, long bytesDone, long bytesTotal, double bytesPerSec);
    void QueueChanged(string accountId);
    void ConflictDetected();
    void Notification(NotificationInfo info);
}

public static class PipeNames
{
    public static string For(string userSid) => "CloudVault.Core." + userSid;
}
