using CloudVault.Core.Domain.Accounts;
using Xunit;
namespace CloudVault.Domain.Tests;

public class AccountHealthTests
{
    private DateTimeOffset _now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
    private AccountHealth H(AccountState s = AccountState.Active) => new(s, () => _now);

    [Fact] public void Network_loss_goes_offline_and_probes_back_off_from_30s_to_5min()
    {
        var h = H(); h.OnNetworkFailure();
        Assert.Equal(AccountState.Offline, h.State); Assert.Equal(TimeSpan.FromSeconds(30), h.CurrentProbeInterval);
        Assert.False(h.ShouldAttemptNetwork());
        _now = _now.AddSeconds(31); Assert.True(h.ShouldAttemptNetwork());
        var seen = new List<double>();
        for (var i = 0; i < 6; i++) { h.OnNetworkFailure(); seen.Add(h.CurrentProbeInterval.TotalSeconds); }
        Assert.Equal([60.0, 120, 240, 300, 300, 300], seen);
    }

    [Fact] public void Success_after_offline_returns_to_active_and_resets_backoff()
    {
        var h = H(); h.OnNetworkFailure(); h.OnNetworkFailure();
        Assert.Equal(AccountState.Active, h.OnSuccess()); Assert.Equal(TimeSpan.FromSeconds(30), h.CurrentProbeInterval);
    }

    [Fact] public void Rejected_token_means_auth_required_and_no_network_attempts_ever()
    {
        var h = H(); h.OnAuthRejected();
        Assert.Equal(AccountState.AuthRequired, h.State);
        _now = _now.AddDays(1); Assert.False(h.ShouldAttemptNetwork());
        h.OnNetworkFailure(); h.OnSuccess();                     // neither changes it: only re-auth does
        Assert.Equal(AccountState.AuthRequired, h.State);
        Assert.Equal(AccountState.Active, h.OnReauthenticated());
    }

    [Fact] public void Ten_unexpected_failures_in_a_row_make_error_but_a_success_resets_the_count()
    {
        var h = H();
        for (var i = 0; i < 9; i++) h.OnUnexpectedFailure();
        Assert.Equal(AccountState.Active, h.State);
        h.OnSuccess();
        for (var i = 0; i < 9; i++) h.OnUnexpectedFailure();
        Assert.Equal(AccountState.Active, h.State);
        Assert.Equal(AccountState.Error, h.OnUnexpectedFailure());
        Assert.False(h.ShouldAttemptNetwork());
        _now = _now.AddMinutes(5); Assert.True(h.ShouldAttemptNetwork());
    }

    [Fact] public void Accounts_are_independent()
    {
        var a = H(); var b = H();
        a.OnAuthRejected();
        Assert.Equal(AccountState.Active, b.State); Assert.True(b.ShouldAttemptNetwork());
    }

    [Theory]
    [InlineData(AccountState.Adding, AccountState.Crawling, true)]
    [InlineData(AccountState.Crawling, AccountState.Active, true)]
    [InlineData(AccountState.Active, AccountState.Offline, true)]
    [InlineData(AccountState.AuthRequired, AccountState.Offline, false)]
    [InlineData(AccountState.Disconnecting, AccountState.Active, false)]
    [InlineData(AccountState.Active, AccountState.Adding, false)]
    public void Transition_rules(AccountState from, AccountState to, bool ok) => Assert.Equal(ok, AccountStates.CanMove(from, to));

    [Fact] public void Db_names_round_trip_and_visibility_matches_the_spec()
    {
        foreach (var s in Enum.GetValues<AccountState>()) Assert.Equal(s, AccountStates.FromDb(AccountStates.ToDb(s)));
        Assert.False(AccountStates.Visible(AccountState.Adding)); Assert.False(AccountStates.Visible(AccountState.Disconnecting));
        Assert.True(AccountStates.Visible(AccountState.AuthRequired));
    }
}
