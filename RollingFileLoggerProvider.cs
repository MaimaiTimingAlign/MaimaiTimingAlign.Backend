using Microsoft.Extensions.Logging;

namespace Backend;

internal sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private readonly object gate = new();
    private readonly string directory;
    private readonly TimeSpan retention;

    public RollingFileLoggerProvider(string directory, TimeSpan retention)
    {
        this.directory = Directory.CreateDirectory(directory).FullName;
        this.retention = retention;
        Prune(DateTime.UtcNow);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        var now = DateTime.Now;
        lock (gate)
        {
            Prune(DateTime.UtcNow);
            var path = Path.Combine(directory, $"backend-{now:yyyyMMdd}.log");
            using var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            writer.Write(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"));
            writer.Write($" [{level}] {category} ({eventId.Id}): {message}");
            if (exception != null) writer.Write($"{Environment.NewLine}{exception}");
            writer.WriteLine();
        }
    }

    private void Prune(DateTime utcNow)
    {
        var cutoff = utcNow - retention;
        foreach (var path in Directory.EnumerateFiles(directory, "backend-*.log"))
            if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
    }

    public void Dispose() { }

    private sealed class FileLogger(RollingFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) provider.Write(category, logLevel, eventId, formatter(state, exception), exception);
        }
    }
}
