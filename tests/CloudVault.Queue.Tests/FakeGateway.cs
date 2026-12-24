using System.Security.Cryptography;
using CloudVault.Core.Domain.Google;
using CloudVault.Core.Google;
namespace CloudVault.Queue.Tests;

/// <summary>In-memory Drive with failure injection (spec 26.1 FakeDrive).</summary>
public sealed class FakeGateway : IDriveGateway
{
    public sealed class Session { public UploadTarget T = null!; public MemoryStream Data = new(); public long Size; }
    public Dictionary<string, DriveFile> Files = new();
    public Dictionary<string, byte[]> Content = new();
    public Dictionary<string, Session> Sessions = new();
    public List<string> Calls = [];
    public int Starts;
    public bool CorruptMd5;
    public Func<string, DriveException?>? Fail;           // called with call name; return an exception to throw
    private int _id = 100;

    public int LatencyMs;                                  // simulated round-trip time, outside the lock so parallel callers overlap
    private readonly object _sync = new();
    private void Enter(string call)
    {
        if (LatencyMs > 0) Thread.Sleep(LatencyMs);
        lock (_sync) Calls.Add(call);
        var e = Fail?.Invoke(call); if (e is not null) throw e;
    }
    public static string Md5(byte[] b) => Convert.ToHexString(MD5.HashData(b)).ToLowerInvariant();

    public DriveFile Seed(string id, string name, string parent, byte[]? data = null, string rev = "r1", bool folder = false)
    {
        var f = new DriveFile(id, name, folder ? "application/vnd.google-apps.folder" : "text/plain", [parent], data?.Length ?? 0, data is null ? null : Md5(data), rev, 1, null, null, false, null, null, true, true, null);
        Files[id] = f; if (data is not null) Content[id] = data; return f;
    }

    public Task<DriveFile> GetFileAsync(string id, CancellationToken ct) { Enter("get"); return Files.TryGetValue(id, out var f) ? Task.FromResult(f) : throw new DriveException(RetryAction.NoRetryPollChanges, 404, "notFound", "nf"); }
    public Task<DriveFile> CreateFolderAsync(string parentId, string name, string key, CancellationToken ct)
    {
        Enter("createFolder");
        var f = new DriveFile("F" + _id++, name, "application/vnd.google-apps.folder", [parentId], 0, null, "rv", 1, null, null, false, null, null, true, true, key);
        Files[f.Id] = f; return Task.FromResult(f);
    }
    public Task<DriveFile> UpdateMetadataAsync(string id, MetadataPatch p, CancellationToken ct)
    {
        Enter($"update:{id}:name={p.Name}:add={p.AddParent}:remove={p.RemoveParent}:trashed={p.Trashed}");
        var f = Files[id];
        f = f with { Name = p.Name ?? f.Name, Trashed = p.Trashed ?? f.Trashed, Parents = p.AddParent is null ? f.Parents : [p.AddParent], Version = (f.Version ?? 0) + 1 };
        Files[id] = f; return Task.FromResult(f);
    }
    public Task<IReadOnlyList<DriveFile>> FindByAppPropertyAsync(string k, string v, CancellationToken ct)
    { Enter("find"); return Task.FromResult<IReadOnlyList<DriveFile>>(Files.Values.Where(f => f.AppPropertyCvop == v && !f.Trashed).ToList()); }

    public Task<Uri> StartResumableUploadAsync(UploadTarget t, long size, CancellationToken ct)
    {
        Enter("start");
        var uri = $"https://upload/{Guid.NewGuid():N}"; lock (_sync) { Starts++; Sessions[uri] = new Session { T = t, Size = size }; }
        return Task.FromResult(new Uri(uri));
    }
    public Task<UploadProgress> UploadChunkAsync(Uri session, Stream data, long offset, long size, CancellationToken ct)
    {
        Enter("chunk");
        lock (_sync) return ChunkLocked(session, data, offset, size);
    }
    private Task<UploadProgress> ChunkLocked(Uri session, Stream data, long offset, long size)
    {
        var s = Sessions[session.ToString()];
        if (offset != s.Data.Length) return Task.FromResult(new UploadProgress(false, s.Data.Length, null));
        data.CopyTo(s.Data);
        if (s.Data.Length < size) return Task.FromResult(new UploadProgress(false, s.Data.Length, null));
        var bytes = s.Data.ToArray();
        var md5 = CorruptMd5 ? new string('0', 32) : Md5(bytes);
        DriveFile f;
        if (s.T.FileId is { } id)
        { f = Files[id] with { Size = size, Md5 = md5, HeadRevisionId = "r" + _id++, Version = (Files[id].Version ?? 0) + 1 }; }
        else
        { f = new DriveFile("N" + _id++, s.T.Name, s.T.MimeType, [s.T.ParentId!], size, md5, "r" + _id++, 1, null, null, false, null, null, true, true, s.T.IdempotencyKey); }
        Files[f.Id] = f; Content[f.Id] = bytes;
        return Task.FromResult(new UploadProgress(true, null, f));
    }
    public Task<long?> QueryUploadOffsetAsync(Uri session, long size, CancellationToken ct)
    {
        Enter("query");
        if (!Sessions.TryGetValue(session.ToString(), out var s)) return Task.FromResult<long?>(null);
        return Task.FromResult<long?>(s.Data.Length);
    }

    public AboutInfo About = new("a@x", "p1", "A", 5_000_000_000_000, 1_000_000, 900_000, 100_000);
    public Task<AboutInfo> GetAboutAsync(CancellationToken ct) { Enter("about"); return Task.FromResult(About); }
    public Task<FilePage> ListAllFilesAsync(string? t, CancellationToken ct) => throw new NotImplementedException();
    public Task<string> GetStartPageTokenAsync(CancellationToken ct) => throw new NotImplementedException();
    public Task<ChangePage> ListChangesAsync(string t, CancellationToken ct) => throw new NotImplementedException();
    public Task<Stream> OpenRangeAsync(string id, long o, long? l, CancellationToken ct)
    {
        Enter("range");
        var d = Content[id]; var n = (int)Math.Min(l ?? d.Length, d.Length - o);
        return Task.FromResult<Stream>(new MemoryStream(d, (int)o, n, false));
    }
}
