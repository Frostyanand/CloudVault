using CloudVault.Core.Google;
using Xunit;
namespace CloudVault.Google.Tests;

public class TokenBucketTests
{
    private DateTimeOffset _now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);

    [Fact] public void Burst_of_10_is_free_then_calls_are_spaced_at_8_per_second()
    {
        var b = new TokenBucket(8, 10, () => _now);
        for (var i = 0; i < 10; i++) Assert.Equal(TimeSpan.Zero, b.Reserve());
        Assert.Equal(1.0 / 8, b.Reserve().TotalSeconds, 3);
        Assert.Equal(2.0 / 8, b.Reserve().TotalSeconds, 3);
    }

    [Fact] public void Tokens_refill_over_time()
    {
        var b = new TokenBucket(8, 10, () => _now);
        for (var i = 0; i < 10; i++) b.Reserve();
        _now = _now.AddSeconds(1);
        Assert.Equal(TimeSpan.Zero, b.Reserve());
    }

    [Fact] public void Rate_limit_halves_rate_for_60s_then_recovers_one_per_10s()
    {
        var b = new TokenBucket(8, 10, () => _now);
        b.OnRateLimited();
        Assert.Equal(4, b.CurrentRate);
        _now = _now.AddSeconds(59); Assert.Equal(4, b.CurrentRate);
        _now = _now.AddSeconds(1);  Assert.Equal(4, b.CurrentRate);
        _now = _now.AddSeconds(10); Assert.Equal(5, b.CurrentRate);
        _now = _now.AddSeconds(30); Assert.Equal(8, b.CurrentRate);
        _now = _now.AddSeconds(100); Assert.Equal(8, b.CurrentRate);
    }
}

public class AllowedHostsTests
{
    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(new HttpResponseMessage());
    }

    [Theory]
    [InlineData("https://www.googleapis.com/drive/v3/files")]
    [InlineData("https://oauth2.googleapis.com/token")]
    [InlineData("https://api.github.com/repos/x/y/releases")]
    public async Task Allowed(string url)
    {
        using var c = new HttpClient(new AllowedHostsHandler(new Ok()));
        Assert.NotNull(await c.GetAsync(url));
    }

    [Theory]
    [InlineData("https://evil.example.com/")]
    [InlineData("http://www.googleapis.com/insecure")]
    [InlineData("https://www.googleapis.com.evil.com/")]
    public async Task Blocked(string url)
    {
        using var c = new HttpClient(new AllowedHostsHandler(new Ok()));
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetAsync(url));
    }
}

public class SecretRedactorTests
{
    [Theory]
    [InlineData("token ya29.a0AfH6SMBx-1_2.3 end")]
    [InlineData("refresh 1//0gAbCdEf-gh_ij end")]
    [InlineData("Authorization: Bearer abc.DEF-123")]
    [InlineData("GET /x?access_token=SECRET123&alt=media")]
    [InlineData("redirect ?code=4/0AXYZ&state=1")]
    [InlineData("{\"refresh_token\":\"SECRETVALUE\",\"x\":1}")]
    [InlineData("client_secret=GOCSPX-abcdef")]
    public void Secrets_never_survive(string input)
    {
        var o = SecretRedactor.Redact(input);
        foreach (var s in new[] { "ya29.", "1//0g", "abc.DEF-123", "SECRET123", "4/0AXYZ", "SECRETVALUE", "GOCSPX" })
            Assert.DoesNotContain(s, o);
        Assert.Contains(SecretRedactor.Mask, o);
    }

    [Fact] public void Harmless_text_unchanged() => Assert.Equal("op 12 UPLOAD_NEW done", SecretRedactor.Redact("op 12 UPLOAD_NEW done"));

    [Theory] [InlineData("AccessToken", true)] [InlineData("clientSecret", true)] [InlineData("Authorization", true)] [InlineData("code", true)] [InlineData("itemId", false)]
    public void Sensitive_property_names(string n, bool expected) => Assert.Equal(expected, SecretRedactor.IsSensitiveKey(n));
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class AuthTests
{
    [Fact] public async Task Dpapi_store_round_trips_and_blob_is_not_plain_text()
    {
        byte[]? blob = null;
        var s = new CloudVault.Core.Google.Auth.DpapiDataStore("acct-1", () => blob, b => blob = b);
        await s.StoreAsync("k", new Dictionary<string, string> { ["refresh"] = "1//SECRETREFRESH" });
        Assert.NotNull(blob);
        Assert.DoesNotContain("SECRETREFRESH", System.Text.Encoding.UTF8.GetString(blob!));
        var back = await s.GetAsync<Dictionary<string, string>>("k");
        Assert.Equal("1//SECRETREFRESH", back["refresh"]);
        await s.ClearAsync();
        Assert.Null(blob);
    }

    [Fact] public async Task Blob_from_another_account_cannot_be_read()
    {
        byte[]? blob = null;
        await new CloudVault.Core.Google.Auth.DpapiDataStore("A", () => blob, b => blob = b).StoreAsync("k", "v");
        var other = new CloudVault.Core.Google.Auth.DpapiDataStore("B", () => blob, b => blob = b);
        await Assert.ThrowsAnyAsync<Exception>(() => other.GetAsync<string>("k"));
    }

    [Fact] public void Client_json_parsing()
    {
        var c = CloudVault.Core.Google.Auth.AccountAuthenticator.ParseClientJson("{\"installed\":{\"client_id\":\"id.apps.googleusercontent.com\",\"client_secret\":\"s\"}}");
        Assert.Equal("id.apps.googleusercontent.com", c.ClientId);
        Assert.Throws<InvalidDataException>(() => CloudVault.Core.Google.Auth.AccountAuthenticator.ParseClientJson("{\"web\":{}}"));
    }
}

public sealed class LoggingRedactionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvlog-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static string ReadShared(string p) { using var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return new StreamReader(f).ReadToEnd(); }
    private sealed record Payload(string AccessToken, string Name, string Note);

    [Fact] public void Fake_tokens_fed_through_every_log_path_never_reach_the_file()
    {
        var access = "ya29.a0AfB_byFAKEACCESSTOKEN-123"; var refresh = "1//0gFAKEREFRESHTOKEN_456"; var secret = "GOCSPX-FAKECLIENTSECRET";
        var log = CloudVault.Core.Google.Logging.LogSetup.Create(_dir, "core", "Debug");
        log.Information($"interpolated into the template {access}");                                 // secret baked into the template text
        log.Information("property value {Url}", "https://www.googleapis.com/drive/v3/files?access_token=" + access + "&alt=media");
        log.Information("sensitive names {AccessToken} {client_secret} {Authorization} {code}", access, secret, "Bearer " + access, "4/0AFAKEAUTHCODE");
        log.Information("object {@Payload}", new Payload(refresh, "photo.jpg", "carries " + refresh));
        log.Information("list {@Items}", new[] { access, "ok", refresh });
        log.Information("dict {@Map}", new Dictionary<string, string> { ["refresh_token"] = refresh, ["name"] = "x", ["note"] = "tok " + access });
        log.Warning(new InvalidOperationException("failed with " + refresh + " and " + access), "exception path");
        try { throw new HttpRequestException("401 for Bearer " + access); } catch (Exception e) { log.Error(e, "caught"); }
        log.Information("file name stays visible: {Path}", @"\alex\Videos\trip.mp4");
        (log as IDisposable)?.Dispose();
        Serilog.Log.CloseAndFlush();

        var text = string.Concat(Directory.GetFiles(_dir, "core-*.log").Select(ReadShared));
        foreach (var s in new[] { "ya29.", "FAKEACCESSTOKEN", "1//0g", "FAKEREFRESHTOKEN", "GOCSPX", "FAKECLIENTSECRET", "FAKEAUTHCODE", "4/0AFAKE" })
            Assert.DoesNotContain(s, text);
        Assert.Contains("[REDACTED]", text);
        Assert.Contains(@"\alex\Videos\trip.mp4", text);               // file names must remain (spec 23)
        Assert.Contains("photo.jpg", text);
    }

    [Fact] public void Debug_lines_reach_the_file_when_the_level_is_debug_and_the_hour_switch_works()
    {
        var log = CloudVault.Core.Google.Logging.LogSetup.Create(_dir, "dbg", "Information");
        log.Debug("hidden at information");
        CloudVault.Core.Google.Logging.LogSetup.EnableDebugForAnHour();
        log.Debug("visible during the debug hour");
        (log as IDisposable)?.Dispose();
        var text = string.Concat(Directory.GetFiles(_dir, "dbg-*.log").Select(ReadShared));
        Assert.DoesNotContain("hidden at information", text); Assert.Contains("visible during the debug hour", text);
    }

    [Fact] public void Levels_are_respected()
    {
        var log = CloudVault.Core.Google.Logging.LogSetup.Create(_dir, "t", "Warning");
        log.Information("quiet"); log.Warning("loud");
        (log as IDisposable)?.Dispose();
        var text = string.Concat(Directory.GetFiles(_dir, "t-*.log").Select(ReadShared));
        Assert.DoesNotContain("quiet", text); Assert.Contains("loud", text);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ClientSecretStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvcs-" + Guid.NewGuid().ToString("N"));
    public ClientSecretStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact] public void Imported_client_is_encrypted_on_disk_and_loads_back()
    {
        var src = Path.Combine(_dir, "in.json");
        File.WriteAllText(src, "{\"installed\":{\"client_id\":\"abc.apps.googleusercontent.com\",\"client_secret\":\"GOCSPX-TESTONLY\"}}");
        var data = Path.Combine(_dir, "data");
        CloudVault.Core.Google.Auth.ClientSecretStore.Import(data, src);
        var raw = File.ReadAllText(Path.Combine(data, "oauth_client.json"), System.Text.Encoding.Latin1);
        Assert.DoesNotContain("GOCSPX", raw); Assert.DoesNotContain("abc.apps", raw);
        var c = CloudVault.Core.Google.Auth.ClientSecretStore.Load(data);
        Assert.Equal("abc.apps.googleusercontent.com", c.ClientId); Assert.Equal("GOCSPX-TESTONLY", c.ClientSecret);
    }

    [Fact] public void A_file_that_is_not_a_desktop_client_is_rejected_and_nothing_is_written()
    {
        var src = Path.Combine(_dir, "bad.json"); File.WriteAllText(src, "{\"web\":{}}");
        Assert.Throws<InvalidDataException>(() => CloudVault.Core.Google.Auth.ClientSecretStore.Import(Path.Combine(_dir, "d2"), src));
        Assert.False(CloudVault.Core.Google.Auth.ClientSecretStore.Exists(Path.Combine(_dir, "d2")));
    }
}
