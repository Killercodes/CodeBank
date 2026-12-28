using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace CodeBank;

public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _logsDirectory;
    private readonly LogLevel _minLevel;
    private readonly ConcurrentDictionary<string, FileTextLogger> _loggers = new();
    private readonly object _writeLock = new();

    public FileLoggerProvider(string logsDirectory, LogLevel minLevel = LogLevel.Information)
    {
        _logsDirectory = Path.GetFullPath(logsDirectory);
        _minLevel = minLevel;
        Directory.CreateDirectory(_logsDirectory);
    }

    public string LogsDirectory => _logsDirectory;

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, name => new FileTextLogger(name, _logsDirectory, _minLevel, _writeLock));
    }

    public void Dispose()
    {
        _loggers.Clear();
    }

    private sealed class FileTextLogger(
        string categoryName,
        string logsDirectory,
        LogLevel minLevel,
        object writeLock) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var message = formatter(state, exception);
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz");
            var logFile = Path.Combine(logsDirectory, $"localgit-{DateTime.Now:yyyy-MM-dd}.log");

            var line = $"{timestamp} [{logLevel}] [{categoryName}] {message}";
            if (exception is not null)
            {
                line += Environment.NewLine + exception;
            }

            lock (writeLock)
            {
                Directory.CreateDirectory(logsDirectory);
                File.AppendAllText(logFile, line + Environment.NewLine);
            }
        }
    }
}
