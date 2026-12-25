using System.IO;
using System.Security;
using Microsoft.Win32;

namespace PlainCare.Services;

/// <summary>
/// Startup apps on/off through the StartupApproved keys (same as Task Manager).
/// Only the StartupApproved binary values are ever written; Run values and startup-folder files are never touched.
/// </summary>
public sealed class StartupManager
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunPath32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedBase = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    private const string AdminMessage = "Χρειάζεται εκτέλεση ως διαχειριστής.";

    private sealed record SourceInfo(
        StartupSource Source,
        RegistryHive Hive,
        string? RunKeyPath,        // null for startup folders
        string ApprovedSubKey,     // under ApprovedBase
        bool RequiresAdmin);

    private static readonly SourceInfo[] Sources =
    {
        new(StartupSource.UserRun, RegistryHive.CurrentUser, RunPath, "Run", false),
        new(StartupSource.MachineRun, RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Run", true),
        new(StartupSource.MachineRun32, RegistryHive.LocalMachine, RunPath32, "Run32", true),
        new(StartupSource.UserStartupFolder, RegistryHive.CurrentUser, null, "StartupFolder", false),
        new(StartupSource.CommonStartupFolder, RegistryHive.LocalMachine, null, "StartupFolder", true),
    };

    /// <summary>Antivirus / Windows Security entries: listed, but never switched off by this app.</summary>
    private static readonly string[] SecurityMarkers =
    {
        "SecurityHealth", "Windows Defender", "MsMpEng", "Bdagent", "Bitdefender", "bdservicehost",
        "Kaspersky", "avp.exe", "ESET", "egui.exe", "Avast", "AVG", "Norton", "McAfee", "Malwarebytes", "Sophos",
    };

    public static bool IsSecuritySoftware(StartupEntry e) =>
        LooksLikeSecurity(e.Name) || LooksLikeSecurity(e.Command);

    internal static bool LooksLikeSecurity(string text) =>
        SecurityMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static SourceInfo Info(StartupSource source) => Sources.First(s => s.Source == source);

    private static RegistryKey BaseKey(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

    public IReadOnlyList<StartupEntry> List()
    {
        var result = new List<StartupEntry>();
        foreach (var info in Sources)
        {
            try
            {
                if (info.RunKeyPath is not null) ListRun(info, result);
                else ListFolder(info, result);
            }
            catch
            {
                // One unreadable source must not hide the others.
            }
        }
        return result.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static void ListRun(SourceInfo info, List<StartupEntry> result)
    {
        using var baseKey = BaseKey(info.Hive);
        using var run = baseKey.OpenSubKey(info.RunKeyPath!, writable: false);
        if (run is null) return;
        using var approved = baseKey.OpenSubKey($@"{ApprovedBase}\{info.ApprovedSubKey}", writable: false);

        foreach (var name in run.GetValueNames())
        {
            try
            {
                if (name.Length == 0) continue;
                string command = run.GetValue(name)?.ToString() ?? "";
                result.Add(new StartupEntry(name, command, info.Source, IsEnabled(approved, name), info.RequiresAdmin));
            }
            catch
            {
                // Skip this one entry.
            }
        }
    }

    private static void ListFolder(SourceInfo info, List<StartupEntry> result)
    {
        var folder = Environment.GetFolderPath(info.Source == StartupSource.UserStartupFolder
            ? Environment.SpecialFolder.Startup
            : Environment.SpecialFolder.CommonStartup);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;

        using var baseKey = BaseKey(info.Hive);
        using var approved = baseKey.OpenSubKey($@"{ApprovedBase}\{info.ApprovedSubKey}", writable: false);

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            try
            {
                string name = Path.GetFileName(file);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new StartupEntry(name, file, info.Source, IsEnabled(approved, name), info.RequiresAdmin));
            }
            catch
            {
                // Skip this one entry.
            }
        }
    }

    /// <summary>Missing key/value or an even first byte = enabled; odd first byte = disabled.</summary>
    private static bool IsEnabled(RegistryKey? approved, string name)
    {
        if (approved is null) return true;
        try
        {
            if (approved.GetValue(name) is byte[] { Length: > 0 } data)
                return (data[0] & 1) == 0;
        }
        catch
        {
            // Unreadable: treat as the default (enabled).
        }
        return true;
    }

    /// <summary>Throws UnauthorizedAccessException when the entry needs admin and the app is not elevated.</summary>
    public void SetEnabled(StartupEntry entry, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (IsSecuritySoftware(entry))
            throw new InvalidOperationException("Λογισμικό ασφαλείας: δεν αλλάζει από εδώ.");

        if (entry.RequiresAdmin && !ProcessTools.IsElevated)
            throw new UnauthorizedAccessException(AdminMessage);

        var info = Info(entry.Source);

        byte[] data;
        if (enabled)
        {
            data = new byte[12];
            data[0] = 0x02;
        }
        else
        {
            data = new byte[12];
            data[0] = 0x03;
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
        }

        try
        {
            using var baseKey = BaseKey(info.Hive);
            using var approved = baseKey.CreateSubKey($@"{ApprovedBase}\{info.ApprovedSubKey}", writable: true)
                                 ?? throw new UnauthorizedAccessException(AdminMessage);
            approved.SetValue(entry.Name, data, RegistryValueKind.Binary);
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException(AdminMessage);
        }
        catch (SecurityException)
        {
            throw new UnauthorizedAccessException(AdminMessage);
        }

        ActionLog.Write("startup", $"{entry.Source} '{entry.Name}' enabled={enabled}");
    }
}
