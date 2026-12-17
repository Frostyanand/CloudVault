using System.Collections.Concurrent;
using CloudVault.Core.Data;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.FileSystem;

/// <summary>Small pool of read connections (spec 6: WAL allows readers during writes).</summary>
public sealed class ReadPool(string dbPath) : IDisposable
{
    private readonly ConcurrentBag<SqliteConnection> _free = new();

    public Lease Rent() => new(this, _free.TryTake(out var c) ? c : Database.Open(dbPath));

    public readonly struct Lease(ReadPool pool, SqliteConnection c) : IDisposable
    {
        public SqliteConnection Connection => c;
        public ItemRepository Items => new(c, "");
        public void Dispose() => pool._free.Add(c);
    }

    public void Dispose() { while (_free.TryTake(out var c)) c.Dispose(); }
}
