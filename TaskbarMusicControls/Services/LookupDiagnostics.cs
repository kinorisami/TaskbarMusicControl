using System.Diagnostics;
using System.IO;

namespace TaskbarMusicControls.Services;

internal static class LookupDiagnostics
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMusicControls", "Logs", "lookup.log");
    private const long MaxLogBytes = 512 * 1024;
    private static readonly LogSink Sink = new(LogPath, MaxLogBytes);

    /// <summary>
    /// The selected text never goes into the log: only lengths and errors. A
    /// selection can be private, and the log is the thing most likely to be
    /// shared when something goes wrong.
    /// </summary>
    [Conditional("DEBUG")]
    public static void Write(string message) =>
        Sink.Write($"{DateTimeOffset.Now:O} {message}");

    public static void WriteError(string message) =>
        Sink.Write($"{DateTimeOffset.Now:O} ERROR {message}");
}
