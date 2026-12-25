using System.Collections.ObjectModel;
using System.Windows.Threading;
using CloudVault.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CloudVault.Tray.Services;

public enum TrayState { Disconnected, Synced, Syncing, Paused, Attention, Offline }

/// <summary>One account row for the flyout and dashboard.</summary>
public sealed partial class AccountVm(AccountInfo info) : ObservableObject
{
    public AccountInfo Info { get; private set; } = info;
    public void Update(AccountInfo i) { Info = i; OnPropertyChanged(string.Empty); }

    public string AccountId => Info.AccountId;
    public string Label => Info.Label;
    public string Email => Info.Email;
    public bool Paused => Info.Paused;
    public bool IsFull => Info.QuotaLimit > 0 && Info.QuotaUsage >= Info.QuotaLimit;
    public bool NeedsSignIn => Info.State == "AUTH_REQUIRED";
    /// <summary>"Sign in again" only matters when Google rejected the sign-in (or the account is stuck in Problem); otherwise it is just noise.</summary>
    public System.Windows.Visibility SignInVisibility => NeedsSignIn || Info.State == "ERROR" ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string Detail => Info.State is "ERROR" or "AUTH_REQUIRED" && !string.IsNullOrWhiteSpace(Info.LastError) ? "Last error: " + Info.LastError : "";
    public System.Windows.Visibility DetailVisibility => Detail.Length > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string StateText => Info.Paused ? "Paused" : Info.State switch
    {
        "ACTIVE" => IsFull ? "Full" : "Up to date", "CRAWLING" => "Indexing", "OFFLINE" => "Offline", "AUTH_REQUIRED" => "Sign in needed",
        "ERROR" => "Problem", "ADDING" => "Adding", _ => Info.State,
    };
    /// <summary>"ok", "busy", "warn", "off" drives the chip colour.</summary>
    public string Tone => Info.Paused ? "off" : Info.State switch
    {
        "ACTIVE" => IsFull ? "warn" : Info.OpsRunning > 0 ? "busy" : "ok", "CRAWLING" => "busy", "OFFLINE" => "off", _ => "warn",
    };
    public string QueueText => Info.OpsRunning + Info.OpsQueued == 0 ? (Info.OpsFailed > 0 ? $"{Info.OpsFailed} failed" : "Nothing waiting") : $"{Info.OpsRunning} running, {Info.OpsQueued} waiting" + (Info.OpsFailed > 0 ? $", {Info.OpsFailed} failed" : "");
    public string UsageText => Info.QuotaLimit == 0 ? "Storage unknown" : $"{Fmt.Bytes(Info.QuotaUsage)} of {Fmt.Bytes(Info.QuotaLimit)} used";
    public string FreeText => Info.QuotaLimit == 0 ? "" : $"{Fmt.Bytes(Math.Max(0, Info.QuotaLimit - Info.QuotaUsage))} free";
    public double DriveFraction => Info.QuotaLimit == 0 ? 0 : (double)Info.QuotaDrive / Info.QuotaLimit;
    public double TrashFraction => Info.QuotaLimit == 0 ? 0 : (double)Info.QuotaTrash / Info.QuotaLimit;
    public double OtherFraction => Info.QuotaLimit == 0 ? 0 : Math.Max(0, (double)(Info.QuotaUsage - Info.QuotaDrive - Info.QuotaTrash) / Info.QuotaLimit);
    public string BreakdownText => $"Drive files {Fmt.Bytes(Info.QuotaDrive)}  ·  Gmail and Photos {Fmt.Bytes(Math.Max(0, Info.QuotaUsage - Info.QuotaDrive - Info.QuotaTrash))}  ·  Trash {Fmt.Bytes(Info.QuotaTrash)}";
    public string UploadedText => $"Uploaded today {Fmt.Bytes(Info.UploadedTodayBytes)} of {Fmt.Bytes(Info.UploadBudgetBytes)}" + (Info.ResetsInSeconds > 0 ? $"  ·  resets in {Fmt.Duration(Info.ResetsInSeconds)}" : "");
}

/// <summary>Everything the windows show, kept current from Core's events (updates are throttled to once per 2 s, spec 20.2).</summary>
public sealed partial class AppState : ObservableObject
{
    private readonly CoreConnection _conn;
    private readonly Dispatcher _ui;
    private DateTime _lastRefresh = DateTime.MinValue; private int _refreshing; private int _again;

    public ObservableCollection<AccountVm> Accounts { get; } = [];
    [ObservableProperty] public partial CoreStatus? Status { get; set; }
    [ObservableProperty] public partial TrayState State { get; set; } = TrayState.Disconnected;
    [ObservableProperty] public partial string Tooltip { get; set; } = "CloudVault — not running";
    [ObservableProperty] public partial bool Connected { get; set; }
    public event Action? Updated;

    public AppState(CoreConnection conn, Dispatcher ui)
    {
        _conn = conn; _ui = ui;
        conn.Connected += () => { _ui.Invoke(() => Connected = true); _ = RefreshAsync(force: true); };
        conn.Disconnected += () => _ui.Invoke(() => { Connected = false; Status = null; Accounts.Clear(); Recompute(); });
        conn.StatusChanged += () => _ = RefreshAsync(false);
        conn.AccountChanged += id => { _ = RefreshAsync(false); };
        conn.QueueChanged += id => { _ = RefreshAsync(false); };
    }

    public async Task RefreshAsync(bool force)
    {
        if (!force && (DateTime.UtcNow - _lastRefresh).TotalSeconds < 2) { Interlocked.Exchange(ref _again, 1); _ = Task.Delay(2100).ContinueWith(_ => { if (Interlocked.Exchange(ref _again, 0) == 1) _ = RefreshAsync(false); }); return; }
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            _lastRefresh = DateTime.UtcNow;
            var status = await _conn.QueryAsync(a => a.GetStatusAsync());
            var accounts = await _conn.QueryAsync(a => a.GetAccountsAsync());
            _ui.Invoke(() => UiTrace.Time("status refresh", () =>
            {
                Status = status;
                foreach (var gone in Accounts.Where(v => accounts.All(a => a.AccountId != v.AccountId)).ToList()) Accounts.Remove(gone);
                foreach (var a in accounts)
                {
                    var vm = Accounts.FirstOrDefault(v => v.AccountId == a.AccountId);
                    if (vm is null) Accounts.Add(new AccountVm(a)); else if (!Equals(vm.Info, a)) vm.Update(a);   // unchanged accounts are left alone
                }
                Recompute();
            }));
        }
        catch (Exception) { /* connection dropped: Disconnected handler resets the view */ }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    private void Recompute()
    {
        var s = Status;
        if (!Connected || s is null) { State = TrayState.Disconnected; Tooltip = "CloudVault — not running. Click to start."; Updated?.Invoke(); return; }
        if (s.GlobalPaused) State = TrayState.Paused;
        else if (Accounts.Count > 0 && Accounts.All(a => a.Info.State == "OFFLINE")) State = TrayState.Offline;
        else if (Accounts.Any(a => a.NeedsSignIn || a.Info.State == "ERROR" || a.IsFull) || s.OpsFailed > 0 || s.Conflicts > 0) State = TrayState.Attention;
        else if (s.OpsRunning > 0 || s.Crawling) State = TrayState.Syncing;
        else State = TrayState.Synced;

                var what = State switch
        {
            TrayState.Paused => "paused", TrayState.Offline => "offline", TrayState.Attention => "needs attention",
            TrayState.Syncing => s.OpsRunning > 0 ? $"{s.OpsRunning} transfer(s){""}" : "indexing", _ => "up to date",
        };
        Tooltip = $"CloudVault — {Accounts.Count} account{(Accounts.Count == 1 ? "" : "s")}, {what}";
        Updated?.Invoke();
    }
}
