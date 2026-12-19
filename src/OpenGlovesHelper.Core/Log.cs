using System.Collections.Concurrent;

namespace OpenGlovesHelper.Core;

public enum LogLevel
{
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
{
    public override string ToString() => $"{Time:HH:mm:ss.fff} [{Level}] {Message}";
}

/// <summary>Small in-memory + file log shared by the whole helper.</summary>
public static class Log
{
    private const int MaxEntries = 2000;
    private static readonly ConcurrentQueue<LogEntry> Entries = new();
    private static readonly object FileLock = new();
    private static string? _filePath;

    public static event Action<LogEntry>? EntryAdded;

    public static string? FilePath => _filePath;

    public static void UseFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // keep one previous session's log around for diagnostics
        if (File.Exists(path)) File.Copy(path, Path.ChangeExtension(path, ".previous.log"), true);
        File.WriteAllText(path, "");
        _filePath = path;
    }

    public static void Info(string message) => Add(LogLevel.Info, message);
    public static void Warn(string message) => Add(LogLevel.Warning, message);
    public static void Error(string message) => Add(LogLevel.Error, message);

    public static IReadOnlyList<LogEntry> Snapshot() => Entries.ToArray();

    private static void Add(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        Entries.Enqueue(entry);
        while (Entries.Count > MaxEntries) Entries.TryDequeue(out _);

        if (_filePath != null)
        {
            lock (FileLock)
            {
                try
                {
                    File.AppendAllText(_filePath, entry + Environment.NewLine);
                }
                catch
                {
                    // logging must never take the app down
                }
            }
        }

        EntryAdded?.Invoke(entry);
    }
}
