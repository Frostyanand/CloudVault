namespace CloudVault.Core.Domain.Startup;

/// <summary>
/// Decides when a downloaded update may be installed on its own: only after CloudVault has been completely idle (no running or waiting
/// transfers, no indexing, no data moving) for several checks in a row. Any activity starts the count again.
/// </summary>
public sealed class UpdateGate(int idleChecksNeeded = 3)
{
    private int _idle;

    public static bool IsIdle(int opsRunning, int opsQueued, bool crawling, double bytesPerSecond) =>
        opsRunning == 0 && opsQueued == 0 && !crawling && bytesPerSecond < 1;

    /// <summary>Feed one observation; true once the idle streak is long enough.</summary>
    public bool Observe(bool idle) { _idle = idle ? _idle + 1 : 0; return _idle >= idleChecksNeeded; }
    public void Reset() => _idle = 0;
}
