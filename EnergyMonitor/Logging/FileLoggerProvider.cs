using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace EnergyMonitor.Logging;

/// <summary>
/// Minimal, dependency-free rolling file logger.
///
/// Why not Serilog/NLog: the deployment is a hand-copied publish folder, and adding a
/// package means another restore step on the build machine. This provider has no
/// dependencies beyond the BCL and writes one file per day.
///
/// Design rules:
///  * never block a request thread — entries go through a bounded channel and are dropped
///    (with a counter) if the writer cannot keep up, so a slow disk cannot stall ingestion;
///  * never throw — a logging failure must not turn a working request into a 500;
///  * keep the last N days and delete older files on startup (one directory scan).
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly Channel<string> _queue;
    private readonly string _directory;
    private readonly int _retainDays;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _writer;
    private long _dropped;

    public FileLoggerProvider(string directory, int retainDays = 30, int capacity = 8192)
    {
        _directory = directory;
        _retainDays = Math.Clamp(retainDays, 1, 3650);
        _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        try
        {
            Directory.CreateDirectory(_directory);
            PruneOldFiles();
        }
        catch
        {
            // A read-only or missing folder must not stop the app from starting.
        }

        _writer = Task.Run(WriteLoopAsync);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal bool TryEnqueue(string line) => _queue.Writer.TryWrite(line);

    internal long DroppedCount => Interlocked.Read(ref _dropped);

    internal void CountDrop() => Interlocked.Increment(ref _dropped);

    private async Task WriteLoopAsync()
    {
        StreamWriter? writer = null;
        DateOnly openDay = default;

        try
        {
            await foreach (var line in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try
                {
                    var today = DateOnly.FromDateTime(DateTime.Now);
                    if (writer is null || today != openDay)
                    {
                        if (writer is not null) await writer.DisposeAsync();
                        var path = Path.Combine(_directory, $"app-{today:yyyyMMdd}.log");
                        writer = new StreamWriter(new FileStream(
                            path, FileMode.Append, FileAccess.Write, FileShare.Read,
                            bufferSize: 16 * 1024, useAsync: true))
                        {
                            AutoFlush = false
                        };
                        openDay = today;
                    }

                    await writer.WriteLineAsync(line);
                    // Batched flush: a crash can lose at most the last few lines, which is
                    // an acceptable trade for not fsync-ing on every request.
                    if (writer.BaseStream.Length > 0 && _queue.Reader.Count == 0)
                        await writer.FlushAsync();
                }
                catch
                {
                    // Keep consuming: one bad write must not kill the writer loop.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            try
            {
                if (writer is not null)
                {
                    await writer.FlushAsync();
                    await writer.DisposeAsync();
                }
            }
            catch { }
        }
    }

    private void PruneOldFiles()
    {
        var cutoff = DateTime.Now.AddDays(-_retainDays);
        foreach (var file in Directory.EnumerateFiles(_directory, "app-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        try
        {
            _queue.Writer.TryComplete();
            _shutdown.CancelAfter(TimeSpan.FromSeconds(2));
            _writer.Wait(TimeSpan.FromSeconds(3));
        }
        catch { }
        finally
        {
            _shutdown.Dispose();
        }
    }

    private sealed class FileLogger : ILogger
    {
        private static readonly string[] LevelNames =
            { "TRC", "DBG", "INF", "WRN", "ERR", "CRT", "NON" };

        private readonly FileLoggerProvider _owner;
        private readonly string _category;

        public FileLogger(FileLoggerProvider owner, string category)
        {
            _owner = owner;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            try
            {
                var level = LevelNames[Math.Clamp((int)logLevel, 0, LevelNames.Length - 1)];
                var message = formatter(state, exception);
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {_category}: {message}";
                if (exception is not null)
                    line += Environment.NewLine + exception;

                if (!_owner.TryEnqueue(line)) _owner.CountDrop();
            }
            catch
            {
                // Logging must never throw.
            }
        }
    }
}
