namespace PlainCare;

public enum Severity { Ok, Info, Warning, Critical }

public sealed record HealthWarning(Severity Severity, string Message, string? SuggestedAction);

public sealed record ExplorerInfo(int Pid, long PrivateBytes, int Handles, int Threads, DateTime StartTime);

public sealed record ProcessGroup(string Name, int Count, long PrivateBytes);

public sealed record HealthSnapshot(
    DateTime TakenAt,
    long CommitUsedBytes,
    long CommitLimitBytes,
    long TotalPhysBytes,
    long AvailablePhysBytes,
    long NonPagedPoolBytes,
    long PagedPoolBytes,
    int SystemHandleCount,
    int ProcessCount,
    TimeSpan Uptime,
    ExplorerInfo? Explorer,
    IReadOnlyList<ProcessGroup> TopGroups,
    IReadOnlyList<HealthWarning> Warnings)
{
    public double CommitPercent => CommitLimitBytes == 0 ? 0 : 100.0 * CommitUsedBytes / CommitLimitBytes;
    public double AvailablePercent => TotalPhysBytes == 0 ? 0 : 100.0 * AvailablePhysBytes / TotalPhysBytes;
}

/// <summary>Where a startup entry comes from. Each maps to one StartupApproved subkey.</summary>
public enum StartupSource
{
    UserRun,            // HKCU\...\CurrentVersion\Run                 -> HKCU\...\StartupApproved\Run
    MachineRun,         // HKLM\...\CurrentVersion\Run                 -> HKLM\...\StartupApproved\Run       (admin to change)
    MachineRun32,       // HKLM\SOFTWARE\WOW6432Node\...\Run           -> HKLM\...\StartupApproved\Run32     (admin to change)
    UserStartupFolder,  // %APPDATA%\...\Start Menu\Programs\Startup    -> HKCU\...\StartupApproved\StartupFolder
    CommonStartupFolder // %ProgramData%\...\Programs\StartUp          -> HKLM\...\StartupApproved\StartupFolder (admin to change)
}

public sealed record StartupEntry(
    string Name,          // value name (Run keys) or file name incl. extension (startup folders)
    string Command,       // command line or .lnk path
    StartupSource Source,
    bool Enabled,
    bool RequiresAdmin);

/// <summary>
/// One application in the "what fills the memory" list: every process of the same program, added up.
/// CloseBlocked / RestartBlocked say why a button is off; null means the action is available.
/// </summary>
public sealed record MemoryApp(
    string Key,               // exe path, or "name:xyz" when Windows hides the path
    string Title,             // friendly name from the exe, e.g. "Brave Browser"
    string ProcessName,
    string? ExePath,
    int ProcessCount,
    long PrivateBytes,
    int WindowCount,          // normal windows; 0 = background or tray
    int HelperCount,          // other programs it started that a forced close ends too
    string HelperSummary,     // e.g. "node ×6, python ×2"
    string? CloseBlocked,
    string? RestartBlocked);

/// <summary>What is left of an app after it was asked to close.</summary>
public sealed record MemoryAppLeft(int Processes, int Windows);

/// <summary>A Windows process tree root the user may choose to end.</summary>
public sealed record ProcessTreeInfo(
    int RootPid,
    string RootName,
    DateTime RootStartTime,
    string ParentName,
    int ProcessCount,
    long TotalPrivateBytes,
    string ChildSummary);  // e.g. "node ×6, uv ×1, python ×2"

/// <summary>A node.exe that listens on a TCP port (a local dev server, an MCP server, a tool's helper…).</summary>
public sealed record NodeServerInfo(
    int Pid,                    // the node.exe that owns the listening socket(s)
    DateTime StartTime,
    IReadOnlyList<int> Ports,
    bool LocalOnly,             // true if every socket binds to 127.0.0.1 / ::1
    string Kind,                // "Next.js (dev)", "Vite", "MCP server", "Node script: server.js"…
    string Project,             // package.json name, or the folder name
    string ProjectDir,          // folder with that package.json, or the working directory
    string LaunchedWith,        // "npm run dev", "npx vite", or the node command itself
    string Host,                // the app that started it: Windows Terminal, VS Code, Claude…
    string CommandLine,
    int KillRootPid,            // the tree that "Κλείσιμο" ends: the npm/npx wrapper if there is one, else Pid
    string KillRootName,
    DateTime KillRootStartTime,
    int TreeProcessCount,
    long TreePrivateBytes)
{
    public int FirstPort => Ports.Count == 0 ? 0 : Ports[0];
    public string PortsText => string.Join(", ", Ports);
    public string Url => Ports.Count == 0 ? "" : $"http://localhost:{Ports[0]}";
    public string ExposureText => LocalOnly ? "μόνο τοπικά" : "και στο δίκτυο";
}

public sealed record CleanupTargetInfo(
    string Id,
    string Title,
    string Description,
    bool RequiresAdmin,
    bool IsExternalTool);   // true = we run/launch a Microsoft or dev tool instead of deleting files ourselves

public sealed record CleanupPreview(
    string TargetId,
    int FileCount,
    long Bytes,
    IReadOnlyList<string> Files,   // exact files that Execute will delete (empty for external tools)
    string Note);

public sealed record CleanupResult(
    string TargetId,
    int DeletedFiles,
    long FreedBytes,
    int SkippedFiles,
    string Note);
