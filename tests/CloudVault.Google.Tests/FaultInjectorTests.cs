using CloudVault.Core.Google;
using Xunit;
namespace CloudVault.Google.Tests;

public sealed class FaultInjectorTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "fault-" + Guid.NewGuid().ToString("N") + ".txt");
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public void Dispose() { try { File.Delete(_file); } catch { } }
    private FaultInjector Make() => new(_file, () => _now);
    private static HttpRequestMessage Get() => new(HttpMethod.Get, "https://www.googleapis.com/drive/v3/files");

    [Theory] [InlineData("offline", FaultMode.Offline)] [InlineData(" 429\r\n", FaultMode.RateLimit)] [InlineData("500x5", FaultMode.ServerErrorEvery5)]
    [InlineData("410", FaultMode.SessionExpired)] [InlineData("revoked", FaultMode.Revoked)] [InlineData("full", FaultMode.AccountFull)] [InlineData("none", FaultMode.None)] [InlineData("garbage", FaultMode.None)] [InlineData(null, FaultMode.None)]
    public void Modes_parse(string? text, FaultMode want) => Assert.Equal(want, FaultInjector.Parse(text));

    [Fact] public void No_file_means_no_faults() => Assert.Null(Make().Intercept(Get()));

    [Fact] public void Offline_throws_a_network_error()
    {
        File.WriteAllText(_file, "offline");
        Assert.Throws<HttpRequestException>(() => Make().Intercept(Get()));
    }

    [Fact] public void Rate_limit_returns_429_with_retry_after()
    {
        File.WriteAllText(_file, "429");
        var r = Make().Intercept(Get())!; Assert.Equal(429, (int)r.StatusCode); Assert.Equal(TimeSpan.FromSeconds(1), r.Headers.RetryAfter!.Delta);
    }

    [Fact] public void Every_fifth_request_gets_a_500()
    {
        File.WriteAllText(_file, "500x5"); var f = Make();
        var codes = Enumerable.Range(0, 10).Select(_ => f.Intercept(Get())?.StatusCode).ToList();
        Assert.Equal(2, codes.Count(c => c is System.Net.HttpStatusCode.InternalServerError)); Assert.NotNull(codes[4]); Assert.NotNull(codes[9]);
    }

    [Fact] public void Session_expiry_only_hits_upload_session_puts()
    {
        File.WriteAllText(_file, "410"); var f = Make();
        Assert.Null(f.Intercept(Get()));
        Assert.Equal(410, (int)f.Intercept(new HttpRequestMessage(HttpMethod.Put, "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=abc"))!.StatusCode);
    }

    [Fact] public async Task Revoked_rejects_the_token_refresh_and_every_api_call()
    {
        File.WriteAllText(_file, "revoked"); var f = Make();
        var tok = f.Intercept(new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token"))!;
        Assert.Equal(400, (int)tok.StatusCode); Assert.Contains("invalid_grant", await tok.Content.ReadAsStringAsync());
        Assert.Equal(401, (int)f.Intercept(Get())!.StatusCode);
    }

    [Fact] public async Task Account_full_rejects_only_upload_session_starts()
    {
        File.WriteAllText(_file, "full"); var f = Make();
        Assert.Null(f.Intercept(Get()));
        var start = f.Intercept(new HttpRequestMessage(HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable"))!;
        Assert.Equal(403, (int)start.StatusCode); Assert.Contains("storageQuotaExceeded", await start.Content.ReadAsStringAsync());
    }

    [Fact] public void The_mode_file_is_reread_after_a_second_so_tests_can_switch_modes()
    {
        var f = Make(); File.WriteAllText(_file, "offline");
        Assert.Throws<HttpRequestException>(() => f.Intercept(Get()));
        File.WriteAllText(_file, "none"); _now = _now.AddSeconds(2);
        Assert.Null(f.Intercept(Get()));
    }
}
