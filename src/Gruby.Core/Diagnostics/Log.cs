using System.Collections.Concurrent;
using System.Text;

namespace Gruby.Core.Diagnostics;

public enum LogLevel { Trace, Debug, Info, Warn, Error }

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Category, string Message);

/// <summary>
/// Small dependency-free logger: in-memory ring buffer (for the dashboard) plus an optional rolling file.
/// Never log secrets: callers must redact (see <see cref="Security.SecretRedactor"/>).
/// </summary>
public static class Log
{
    private const int RingSize = 2000;
    private static readonly ConcurrentQueue<LogEntry> Ring = new();
    private static readonly object FileLock = new();
    private static string? _filePath;
    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static event Action<LogEntry>? EntryWritten;

    public static void UseFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 5 * 1024 * 1024)
            {
                var old = path + ".1";
                if (File.Exists(old)) File.Delete(old);
                File.Move(path, old);
            }
        }
        catch { /* best effort rotation */ }
        _filePath = path;
    }

    public static IReadOnlyList<LogEntry> Snapshot() => Ring.ToArray();

    public static void Write(LogLevel level, string category, string message)
    {
        if (level < MinimumLevel) return;
        message = Security.SecretRedactor.Redact(message);
        var e = new LogEntry(DateTimeOffset.Now, level, category, message);
        Ring.Enqueue(e);
        while (Ring.Count > RingSize && Ring.TryDequeue(out _)) { }
        if (_filePath is not null)
        {
            lock (FileLock)
            {
                try { File.AppendAllText(_filePath, $"{e.Time:yyyy-MM-dd HH:mm:ss.fff} [{level}] {category}: {message}{Environment.NewLine}", Encoding.UTF8); }
                catch { /* never crash on logging */ }
            }
        }
        try { EntryWritten?.Invoke(e); } catch { }
    }

    public static void Debug(string cat, string msg) => Write(LogLevel.Debug, cat, msg);
    public static void Info(string cat, string msg) => Write(LogLevel.Info, cat, msg);
    public static void Warn(string cat, string msg) => Write(LogLevel.Warn, cat, msg);
    public static void Error(string cat, string msg, Exception? ex = null) =>
        Write(LogLevel.Error, cat, ex is null ? msg : $"{msg}: {ex.GetType().Name}: {ex.Message}");
}
