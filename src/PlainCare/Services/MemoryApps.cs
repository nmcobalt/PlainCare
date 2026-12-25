using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;

namespace PlainCare.Services;

/// <summary>
/// The applications that hold the most memory, and closing or restarting one of them.
/// Closing starts politely (the same as pressing X, so the app can ask to save). Ending it by force is a
/// separate call that the UI makes only after the user has said yes to that too.
/// </summary>
public static class MemoryApps
{
    public const int TopCount = 10;

    private const string WebView = "msedgewebview2";

    /// <summary>Windows plumbing that other programs live in. Kept apart from ProcessTools' own list, which also hides whole trees.</summary>
    private static readonly HashSet<string> WindowsPlumbing = new(StringComparer.OrdinalIgnoreCase)
    {
        "applicationframehost", "conhost", "openconsole", "vmmem", "vmmemwsl", "vmwp", "vmcompute",
    };

    /// <summary>Arguments that only make sense when something else starts the app: a plain start is right for a user.</summary>
    private static readonly string[] NotForUserStart = { "-Embedding", "/automation", "--no-startup-window", "-ServerName:" };

    private sealed class Group
    {
        public required string Key;
        public required string ProcessName;
        public string? Path;
        public readonly List<ProcessTools.Node> Nodes = new();
        public readonly List<Native.AppWindow> Windows = new();
        public long Bytes => Nodes.Sum(n => n.Private);
        public bool IsExplorer => ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>How to start an app again. AppId is set for Microsoft Store (packaged) apps.</summary>
    public sealed record LaunchItem(string Path, string Arguments, string WorkingDirectory, string? AppId);

    // ---------------- List ----------------

    /// <summary>Read-only. The heaviest applications by private memory.</summary>
    public static IReadOnlyList<MemoryApp> ListTop(int count = TopCount)
    {
        var groups = Snapshot(out var windowPids);
        return groups.Values
            .OrderByDescending(g => g.Bytes)
            .Take(count)
            .Select(g => Describe(g, windowPids))
            .ToList();
    }

    private static MemoryApp Describe(Group g, HashSet<int> windowPids)
    {
        // conhost comes with every command-line program and says nothing to the user.
        var helpers = Helpers(g, windowPids).Where(h => !h.Name.Equals("conhost", StringComparison.OrdinalIgnoreCase)).ToList();
        string? closeBlocked = CloseBlockedReason(g);
        return new MemoryApp(g.Key, FriendlyName(g), g.ProcessName, g.Path, g.Nodes.Count, g.Bytes, g.Windows.Count,
            helpers.Count,
            string.Join(", ", helpers.GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Count()).Take(4).Select(x => $"{x.Key} ×{x.Count()}")),
            closeBlocked,
            g.IsExplorer ? null : closeBlocked ?? RestartBlockedReason(g, windowPids));
    }

    private static Dictionary<string, Group> Snapshot(out HashSet<int> windowPids)
    {
        var nodes = ProcessTools.BuildTree();
        var windows = Native.GetAppWindows().ToLookup(w => w.Pid);
        windowPids = windows.Select(w => w.Key).ToHashSet();

        var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes.Values)
        {
            if (n.Pid == 0) continue;
            var owner = Owner(n);
            string? path = Native.GetProcessPath(owner.Pid);
            string key = path ?? "name:" + owner.Name;
            if (!groups.TryGetValue(key, out var g))
                groups[key] = g = new Group { Key = key, ProcessName = owner.Name, Path = path };
            g.Nodes.Add(n);
            g.Windows.AddRange(windows[n.Pid]);
        }
        return groups;
    }

    /// <summary>WebView2 is a browser that lives inside other apps (Teams, Outlook…): its memory belongs to that app.</summary>
    private static ProcessTools.Node Owner(ProcessTools.Node n)
    {
        var owner = n;
        while (owner.Name.Equals(WebView, StringComparison.OrdinalIgnoreCase) && owner.Parent is not null) owner = owner.Parent;
        return owner;
    }

    private static string FriendlyName(Group g)
    {
        if (g.ProcessName.Equals("svchost", StringComparison.OrdinalIgnoreCase)) return "Υπηρεσίες των Windows";
        if (g.Path is null) return g.ProcessName;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(g.Path);
            foreach (var name in new[] { info.FileDescription, info.ProductName })
                if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        }
        catch { } // file gone or unreadable
        return g.ProcessName;
    }

    // ---------------- What is allowed ----------------

    private static string? CloseBlockedReason(Group g)
    {
        if (g.Nodes.Any(n => n.Pid == Environment.ProcessId)) return "Αυτό είναι το ίδιο το PlainCare.";
        if (g.IsExplorer) return "Ο Explorer δεν κλείνει, μόνο ξεκινάει ξανά.";
        if (IsWindowsOrSecurity(g)) return "Το χρειάζονται τα Windows ή το antivirus.";
        if (g.Nodes.Any(n => n.Session == 0)) return "Υπηρεσία του συστήματος, δεν κλείνει από εδώ.";
        if (g.Nodes.Any(n => !Native.CanTerminate(n.Pid))) return "Τα Windows δεν επιτρέπουν να κλείσει χωρίς δικαιώματα διαχειριστή.";
        return null;
    }

    private static bool IsWindowsOrSecurity(Group g)
    {
        if (g.Nodes.Any(n => ProcessTools.IsProtected(n.Name)) || ProcessTools.IsProtected(g.ProcessName)
            || WindowsPlumbing.Contains(g.ProcessName)) return true;
        if (g.Path is null) return false;

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";
        if (g.Windows.Count == 0 && g.Path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) return true;

        if (StartupManager.LooksLikeSecurity(g.Path)) return true;
        try { return StartupManager.LooksLikeSecurity(FileVersionInfo.GetVersionInfo(g.Path).CompanyName ?? ""); }
        catch { return false; }
    }

    private static string? RestartBlockedReason(Group g, HashSet<int> windowPids)
    {
        if (ProcessTools.IsElevated)
            return "Το PlainCare τρέχει ως διαχειριστής και θα άνοιγε κι αυτή την εφαρμογή ως διαχειριστής.";
        return PlanLaunch(g, windowPids).Count > 0 ? null : "Την ξεκινάει άλλο πρόγραμμα, δεν ανοίγει μόνη της.";
    }

    /// <summary>
    /// The start commands of the running app. Empty when it is not something a user starts: a helper such as node or
    /// python belongs to the program that started it, and would come back without it.
    /// </summary>
    private static List<LaunchItem> PlanLaunch(Group g, HashSet<int> windowPids)
    {
        if (g.Path is null || !File.Exists(g.Path)) return new();

        var members = g.Nodes.Select(n => n.Pid).ToHashSet();
        var roots = g.Nodes.Where(n => (n.Parent is null || !members.Contains(n.Parent.Pid))
                                       && n.Name.Equals(g.ProcessName, StringComparison.OrdinalIgnoreCase)).ToList();

        var withWindow = roots.Where(r => Subtree(r, c => members.Contains(c.Pid)).Any(n => windowPids.Contains(n.Pid))).ToList();
        if (withWindow.Count > 0) roots = withWindow;
        else if (!IsWindowedExe(g.Path)) return new();
        else roots = roots.Where(r => r.Parent is null || StartsUserApps(r.Parent.Name)).ToList();

        return roots.Select(r => ToLaunchItem(r.Pid, g.Path)).Distinct().Take(10).ToList();
    }

    private static bool StartsUserApps(string parent) =>
        parent.ToLowerInvariant() is "explorer" or "sihost" or "svchost" or "userinit";

    private static LaunchItem ToLaunchItem(int pid, string path)
    {
        string folder = Path.GetDirectoryName(path) ?? "";
        string? appId = Native.GetAppUserModelId(pid);
        if (appId is not null) return new LaunchItem(path, "", folder, appId);

        string args = Native.GetRestartArguments(pid) ?? ArgumentsOf(Native.GetCommandLine(pid) ?? "", path);
        if (NotForUserStart.Any(x => args.Contains(x, StringComparison.OrdinalIgnoreCase))) args = "";

        string? current = Native.GetCurrentDirectory(pid);
        return new LaunchItem(path, args, Directory.Exists(current) ? current! : folder, null);
    }

    /// <summary>The command line without the program itself.</summary>
    internal static string ArgumentsOf(string commandLine, string exePath)
    {
        string s = commandLine.TrimStart();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end < 0 ? "" : s[(end + 1)..].Trim();
        }
        // An unquoted path may itself contain spaces.
        if (s.StartsWith(exePath, StringComparison.OrdinalIgnoreCase)) return s[exePath.Length..].Trim();
        int space = s.IndexOf(' ');
        return space < 0 ? "" : s[space..].Trim();
    }

    /// <summary>True for a program with its own windows, false for a command-line one.</summary>
    private static bool IsWindowedExe(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(file);
            return pe.PEHeaders.PEHeader?.Subsystem == Subsystem.WindowsGui;
        }
        catch { return false; }
    }

    // ---------------- Close and restart ----------------

    /// <summary>Presses X on every window of the app and waits for it to end. Ends nothing by force.</summary>
    public static async Task<MemoryAppLeft> AskToCloseAsync(MemoryApp app, int waitSeconds = 8)
    {
        var g = Find(app.Key);
        if (g is null) return new MemoryAppLeft(0, 0);
        if (CloseBlockedReason(g) is { } reason) throw new InvalidOperationException(reason);

        foreach (var w in g.Windows) Native.AskToClose(w.Handle);

        var clock = Stopwatch.StartNew();
        while (g.Windows.Count > 0 && clock.Elapsed.TotalSeconds < waitSeconds)
        {
            await Task.Delay(500);
            g = Find(app.Key);
            if (g is null) break;
        }

        ActionLog.Write("close-app", $"{app.ProcessName} procs={app.ProcessCount} private={app.PrivateBytes / (1024 * 1024)}MB " +
                                     $"left={g?.Nodes.Count ?? 0}");
        return new MemoryAppLeft(g?.Nodes.Count ?? 0, g?.Windows.Count ?? 0);
    }

    /// <summary>Ends what is left of the app, and the windowless helpers it started. Returns how many are still running.</summary>
    public static int ForceClose(MemoryApp app)
    {
        var groups = Snapshot(out var windowPids);
        if (!groups.TryGetValue(app.Key, out var g)) return 0;
        if (CloseBlockedReason(g) is { } reason) throw new InvalidOperationException(reason);

        var targets = g.Nodes.Concat(Helpers(g, windowPids)).ToList();
        int alive = ProcessTools.KillNodes(targets);
        ActionLog.Write(alive == 0 ? "force-close-app" : "force-close-app-failed",
            $"{app.ProcessName} procs={targets.Count} alive={alive}");
        return alive;
    }

    /// <summary>Must be read while the app still runs. Throws if it cannot be started again.</summary>
    public static IReadOnlyList<LaunchItem> GetLaunchPlan(MemoryApp app)
    {
        var groups = Snapshot(out var windowPids);
        if (!groups.TryGetValue(app.Key, out var g)) throw new InvalidOperationException("Η εφαρμογή έχει ήδη κλείσει.");
        if ((CloseBlockedReason(g) ?? RestartBlockedReason(g, windowPids)) is { } reason) throw new InvalidOperationException(reason);
        return PlanLaunch(g, windowPids);
    }

    /// <summary>Starts the app again; true once it is seen running.</summary>
    public static async Task<bool> LaunchAsync(MemoryApp app, IReadOnlyList<LaunchItem> plan)
    {
        foreach (var item in plan)
        {
            var start = item.AppId is not null
                ? new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\" + item.AppId)
                : new ProcessStartInfo(item.Path, item.Arguments) { WorkingDirectory = item.WorkingDirectory };
            start.UseShellExecute = true;
            Process.Start(start)?.Dispose();
        }

        bool running = false;
        for (int i = 0; i < 30 && !running; i++)
        {
            await Task.Delay(500);
            var found = Process.GetProcessesByName(app.ProcessName); // by name: an update may have moved the exe
            running = found.Length > 0;
            foreach (var p in found) p.Dispose();
        }
        ActionLog.Write(running ? "restart-app" : "restart-app-failed", app.ProcessName);
        return running;
    }

    private static Group? Find(string key) => Snapshot(out _).GetValueOrDefault(key);

    /// <summary>
    /// Other programs the app started (node, python, shells…). Anything with its own window is left alone, with all it
    /// started: a browser opened from a link in a chat app is not part of the chat app.
    /// </summary>
    private static List<ProcessTools.Node> Helpers(Group g, HashSet<int> windowPids)
    {
        var members = g.Nodes.Select(n => n.Pid).ToHashSet();
        return g.Nodes
            .SelectMany(n => Subtree(n, c => !members.Contains(c.Pid) && c.Pid != Environment.ProcessId && c.Session != 0
                                             && !windowPids.Contains(c.Pid) && !ProcessTools.IsProtected(c.Name)
                                             && !StartupManager.LooksLikeSecurity(c.Name)).Skip(1))
            .DistinctBy(n => n.Pid)
            .ToList();
    }

    /// <summary>The node first, then its descendants, not going below a child that <paramref name="follow"/> rejects.</summary>
    private static IEnumerable<ProcessTools.Node> Subtree(ProcessTools.Node root, Func<ProcessTools.Node, bool> follow)
    {
        var stack = new Stack<ProcessTools.Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            foreach (var c in n.Children.Where(follow)) stack.Push(c);
        }
    }
}
