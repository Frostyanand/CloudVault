using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudVault.Core.Domain.Config;

public sealed class MountConfig { public string DriveLetter { get; set; } = "Z:"; public string[] FallbackLetters { get; set; } = ["Y:", "X:", "W:"]; public string VolumeLabel { get; set; } = "CloudVault"; }
public sealed class TrayConfig { public string LeftClick { get; set; } = "openFlyout"; public bool StartAtLogon { get; set; } = true; }
public sealed class PauseConfig { public bool BlocksReads { get; set; } }
public sealed class SyncConfig { public int PollSeconds { get; set; } = 45; public int PollAfterOwnOpSeconds { get; set; } = 3; public int QuotaRefreshMinutes { get; set; } = 10; public PauseConfig Pause { get; set; } = new(); }
public sealed class ApiConfig { public double RequestsPerSecond { get; set; } = 8; public int Burst { get; set; } = 10; public int MetadataConcurrency { get; set; } = 4; public int DownloadStreamsPerAccount { get; set; } = 8; public int UploadConcurrency { get; set; } = 2; public int MaxBackoffSeconds { get; set; } = 64; }
public sealed class CacheConfig
{
    public string Directory { get; set; } = @"%LOCALAPPDATA%\CloudVault\cache";
    public double MaxSizeGb { get; set; } = 100; public double MinFreeDiskGb { get; set; } = 30; public int MaxAgeDays { get; set; }
    /// <summary>After an upload finishes, the cache may keep the file so opening it again needs no download. Off: the staging copy is deleted right away.</summary>
    public bool KeepFinishedUploads { get; set; } = true;
    public int BlockSizeKb { get; set; } = 1024; public int ReadAheadMb { get; set; } = 32; public int InitialChunkMb { get; set; } = 16; public int MaxChunkMb { get; set; } = 256;
    public int StreamsPerFile { get; set; } = 4; public int SmallFileMb { get; set; } = 8;
}
public sealed class UploadConfig
{
    public int ChunkMb { get; set; } = 64; public int DebounceSeconds { get; set; } = 5; public int OpenFileSnapshotMinutes { get; set; } = 10; public double DailyBudgetGb { get; set; } = 740;
    public string[] TempPatterns { get; set; } = ["~$*", "~*.tmp", "*.tmp", ".~lock.*#", "*.swp", "*.swx", "*.crdownload", "*.part", "*.partial", "*.!ut"];
    public string[] NeverCreate { get; set; } = ["Thumbs.db", "desktop.ini", "ehthumbs.db"];
}
public sealed class SafeSaveConfig { public int HoldWindowSeconds { get; set; } = 10; public int OrphanTempSeconds { get; set; } = 60; }
public sealed class MoveGuardConfig { public int WindowSeconds { get; set; } = 120; }
public sealed class BandwidthConfig { public int UploadKBps { get; set; } public int DownloadKBps { get; set; } public int BackgroundDownloadKBps { get; set; } }
public sealed class AttributesConfig { public bool MarkUncachedOffline { get; set; } = true; public bool UseRecallOnDataAccess { get; set; } }
public sealed class LoggingConfig { public string Level { get; set; } = "Information"; public int RetainDays { get; set; } = 14; }
public sealed class UpdatesConfig { public bool CheckDaily { get; set; } = true; public bool AutoInstall { get; set; } = true; public string Repository { get; set; } = "Frostyanand/CloudVault"; }

/// <summary>All tunables (spec 24). Missing keys keep defaults; invalid values fall back to the default with a warning.</summary>
public sealed class CloudVaultConfig
{
    public MountConfig Mount { get; set; } = new();
    public TrayConfig Tray { get; set; } = new();
    public SyncConfig Sync { get; set; } = new();
    public ApiConfig Api { get; set; } = new();
    public CacheConfig Cache { get; set; } = new();
    public UploadConfig Upload { get; set; } = new();
    public SafeSaveConfig SafeSave { get; set; } = new();
    public MoveGuardConfig MoveGuard { get; set; } = new();
    public BandwidthConfig Bandwidth { get; set; } = new();
    public AttributesConfig Attributes { get; set; } = new();
    public LoggingConfig Logging { get; set; } = new();
    public UpdatesConfig Updates { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Parse and validate. Never throws: bad JSON yields defaults and a warning.</summary>
    public static CloudVaultConfig Parse(string? json, out List<string> warnings, Func<string, string>? expandEnv = null)
    {
        warnings = [];
        CloudVaultConfig cfg;
        try { cfg = string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<CloudVaultConfig>(json, Json) ?? new(); }
        catch (JsonException e) { warnings.Add($"config.json is not valid JSON ({e.Message}); using defaults"); cfg = new(); }
        cfg.Normalize(warnings, expandEnv ?? Environment.ExpandEnvironmentVariables);
        return cfg;
    }

    private void Normalize(List<string> w, Func<string, string> expand)
    {
        var d = new CloudVaultConfig();
        static bool Letter(string? s) => s is { Length: 2 } && char.IsAsciiLetter(s[0]) && s[1] == ':';
        void Int(ref int v, int def, int min, int max, string name) { if (v < min || v > max) { w.Add($"{name}={v} is out of range {min}..{max}; using {def}"); v = def; } }
        void Dbl(ref double v, double def, double min, double max, string name) { if (double.IsNaN(v) || v < min || v > max) { w.Add($"{name}={v} is out of range {min}..{max}; using {def}"); v = def; } }

        if (!Letter(Mount.DriveLetter)) { w.Add($"mount.driveLetter '{Mount.DriveLetter}' invalid; using Z:"); Mount.DriveLetter = d.Mount.DriveLetter; }
        Mount.FallbackLetters = (Mount.FallbackLetters ?? []).Where(Letter).ToArray();
        if (string.IsNullOrWhiteSpace(Mount.VolumeLabel) || Mount.VolumeLabel.Length > 32) { w.Add("mount.volumeLabel invalid; using CloudVault"); Mount.VolumeLabel = d.Mount.VolumeLabel; }
        if (Tray.LeftClick is not ("togglePause" or "openFlyout")) { w.Add($"tray.leftClick '{Tray.LeftClick}' invalid; using openFlyout"); Tray.LeftClick = d.Tray.LeftClick; }
        var ps = Sync.PollSeconds; Int(ref ps, 45, 10, 3600, "sync.pollSeconds"); Sync.PollSeconds = ps;
        var po = Sync.PollAfterOwnOpSeconds; Int(ref po, 3, 1, 60, "sync.pollAfterOwnOpSeconds"); Sync.PollAfterOwnOpSeconds = po;
        var q = Sync.QuotaRefreshMinutes; Int(ref q, 10, 1, 1440, "sync.quotaRefreshMinutes"); Sync.QuotaRefreshMinutes = q;

        var rps = Api.RequestsPerSecond; Dbl(ref rps, 8, 1, 50, "api.requestsPerSecond"); Api.RequestsPerSecond = rps;
        var b = Api.Burst; Int(ref b, 10, 1, 100, "api.burst"); Api.Burst = b;
        var mc = Api.MetadataConcurrency; Int(ref mc, 4, 1, 32, "api.metadataConcurrency"); Api.MetadataConcurrency = mc;
        var ds = Api.DownloadStreamsPerAccount; Int(ref ds, 8, 1, 64, "api.downloadStreamsPerAccount"); Api.DownloadStreamsPerAccount = ds;
        var uc = Api.UploadConcurrency; Int(ref uc, 2, 1, 16, "api.uploadConcurrency"); Api.UploadConcurrency = uc;
        var mb = Api.MaxBackoffSeconds; Int(ref mb, 64, 4, 600, "api.maxBackoffSeconds"); Api.MaxBackoffSeconds = mb;

        if (string.IsNullOrWhiteSpace(Cache.Directory)) { w.Add("cache.directory empty; using default"); Cache.Directory = d.Cache.Directory; }
        Cache.Directory = expand(Cache.Directory);
        var cs = Cache.MaxSizeGb; Dbl(ref cs, 100, 1, 1_000_000, "cache.maxSizeGb"); Cache.MaxSizeGb = cs;
        var cf = Cache.MinFreeDiskGb; Dbl(ref cf, 30, 0, 1_000_000, "cache.minFreeDiskGb"); Cache.MinFreeDiskGb = cf;
        var ma = Cache.MaxAgeDays; Int(ref ma, 0, 0, 3650, "cache.maxAgeDays"); Cache.MaxAgeDays = ma;
        if (Cache.BlockSizeKb != 1024) { w.Add("cache.blockSizeKb must be 1024 in v1; using 1024"); Cache.BlockSizeKb = 1024; }
        var ra = Cache.ReadAheadMb; Int(ref ra, 32, 0, 256, "cache.readAheadMb"); Cache.ReadAheadMb = ra;
        var ic = Cache.InitialChunkMb; Int(ref ic, 16, 1, 256, "cache.initialChunkMb"); Cache.InitialChunkMb = ic;
        var mx = Cache.MaxChunkMb; Int(ref mx, 256, 1, 1024, "cache.maxChunkMb"); Cache.MaxChunkMb = Math.Max(mx, Cache.InitialChunkMb);
        var sf = Cache.StreamsPerFile; Int(ref sf, 4, 1, 16, "cache.streamsPerFile"); Cache.StreamsPerFile = sf;
        var sm = Cache.SmallFileMb; Int(ref sm, 8, 0, 256, "cache.smallFileMb"); Cache.SmallFileMb = sm;

        var uch = Upload.ChunkMb; Int(ref uch, 64, 8, 256, "upload.chunkMb"); Upload.ChunkMb = uch;
        var deb = Upload.DebounceSeconds; Int(ref deb, 5, 1, 300, "upload.debounceSeconds"); Upload.DebounceSeconds = deb;
        var snap = Upload.OpenFileSnapshotMinutes; Int(ref snap, 10, 1, 1440, "upload.openFileSnapshotMinutes"); Upload.OpenFileSnapshotMinutes = snap;
        var bud = Upload.DailyBudgetGb; Dbl(ref bud, 740, 1, 750, "upload.dailyBudgetGb"); Upload.DailyBudgetGb = bud;
        Upload.TempPatterns ??= d.Upload.TempPatterns; Upload.NeverCreate ??= d.Upload.NeverCreate;
        var hw = SafeSave.HoldWindowSeconds; Int(ref hw, 10, 1, 120, "safeSave.holdWindowSeconds"); SafeSave.HoldWindowSeconds = hw;
        var os = SafeSave.OrphanTempSeconds; Int(ref os, 60, 5, 3600, "safeSave.orphanTempSeconds"); SafeSave.OrphanTempSeconds = os;
        var mg = MoveGuard.WindowSeconds; Int(ref mg, 120, 10, 3600, "moveGuard.windowSeconds"); MoveGuard.WindowSeconds = mg;
        foreach (var (name, v) in new[] { ("bandwidth.uploadKBps", Bandwidth.UploadKBps), ("bandwidth.downloadKBps", Bandwidth.DownloadKBps), ("bandwidth.backgroundDownloadKBps", Bandwidth.BackgroundDownloadKBps) })
            if (v < 0) { w.Add($"{name} cannot be negative; using 0 (unlimited)"); }
        Bandwidth.UploadKBps = Math.Max(0, Bandwidth.UploadKBps); Bandwidth.DownloadKBps = Math.Max(0, Bandwidth.DownloadKBps); Bandwidth.BackgroundDownloadKBps = Math.Max(0, Bandwidth.BackgroundDownloadKBps);
        if (Logging.Level is not ("Verbose" or "Debug" or "Information" or "Warning" or "Error" or "Fatal")) { w.Add($"logging.level '{Logging.Level}' invalid; using Information"); Logging.Level = "Information"; }
        var rd = Logging.RetainDays; Int(ref rd, 14, 1, 365, "logging.retainDays"); Logging.RetainDays = rd;
    }
}
