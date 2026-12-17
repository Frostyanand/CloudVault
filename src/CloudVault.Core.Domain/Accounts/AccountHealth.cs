namespace CloudVault.Core.Domain.Accounts;

public enum AccountState { Adding, Crawling, Active, Offline, AuthRequired, Error, Disconnecting }

public static class AccountStates
{
    public static string ToDb(AccountState s) => s switch
    {
        AccountState.Adding => "ADDING", AccountState.Crawling => "CRAWLING", AccountState.Active => "ACTIVE", AccountState.Offline => "OFFLINE",
        AccountState.AuthRequired => "AUTH_REQUIRED", AccountState.Error => "ERROR", AccountState.Disconnecting => "DISCONNECTING", _ => throw new ArgumentOutOfRangeException(nameof(s)),
    };
    public static AccountState FromDb(string s) => Enum.GetValues<AccountState>().First(x => ToDb(x) == s);

    /// <summary>Spec section 8 state table. DISCONNECTING is terminal.</summary>
    public static bool CanMove(AccountState from, AccountState to) => from != to && from switch
    {
        AccountState.Adding => to is AccountState.Crawling or AccountState.Disconnecting,
        AccountState.Crawling => to is not AccountState.Adding,
        AccountState.Active => to is not AccountState.Adding,
        AccountState.Offline => to is not AccountState.Adding,
        AccountState.AuthRequired => to is AccountState.Active or AccountState.Crawling or AccountState.Disconnecting,
        AccountState.Error => to is AccountState.Active or AccountState.Offline or AccountState.AuthRequired or AccountState.Disconnecting or AccountState.Crawling,
        _ => false,
    };

    /// <summary>Folder visible on the drive? (ADDING and DISCONNECTING hide it.)</summary>
    public static bool Visible(AccountState s) => s is not (AccountState.Adding or AccountState.Disconnecting);
}

/// <summary>
/// Tracks one account's health (spec 8): offline probing 30 s backing off to 5 min, ERROR after 10 unexpected failures in a row,
/// AUTH_REQUIRED on a rejected refresh token with no retry loop. One instance per account: failures never touch another account.
/// </summary>
public sealed class AccountHealth(AccountState initial, Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan ProbeMin = TimeSpan.FromSeconds(30), ProbeMax = TimeSpan.FromMinutes(5);
    public const int ErrorThreshold = 10;

    private int _unexpected;
    private TimeSpan _probe = ProbeMin;
    private DateTimeOffset _nextProbe;

    public AccountState State { get; private set; } = initial;

    public AccountState OnSuccess()
    {
        _unexpected = 0; _probe = ProbeMin;
        if (State is AccountState.Offline or AccountState.Error) State = AccountState.Active;
        return State;
    }

    public AccountState OnNetworkFailure()
    {
        if (State is AccountState.AuthRequired or AccountState.Disconnecting or AccountState.Adding) return State;
        if (State != AccountState.Offline) { State = AccountState.Offline; _probe = ProbeMin; }
        else _probe = TimeSpan.FromTicks(Math.Min(ProbeMax.Ticks, _probe.Ticks * 2));
        _nextProbe = clock() + _probe;
        return State;
    }

    public AccountState OnAuthRejected() { if (State != AccountState.Disconnecting) State = AccountState.AuthRequired; return State; }

    public AccountState OnUnexpectedFailure()
    {
        if (State is AccountState.AuthRequired or AccountState.Disconnecting) return State;
        if (++_unexpected >= ErrorThreshold) { State = AccountState.Error; _nextProbe = clock() + ProbeMax; }
        return State;
    }

    public AccountState OnReauthenticated() { _unexpected = 0; _probe = ProbeMin; if (State == AccountState.AuthRequired) State = AccountState.Active; return State; }

    /// <summary>May network work run now? ACTIVE/CRAWLING yes; OFFLINE/ERROR only when the next probe is due; AUTH_REQUIRED never.</summary>
    public bool ShouldAttemptNetwork() => State switch
    {
        AccountState.Active or AccountState.Crawling => true,
        AccountState.Offline or AccountState.Error => clock() >= _nextProbe,
        _ => false,
    };

    public TimeSpan CurrentProbeInterval => _probe;
}
