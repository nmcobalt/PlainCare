using System.IO;
using System.Text;

namespace PlainCare;

/// <summary>Append-only log of every action that changed something. %LOCALAPPDATA%\PlainCare\actions.log</summary>
public static class ActionLog
{
    private static readonly object Gate = new();

    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlainCare", "actions.log");

    public static void Write(string action, string details)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{action}\t{details.Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}";
                File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break an action.
        }
    }
}
