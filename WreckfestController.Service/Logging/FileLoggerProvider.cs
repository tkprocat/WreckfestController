using System.Globalization;

namespace WreckfestController.Service.Logging;

/// <summary>
/// The service's log: one file a day in the instance's <c>logs</c> folder
/// (<c>controller-20261215.log</c>), the newest <see cref="DaysKept"/> kept. It replaces the
/// desktop app's Controller Log tab, and the admin app and monitoring read it.
/// Writes are synchronous under a lock: the controller logs a few lines a minute, and a line
/// that is in the file when the call returns is worth more here than throughput.
/// </summary>
[ProviderAlias("File")]
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const string FilePrefix = "controller-";
    public const string FileExtension = ".log";
    public const int DaysKept = 14;

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private DateOnly _writerDate;
    private bool _disposed;

    public FileLoggerProvider(string directory, TimeProvider? time = null)
    {
        _directory = directory;
        _time = time ?? TimeProvider.System;
        Directory.CreateDirectory(directory);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <summary>The file a line written now goes to.</summary>
    public string CurrentFile => PathFor(Today());

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var now = _time.GetLocalNow();
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(Abbreviation(level)).Append("] ")
            .Append(category).Append(": ")
            .Append(message);
        if (exception is not null)
        {
            line.AppendLine().Append(exception);
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                WriterFor(DateOnly.FromDateTime(now.DateTime)).WriteLine(line.ToString());
            }
            catch (IOException)
            {
                // A full disk or a locked file must not take the service down with it.
                CloseWriter();
            }
            catch (UnauthorizedAccessException)
            {
                CloseWriter();
            }
        }
    }

    private StreamWriter WriterFor(DateOnly date)
    {
        if (_writer is not null && date == _writerDate)
        {
            return _writer;
        }

        CloseWriter();
        var stream = new FileStream(PathFor(date), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        _writerDate = date;
        Prune();
        return _writer;
    }

    /// <summary>Deletes all but the newest <see cref="DaysKept"/> log files. The names sort by date.</summary>
    private void Prune()
    {
        var old = Directory.EnumerateFiles(_directory, FilePrefix + "*" + FileExtension)
            .Where(file => IsLogFileName(Path.GetFileName(file)))
            .OrderByDescending(file => Path.GetFileName(file), StringComparer.Ordinal)
            .Skip(DaysKept);
        foreach (var file in old)
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // Open in a viewer: try again tomorrow.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsLogFileName(string name) =>
        name.Length == FilePrefix.Length + 8 + FileExtension.Length
        && DateOnly.TryParseExact(name.AsSpan(FilePrefix.Length, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private string PathFor(DateOnly date) =>
        Path.Combine(_directory, FilePrefix + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + FileExtension);

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    private void CloseWriter()
    {
        _writer?.Dispose();
        _writer = null;
    }

    private static string Abbreviation(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "???",
    };

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            CloseWriter();
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        // Levels are filtered by the logging framework (Logging:LogLevel, Logging:File:LogLevel).
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}
