using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CloudVault.Core.Google.Logging;

public static class LogSetup
{
    public static LoggingLevelSwitch Level { get; } = new(LogEventLevel.Information);

    /// <summary>Daily rolling file <c>logs\{name}-yyyyMMdd.log</c>, 50 MB cap per file, N days kept, every event redacted (spec 23).</summary>
    public static ILogger Create(string logDir, string name, string level = "Information", int retainDays = 14)
    {
        Directory.CreateDirectory(logDir);
        Level.MinimumLevel = Enum.TryParse<LogEventLevel>(level, out var l) ? l : LogEventLevel.Information;
        var file = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.File(
            Path.Combine(logDir, name + "-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: retainDays,
            fileSizeLimitBytes: 50L * 1024 * 1024, rollOnFileSizeLimit: true, shared: true,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}").CreateLogger();
        return new LoggerConfiguration().MinimumLevel.ControlledBy(Level).WriteTo.Sink(new RedactingSink(new LoggerSink(file))).CreateLogger();
    }

    private sealed class LoggerSink(Logger l) : ILogEventSink, IDisposable
    {
        public void Emit(LogEvent e) => l.Write(e);
        public void Dispose() => l.Dispose();
    }

    /// <summary>Debug for one hour, then back to the configured level (spec 23).</summary>
    public static void EnableDebugForAnHour(string restoreTo = "Information")
    {
        Level.MinimumLevel = LogEventLevel.Debug;
        _ = Task.Delay(TimeSpan.FromHours(1)).ContinueWith(_ => Level.MinimumLevel = Enum.TryParse<LogEventLevel>(restoreTo, out var l) ? l : LogEventLevel.Information);
    }
}
