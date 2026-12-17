using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Apis.Util.Store;

namespace CloudVault.Core.Google.Auth;

/// <summary>
/// IDataStore for one account (spec 8, Tokens). The token JSON is encrypted with DPAPI (current user,
/// entropy = account id) and persisted through the supplied delegates (accounts.token_blob).
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class DpapiDataStore(string accountId, Func<byte[]?> load, Action<byte[]?> save) : IDataStore
{
    private readonly byte[] _entropy = Encoding.UTF8.GetBytes(accountId);
    private readonly object _gate = new();

    private Dictionary<string, string> Read()
    {
        var blob = load();
        if (blob is null || blob.Length == 0) return new();
        var json = ProtectedData.Unprotect(blob, _entropy, DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
    }

    private void Write(Dictionary<string, string> d) =>
        save(d.Count == 0 ? null : ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(d), _entropy, DataProtectionScope.CurrentUser));

    public Task StoreAsync<T>(string key, T value)
    {
        lock (_gate) { var d = Read(); d[key] = JsonSerializer.Serialize(value); Write(d); }
        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        lock (_gate) { var d = Read(); d.Remove(key); Write(d); }
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        lock (_gate)
        {
            var d = Read();
            return Task.FromResult(d.TryGetValue(key, out var v) ? JsonSerializer.Deserialize<T>(v)! : default!);
        }
    }

    public Task ClearAsync()
    {
        lock (_gate) Write(new());
        return Task.CompletedTask;
    }
}
