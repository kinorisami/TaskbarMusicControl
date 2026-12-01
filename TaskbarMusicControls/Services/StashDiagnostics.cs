using System.Diagnostics;
using System.IO;

namespace TaskbarMusicControls.Services;

internal static class StashDiagnostics
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMusicControls", "Logs", "stash.log");
    private const long MaxLogBytes = 512 * 1024;
    private static readonly LogSink Sink = new(LogPath, MaxLogBytes);

    [Conditional("DEBUG")]
    public static void Write(string message) =>
        Sink.Write($"{DateTimeOffset.Now:O} {message}");

    /// <summary>
    /// A failed drop or drag leaves the user with nothing on screen and no way
    /// to tell why, so errors survive a release build like the artwork ones.
    /// </summary>
    public static void WriteError(string message) =>
        Sink.Write($"{DateTimeOffset.Now:O} ERROR {message}");
}
