using System.Globalization;

namespace Ricochet.Ftp.Core.Diagnostics;

public enum LogLevel
{
    Info,
    Warn,
    Error,
}

public sealed record LogLine(DateTimeOffset At, LogLevel Level, string Message)
{
    public override string ToString() =>
        $"{At.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {Level.ToString().ToUpperInvariant(),-5} {Message}";
}

/// <summary>
/// The diagnostics log: the last 200 lines in memory for the Settings page,
/// and a daily file under <c>logs\</c> that keeps a week.
/// </summary>
/// <remarks>
/// Nothing secret is ever passed in. Callers log host names and paths, never
/// passwords, keys or secret keys.
/// </remarks>
public static class Log
{
    private const int Keep = 200;
    private static readonly object Gate = new();
    private static readonly LinkedList<LogLine> Recent = new();
    private static string? _folder;

    public static event Action<LogLine>? Written;

    public static IReadOnlyList<LogLine> Lines
    {
        get
        {
            lock (Gate) return Recent.ToList();
        }
    }

    /// <summary>Starts writing to files in <paramref name="folder"/> and
    /// removes logs older than a week.</summary>
    public static void UseFolder(string folder)
    {
        _folder = folder;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var old in new DirectoryInfo(folder).GetFiles("ricochet-*.log")
                .Where(file => file.LastWriteTime < DateTime.Now.AddDays(-7)))
            {
                old.Delete();
            }
        }
        catch (IOException)
        {
            // Logging must never stop the app.
        }
    }

    public static void Info(string message) => Write(LogLevel.Info, message);

    public static void Warn(string message) => Write(LogLevel.Warn, message);

    public static void Error(string message) => Write(LogLevel.Error, message);

    private static void Write(LogLevel level, string message)
    {
        var line = new LogLine(DateTimeOffset.Now, level, message);
        lock (Gate)
        {
            Recent.AddLast(line);
            while (Recent.Count > Keep) Recent.RemoveFirst();

            if (_folder is not null)
            {
                try
                {
                    File.AppendAllText(
                        Path.Combine(_folder, $"ricochet-{line.At:yyyyMMdd}.log"),
                        line + Environment.NewLine);
                }
                catch (IOException)
                {
                    // Logging must never stop the app.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        System.Diagnostics.Debug.WriteLine("[ricochet] " + line);
        Written?.Invoke(line);
    }
}
