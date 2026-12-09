using Microsoft.Extensions.Logging;

namespace AtlasBalance.API.Tests;

// ILogger<T> que guarda todo lo que se registra, con su nivel y su excepcion.
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<LogRecord> _records = new();

    public IReadOnlyList<LogRecord> Records => _records;

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var formatted = formatter(state, exception);
        _records.Add(new LogRecord(logLevel, eventId, formatted, exception));
    }

    public sealed record LogRecord(LogLevel Level, EventId EventId, string FormattedMessage, Exception? Exception);

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
