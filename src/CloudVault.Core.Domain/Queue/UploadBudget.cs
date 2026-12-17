namespace CloudVault.Core.Domain.Queue;

public readonly record struct LedgerEntry(DateTimeOffset Time, long Bytes);

/// <summary>Rolling 24 h upload budget (spec 18.2).</summary>
public static class UploadBudget
{
    public const long Gb = 1_000_000_000L;
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <returns>null = start now; otherwise the time the op may be retried (WAIT_BUDGET).</returns>
    public static DateTimeOffset? NextStart(IEnumerable<LedgerEntry> ledger, long fileSize, DateTimeOffset now, long budgetBytes)
    {
        var live = ledger.Where(e => e.Time > now - Window).OrderBy(e => e.Time).ToList();
        var used = live.Sum(e => e.Bytes);
        if (used < Gb || used + fileSize <= budgetBytes) return null;
        foreach (var e in live)
        {
            used -= e.Bytes;
            if (used < Gb || used + fileSize <= budgetBytes) return e.Time + Window;
        }
        return live[^1].Time + Window;
    }

    public static long Used(IEnumerable<LedgerEntry> ledger, DateTimeOffset now) =>
        ledger.Where(e => e.Time > now - Window).Sum(e => e.Bytes);
}
