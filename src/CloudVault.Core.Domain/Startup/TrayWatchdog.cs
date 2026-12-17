namespace CloudVault.Core.Domain.Startup;

/// <summary>
/// Core relaunches the Tray it started if it crashed (non-zero exit), at most 3 times per hour (spec 21.1).
/// A normal exit (code 0) means the user closed it on purpose.
/// </summary>
public sealed class TrayWatchdog(Func<DateTimeOffset> clock, int maxPerHour = 3)
{
    private readonly Queue<DateTimeOffset> _starts = new();

    public bool ShouldRestart(int exitCode)
    {
        if (exitCode == 0) return false;
        var now = clock();
        while (_starts.Count > 0 && now - _starts.Peek() > TimeSpan.FromHours(1)) _starts.Dequeue();
        if (_starts.Count >= maxPerHour) return false;
        _starts.Enqueue(now);
        return true;
    }
}
