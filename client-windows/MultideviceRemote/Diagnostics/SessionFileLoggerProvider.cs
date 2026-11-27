using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MultideviceRemote.Diagnostics;

/// <summary>
/// Penulis log sesi asinkron &amp; thread-safe ke %LOCALAPPDATA%\MultideviceRemote\session.log
/// (memakai antrean background agar disk I/O tidak memblokir thread UDP/WebRTC/SCTP).
/// </summary>
public static class SessionLogWriter
{
    private const long MaxLogBytes = 512 * 1024;
    private const int TrimKeepLines = 200;
    private static readonly BlockingCollection<string> LogQueue = new(boundedCapacity: 2048);

    static SessionLogWriter()
    {
        var writerThread = new Thread(ProcessQueueLoop)
        {
            IsBackground = true,
            Name = "SessionLogWriter"
        };
        writerThread.Start();
    }

    public static void Append(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var line = $"[{DateTimeOffset.Now:O}] {message}";
        LogQueue.TryAdd(line);
    }

    private static void ProcessQueueLoop()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MultideviceRemote");
        var logPath = Path.Combine(dir, "session.log");
        var batch = new List<string>(32);

        foreach (var first in LogQueue.GetConsumingEnumerable())
        {
            batch.Clear();
            batch.Add(first);
            while (batch.Count < 64 && LogQueue.TryTake(out var next))
            {
                batch.Add(next);
            }

            try
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes)
                {
                    var lines = File.ReadAllLines(logPath);
                    File.WriteAllLines(logPath, lines.Skip(Math.Max(0, lines.Length - TrimKeepLines)));
                }
                File.AppendAllLines(logPath, batch);
            }
            catch
            {
                // Ignore logging failures so diagnostic I/O never interrupts a session.
            }
        }
    }
}

/// <summary>
/// ILoggerProvider yang merekam peringatan WebRTC/app serta milestone ICE/TURN/DTLS/SCTP dari SIPSorcery ke session.log.
/// </summary>
public sealed class SessionFileLoggerProvider : ILoggerProvider
{
    private static long _lastNoisySipWarningTicks;

    private static readonly string[] SipSorceryKeywords =
    [
        "ICE RTP channel",
        "TURN",
        "DTLS",
        "ICE connected",
        "ICE changing",
        "Adding server reflex",
        "Adding relay",
        "IceServerResolver",
        "nominated",
        "SCTP state"
    ];

    public ILogger CreateLogger(string categoryName) => new SessionFileLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class SessionFileLogger(string categoryName) : ILogger
    {
        private readonly bool _isSipSorcery =
            categoryName.StartsWith("sipsorcery", StringComparison.OrdinalIgnoreCase);

        private readonly string _shortCategory = ExtractShortCategory(categoryName);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Warning || (_isSipSorcery && logLevel >= LogLevel.Debug);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            string msg = formatter(state, exception);
            if (string.IsNullOrWhiteSpace(msg) && exception == null) return;

            if (logLevel < LogLevel.Warning && !ContainsSipSorceryKeyword(msg))
            {
                return;
            }

            if (_isSipSorcery && IsHighFrequencyNoise(msg))
            {
                long now = Environment.TickCount64;
                long prev = Interlocked.Read(ref _lastNoisySipWarningTicks);
                if (now - prev < 5_000L ||
                    Interlocked.CompareExchange(ref _lastNoisySipWarningTicks, now, prev) != prev)
                {
                    return;
                }
            }

            var prefix = _isSipSorcery ? $"SIPSorcery/{logLevel}" : $"{_shortCategory}/{logLevel}";
            var fullMsg = exception != null
                ? $"[{prefix}] {msg} ({exception.GetType().Name}: {exception.Message})"
                : $"[{prefix}] {msg}";

            SessionLogWriter.Append(fullMsg);
        }

        private static bool IsHighFrequencyNoise(string message) =>
            message.Contains("old data chunk with TSN", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("SRTCP unprotect failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("did not recognise packet type", StringComparison.OrdinalIgnoreCase);

        private static bool ContainsSipSorceryKeyword(string message)
        {
            foreach (var keyword in SipSorceryKeywords)
            {
                if (message.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string ExtractShortCategory(string category)
        {
            int idx = category.LastIndexOf('.');
            return idx >= 0 && idx + 1 < category.Length ? category[(idx + 1)..] : category;
        }
    }
}
