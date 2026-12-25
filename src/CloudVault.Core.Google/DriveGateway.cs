using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudVault.Core.Domain.Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Http;
using Google.Apis.Services;
using GD = Google.Apis.Drive.v3.Data;

namespace CloudVault.Core.Google;

public sealed record GatewayOptions(double RequestsPerSecond = 8, int Burst = 10, int MetadataConcurrency = 4,
    int DownloadStreams = 8, int UploadConcurrency = 2, int MaxBackoffSeconds = 64, int MetadataMaxAttempts = 8, string Version = "0.1");

/// <summary>Spec 9. The only class that creates HTTP requests to Google for one account.</summary>
public sealed class DriveGateway : IDriveGateway, IDisposable
{
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string Files = "https://www.googleapis.com/drive/v3/files";

    private readonly UserCredential _cred;
    private readonly DriveService _drive;
    private readonly HttpClient _raw;
    private readonly TokenBucket _bucket;
    private readonly SemaphoreSlim _meta, _down, _up;
    private readonly GatewayOptions _o;
    private readonly Random _rng = new();
    public Func<long> UploadedLast24h { get; set; } = () => 0;
    public Action<string>? Log { get; set; }

    public DriveGateway(UserCredential credential, GatewayOptions? options = null, Func<DateTimeOffset>? clock = null)
    {
        _o = options ?? new GatewayOptions();
        _cred = credential;
        _bucket = new TokenBucket(_o.RequestsPerSecond, _o.Burst, clock ?? (() => DateTimeOffset.UtcNow));
        _meta = new SemaphoreSlim(_o.MetadataConcurrency);
        _down = new SemaphoreSlim(_o.DownloadStreams);
        _up = new SemaphoreSlim(_o.UploadConcurrency);

        var factory = new HostCheckedFactory();
        _drive = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = $"CloudVault/{_o.Version}",
            HttpClientFactory = factory,
            GZipEnabled = true,
        });

        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests, KeepAlivePingDelay = TimeSpan.FromSeconds(20), KeepAlivePingTimeout = TimeSpan.FromSeconds(20),   // notices a dead HTTP/2 connection
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.None, // never for alt=media (Range offsets)
        };
        _raw = new HttpClient(new AllowedHostsHandler(handler), true) { Timeout = Timeout.InfiniteTimeSpan };
        _raw.DefaultRequestHeaders.UserAgent.ParseAdd($"CloudVault/{_o.Version} (gzip)");
    }

    private sealed class HostCheckedFactory : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new AllowedHostsHandler(base.CreateHandler(args));
    }

    // ---------- plumbing ----------

    private async Task<T> RunAsync<T>(SemaphoreSlim gate, bool isUpload, bool isMetadata, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var wait = _bucket.Reserve();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                return await call(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var (status, reason) = Describe(ex);
                var action = RetryPolicy.Classify(status, reason, isUpload, UploadedLast24h(), isSecond401: attempt > 0 && status == 401);
                Log?.Invoke($"drive call failed status={status} reason={reason} action={action} attempt={attempt}");
                if (action == RetryAction.Backoff) _bucket.OnRateLimited();
                var retry = action is RetryAction.Backoff or RetryAction.RefreshTokenThenRetryOnce &&
                            (!isMetadata || attempt + 1 < _o.MetadataMaxAttempts);
                if (!retry) throw ex as DriveException ?? new DriveException(action, status, reason, ex.Message, ex);
                if (action == RetryAction.RefreshTokenThenRetryOnce)
                    await _cred.RefreshTokenAsync(ct).ConfigureAwait(false);
                else
                    await Task.Delay(RetryPolicy.Backoff(attempt + 1, _rng.NextDouble(), _o.MaxBackoffSeconds), ct).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
    }

    private static (int Status, string? Reason) Describe(Exception ex) => ex switch
    {
        global::Google.GoogleApiException g => ((int)g.HttpStatusCode, g.Error?.Errors?.FirstOrDefault()?.Reason),
        global::Google.Apis.Auth.OAuth2.Responses.TokenResponseException t when t.Error?.Error == "invalid_grant" => (401, "invalid_grant"),
        HttpRequestException h when h.StatusCode is { } s => ((int)s, null),
        HttpRequestException or TaskCanceledException or IOException => (0, null),
        _ => (400, null),
    };

    private Task<T> Meta<T>(Func<CancellationToken, Task<T>> c, CancellationToken ct) => RunAsync(_meta, false, true, c, ct);

    private async Task<HttpRequestMessage> Authed(HttpMethod m, string url)
    {
        var req = new HttpRequestMessage(m, url);
        var token = await _cred.GetAccessTokenForRequestAsync().ConfigureAwait(false);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    // ---------- metadata ----------

    public Task<AboutInfo> GetAboutAsync(CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.About.Get(); r.Fields = DriveFields.AboutFields;
        var a = await r.ExecuteAsync(t).ConfigureAwait(false);
        var q = a.StorageQuota;
        return new AboutInfo(a.User.EmailAddress, a.User.PermissionId, a.User.DisplayName ?? a.User.EmailAddress,
            q?.Limit ?? 0, q?.Usage ?? 0, q?.UsageInDrive ?? 0, q?.UsageInDriveTrash ?? 0);
    }, ct);

    public Task<DriveFile> GetFileAsync(string fileId, CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.Files.Get(fileId); r.Fields = DriveFields.FileFields; r.SupportsAllDrives = false;
        return DriveMapper.Map(await r.ExecuteAsync(t).ConfigureAwait(false));
    }, ct);

    public Task<FilePage> ListAllFilesAsync(string? pageToken, CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.Files.List();
        r.Q = "trashed = false"; r.Spaces = "drive"; r.Corpora = "user"; r.PageSize = 1000;
        r.Fields = DriveFields.ListFields; r.PageToken = pageToken;
        var l = await r.ExecuteAsync(t).ConfigureAwait(false);
        return new FilePage(l.Files.Select(DriveMapper.Map).ToList(), l.NextPageToken);
    }, ct);

    /// <summary>On-demand listing of one folder (spec 10.1, used while the crawl runs).</summary>
    public Task<FilePage> ListChildrenAsync(string folderId, string? pageToken, CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.Files.List();
        r.Q = $"'{folderId.Replace("'", "\\'")}' in parents and trashed = false";
        r.Spaces = "drive"; r.PageSize = 1000; r.Fields = DriveFields.ListFields; r.PageToken = pageToken;
        var l = await r.ExecuteAsync(t).ConfigureAwait(false);
        return new FilePage(l.Files.Select(DriveMapper.Map).ToList(), l.NextPageToken);
    }, ct);

    /// <summary>Lists items in the account's Drive Trash (Trash page, spec 20.2). Read-only.</summary>
    public Task<FilePage> ListTrashedAsync(string? pageToken, CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.Files.List();
        r.Q = "trashed = true and 'me' in owners"; r.Spaces = "drive"; r.PageSize = 100; r.Fields = DriveFields.ListFields; r.PageToken = pageToken;
        var l = await r.ExecuteAsync(t).ConfigureAwait(false);
        return new FilePage(l.Files.Select(DriveMapper.Map).ToList(), l.NextPageToken);
    }, ct);

    /// <summary>
    /// PERMANENT deletion. The only caller is the GUI "Delete permanently" action after a confirmation token (spec 0, 19.3).
    /// Nothing in sync, queue or recovery code may call this.
    /// </summary>
    public Task<bool> DeleteForeverAsync(string fileId, CancellationToken ct) => Meta(async t =>
    {
        await _drive.Files.Delete(fileId).ExecuteAsync(t).ConfigureAwait(false);
        return true;
    }, ct);

    public Task<string> GetStartPageTokenAsync(CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.Changes.GetStartPageToken(); r.SupportsAllDrives = false;
        return (await r.ExecuteAsync(t).ConfigureAwait(false)).StartPageTokenValue;
    }, ct);

    public Task<ChangePage> ListChangesAsync(string pageToken, CancellationToken ct) => Meta(async t =>
    {
        var r = _drive.Changes.List(pageToken);
        r.PageSize = 1000; r.IncludeRemoved = true; r.RestrictToMyDrive = true; r.Spaces = "drive"; r.Fields = DriveFields.ChangeFields;
        var c = await r.ExecuteAsync(t).ConfigureAwait(false);
        return new ChangePage(
            c.Changes.Select(x => new ChangeItem(x.FileId, x.Removed ?? false, x.File is null ? null : DriveMapper.Map(x.File), x.TimeDateTimeOffset ?? DateTimeOffset.UtcNow)).ToList(),
            c.NextPageToken, c.NewStartPageToken);
    }, ct);

    public Task<DriveFile> CreateFolderAsync(string parentId, string name, string idemKey, CancellationToken ct) => Meta(async t =>
    {
        var body = new GD.File
        {
            Name = name, MimeType = "application/vnd.google-apps.folder", Parents = [parentId],
            AppProperties = new Dictionary<string, string> { ["cvop"] = idemKey },
        };
        var r = _drive.Files.Create(body); r.Fields = DriveFields.FileFields;
        return DriveMapper.Map(await r.ExecuteAsync(t).ConfigureAwait(false));
    }, ct);

    /// <summary>Rename, move, trash/untrash. Never permanent delete (spec rule 3).</summary>
    public Task<DriveFile> UpdateMetadataAsync(string fileId, MetadataPatch p, CancellationToken ct) => Meta(async t =>
    {
        var body = new GD.File { Name = p.Name, Trashed = p.Trashed, ModifiedTimeDateTimeOffset = p.ModifiedTime };
        var r = _drive.Files.Update(body, fileId);
        r.Fields = DriveFields.FileFields; r.AddParents = p.AddParent; r.RemoveParents = p.RemoveParent;
        return DriveMapper.Map(await r.ExecuteAsync(t).ConfigureAwait(false));
    }, ct);

    public Task<IReadOnlyList<DriveFile>> FindByAppPropertyAsync(string key, string value, CancellationToken ct) => Meta<IReadOnlyList<DriveFile>>(async t =>
    {
        var r = _drive.Files.List();
        r.Q = $"appProperties has {{ key='{key}' and value='{value}' }} and trashed=false";
        r.Spaces = "drive"; r.Fields = DriveFields.ListFields;
        return (await r.ExecuteAsync(t).ConfigureAwait(false)).Files.Select(DriveMapper.Map).ToList();
    }, ct);

    // ---------- media download ----------

    public async Task<Stream> OpenRangeAsync(string fileId, long offset, long? length, CancellationToken ct)
    {
        return await RunAsync(_down, false, false, async t =>
        {
            using var req = await Authed(HttpMethod.Get, $"{Files}/{Uri.EscapeDataString(fileId)}?alt=media").ConfigureAwait(false);
            req.Headers.Range = new RangeHeaderValue(offset, length is null ? null : offset + length - 1);
            var resp = await SendAsync(req, TimeSpan.FromSeconds(60), t, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw await ToApiException(resp).ConfigureAwait(false);
            var s = (Stream)new IdleTimeoutStream(await resp.Content.ReadAsStreamAsync(t).ConfigureAwait(false), TimeSpan.FromSeconds(60));
            if (resp.StatusCode == HttpStatusCode.OK && offset > 0)
            {
                if (offset >= 1024 * 1024) { resp.Dispose(); throw new HttpRequestException("Server ignored Range", null, HttpStatusCode.ServiceUnavailable); }
                await DiscardAsync(s, offset, t).ConfigureAwait(false);
            }
            return s;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one request with a time limit. The shared client has no overall timeout (big transfers are legitimate), so without this a request on a connection
    /// that died during a network outage waits forever and keeps its worker slot. A timeout is reported like any network failure, so it is retried.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, TimeSpan limit, CancellationToken t, HttpCompletionOption option = HttpCompletionOption.ResponseContentRead)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(t);
        cts.CancelAfter(limit);
        try { return await _raw.SendAsync(req, option, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!t.IsCancellationRequested) { throw new HttpRequestException($"No response from Google within {limit.TotalSeconds:0} seconds."); }
    }

    private static async Task DiscardAsync(Stream s, long n, CancellationToken ct)
    {
        var buf = new byte[81920];
        while (n > 0) { var r = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, n)), ct).ConfigureAwait(false); if (r == 0) break; n -= r; }
    }

    private static async Task<global::Google.GoogleApiException> ToApiException(HttpResponseMessage resp)
    {
        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        string? reason = null;
        try { reason = JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("errors")[0].GetProperty("reason").GetString(); } catch { }
        var detail = body.Length > 300 ? body[..300] : body;
        var ex = new global::Google.GoogleApiException("Drive", $"HTTP {(int)resp.StatusCode} {reason} {SecretRedactor.Redact(detail.ReplaceLineEndings(" "))}")
        {
            HttpStatusCode = resp.StatusCode,
            Error = new global::Google.Apis.Requests.RequestError { Code = (int)resp.StatusCode, Errors = [new global::Google.Apis.Requests.SingleError { Reason = reason }] },
        };
        resp.Dispose();
        return ex;
    }

    // ---------- resumable upload (spec 14.4) ----------

    public Task<Uri> StartResumableUploadAsync(UploadTarget tg, long size, CancellationToken ct) =>
        RunAsync(_up, true, false, async t =>
        {
            var isUpdate = tg.FileId is not null;
            var url = isUpdate ? $"{Upload}/{Uri.EscapeDataString(tg.FileId!)}?uploadType=resumable&fields={Uri.EscapeDataString(DriveFields.FileFields)}"
                               : $"{Upload}?uploadType=resumable&fields={Uri.EscapeDataString(DriveFields.FileFields)}";
            using var req = await Authed(isUpdate ? HttpMethod.Patch : HttpMethod.Post, url).ConfigureAwait(false);
            var meta = new Dictionary<string, object?> { ["modifiedTime"] = tg.ModifiedTime?.UtcDateTime.ToString("o") };
            if (!isUpdate)
            {
                meta["name"] = tg.Name; meta["parents"] = new[] { tg.ParentId };
                meta["appProperties"] = new Dictionary<string, string> { ["cvop"] = tg.IdempotencyKey };
            }
            req.Content = new StringContent(JsonSerializer.Serialize(meta.Where(kv => kv.Value is not null).ToDictionary(k => k.Key, k => k.Value)), Encoding.UTF8, "application/json");
            req.Headers.Add("X-Upload-Content-Length", size.ToString());
            req.Headers.Add("X-Upload-Content-Type", tg.MimeType);
            using var resp = await SendAsync(req, TimeSpan.FromSeconds(60), t).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw await ToApiException(resp).ConfigureAwait(false);
            return resp.Headers.Location ?? throw new HttpRequestException("No upload session URI returned");
        }, ct);

    public Task<UploadProgress> UploadChunkAsync(Uri session, Stream data, long offset, long size, CancellationToken ct)
    {
        // Read the chunk once: a retry (500, 429, network blip) must send identical bytes, and HttpContent disposes the stream it was given.
        var bytes = new byte[data.Length - data.Position];
        data.ReadExactly(bytes);
        return RunAsync(_up, true, false, async t =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent(bytes) };
            req.Content.Headers.ContentRange = bytes.Length == 0 ? new ContentRangeHeaderValue(size) : new ContentRangeHeaderValue(offset, offset + bytes.Length - 1, size);
            using var resp = await SendAsync(req, TimeSpan.FromSeconds(60 + bytes.Length / 50_000.0), t).ConfigureAwait(false);   // allows a slow line (down to about 50 KB/s)
            return await ReadUploadResponse(resp, t).ConfigureAwait(false);
        }, ct);
    }

    public Task<long?> QueryUploadOffsetAsync(Uri session, long size, CancellationToken ct) =>
        RunAsync<long?>(_up, true, false, async t =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent([]) };
            req.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes */{size}");
            using var resp = await SendAsync(req, TimeSpan.FromSeconds(60), t).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;       // session expired
            var p = await ReadUploadResponse(resp, t).ConfigureAwait(false);
            return p.Complete ? size : p.NextOffset;
        }, ct);

    private static async Task<UploadProgress> ReadUploadResponse(HttpResponseMessage resp, CancellationToken ct)
    {
        if ((int)resp.StatusCode == 308)
        {
            var end = resp.Headers.TryGetValues("Range", out var v) ? v.First() : null;   // "bytes=0-12345"
            long next = end is null ? 0 : long.Parse(end[(end.LastIndexOf('-') + 1)..]) + 1;
            return new UploadProgress(false, next, null);
        }
        if (!resp.IsSuccessStatusCode) throw await ToApiException(resp).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var f = global::Google.Apis.Json.NewtonsoftJsonSerializer.Instance.Deserialize<GD.File>(json);
        return new UploadProgress(true, null, DriveMapper.Map(f));
    }

    public void Dispose() { _drive.Dispose(); _raw.Dispose(); }
}
