using System.Diagnostics;
using System.Security.Principal;

namespace PlainCare.Services;

/// <summary>
/// Restart Explorer and end a process tree the user picked. Nothing here runs on its own:
/// every call comes from a button the user pressed after a confirmation dialog.
/// </summary>
public static class ProcessTools
{
    /// <summary>Never offered and never ended: Windows itself, security software, the shell.</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "secure system", "memory compression", "smss", "csrss", "wininit",
        "winlogon", "services", "lsass", "lsaiso", "svchost", "dwm", "fontdrvhost", "sihost", "ctfmon",
        "explorer", "startmenuexperiencehost", "shellexperiencehost", "searchhost", "textinputhost",
        "runtimebroker", "audiodg", "spoolsv", "searchindexer", "wudfhost", "dllhost", "taskhostw",
        "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray", "mpdefendercoreservice",
        "bdservicehost", "bdagent", "bdredline", "vsserv", "bdntwrk", "epsecurityservice", "epprotectedservice",
        "plaincare",
    };

    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    // ---------------- Restart Explorer ----------------

    /// <summary>
    /// Ends the explorer.exe that runs the taskbar and starts it again. Open File Explorer windows close.
    /// Returns a short message for the UI.
    /// </summary>
    public static async Task<string> RestartExplorerAsync()
    {
        int pid = Native.GetShellProcessId();
        Process? shell = null;
        if (pid != 0)
        {
            try { shell = Process.GetProcessById(pid); } catch (ArgumentException) { }
        }
        if (shell is not null && !shell.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            shell = null; // some other shell replacement: do not touch it

        string before = "";
        if (shell is not null)
        {
            before = $"pid={shell.Id} handles={shell.HandleCount} private={shell.PrivateMemorySize64 / (1024 * 1024)}MB";
            shell.Kill();
            try { await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { }
        }

        // Windows normally restarts the shell itself (AutoRestartShell). Give it a few seconds, then start it.
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(250);
            if (Native.GetShellProcessId() != 0) break;
        }
        bool startedByUs = false;
        if (Native.GetShellProcessId() == 0)
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            startedByUs = true;
        }

        ActionLog.Write("restart-explorer", $"{before} startedByUs={startedByUs}");
        return shell is null ? "Δεν βρέθηκε το Explorer· ξεκίνησε ξανά." : "Ο Explorer ξεκίνησε ξανά.";
    }

    // ---------------- Heavy process trees ----------------

    internal sealed class Node
    {
        public int Pid;
        public int ParentPid;
        public string Name = "";
        public long Private;
        public DateTime? Start;
        public int Session = -1;
        public readonly List<Node> Children = new();
        public Node? Parent;
    }

    /// <summary>
    /// Process trees whose total private memory is at least <paramref name="minBytes"/>.
    /// Trees that contain a protected process, the shell or this app are left out.
    /// Nested trees are listed too (an app and each of its sessions), so ParentName tells them apart.
    /// </summary>
    public static IReadOnlyList<ProcessTreeInfo> ListHeavyTrees(long minBytes = 300L * 1024 * 1024, int max = 40)
    {
        var nodes = BuildTree();
        int self = Environment.ProcessId;
        int shellPid = Native.GetShellProcessId();

        var result = new List<ProcessTreeInfo>();
        foreach (var n in nodes.Values)
        {
            if (n.Start is null || IsProtected(n.Name)) continue;
            var all = Flatten(n).ToList();
            if (all.Any(x => x.Pid == self || x.Pid == shellPid || IsProtected(x.Name))) continue;

            long total = all.Sum(x => x.Private);
            if (total < minBytes || all.Count < 2) continue;

            var summary = string.Join(", ", all.Skip(1)
                .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Take(4)
                .Select(g => $"{g.Key} ×{g.Count()}"));

            result.Add(new ProcessTreeInfo(n.Pid, n.Name, n.Start.Value, n.Parent?.Name ?? "—",
                all.Count, total, summary));
        }

        return result.OrderByDescending(t => t.TotalPrivateBytes).Take(max).ToList();
    }

    /// <summary>
    /// Ends the tree only if its root is still the same process (same pid, name and start time).
    /// </summary>
    public static string EndTree(ProcessTreeInfo tree)
    {
        if (IsProtected(tree.RootName)) return "Προστατευμένη διεργασία· δεν τερματίστηκε.";

        Process p;
        try { p = Process.GetProcessById(tree.RootPid); }
        catch (ArgumentException) { return "Η διεργασία έχει ήδη κλείσει."; }

        DateTime start;
        try { start = p.StartTime; }
        catch { return "Δεν επιβεβαιώνεται η διεργασία· δεν τερματίστηκε."; }

        if (!p.ProcessName.Equals(tree.RootName, StringComparison.OrdinalIgnoreCase)
            || Math.Abs((start - tree.RootStartTime).TotalSeconds) > 1)
            return "Η διεργασία άλλαξε από την τελευταία ανανέωση· ανανέωσε τη λίστα.";

        try
        {
            int alive = KillTree(tree.RootPid);
            ActionLog.Write(alive == 0 ? "end-tree" : "end-tree-failed",
                $"{tree.RootName} pid={tree.RootPid} procs={tree.ProcessCount} alive={alive} " +
                $"private={tree.TotalPrivateBytes / (1024 * 1024)}MB [{tree.ChildSummary}]");
            return alive == 0
                ? $"Τερματίστηκε: {tree.RootName} και {tree.ProcessCount - 1} θυγατρικές."
                : $"Δεν έκλεισε πλήρως: {alive} διεργασίες της ομάδας {tree.RootName} τρέχουν ακόμη.";
        }
        catch (Exception ex)
        {
            return "Αποτυχία: " + ex.Message;
        }
    }

    /// <summary>
    /// Ends a process and all its descendants (never a protected one or this app); returns how many are still running afterwards.
    /// Process.Kill(entireProcessTree: true) is not enough here: it looks for children after killing the parent,
    /// and npm's cmd.exe shim is gone by then, so the real server below it was left running as an orphan.
    /// </summary>
    internal static int KillTree(int rootPid)
    {
        return BuildTree().TryGetValue(rootPid, out var root) ? KillNodes(Flatten(root)) : 0;
    }

    /// <summary>Ends exactly these processes (never a protected one or this app); returns how many are still running.</summary>
    internal static int KillNodes(IEnumerable<Node> nodes)
    {
        // Open every process before ending any: an open handle also keeps its pid from being reused.
        var targets = new List<Process>();
        try
        {
            foreach (var n in nodes)
            {
                if (n.Pid == Environment.ProcessId || IsProtected(n.Name)) continue;
                Process? p = null;
                try
                {
                    p = Process.GetProcessById(n.Pid);
                    if (n.Start is null || p.StartTime != n.Start) { p.Dispose(); continue; }
                    _ = p.SafeHandle;
                    targets.Add(p);
                }
                catch { p?.Dispose(); } // ended in the meantime, or not ours to open
            }

            foreach (var p in targets)
            {
                try { p.Kill(); } catch { } // already gone, or access denied: counted below
            }

            int alive = 0;
            foreach (var p in targets)
            {
                try { if (!p.WaitForExit(3000)) alive++; } catch { alive++; }
            }
            return alive;
        }
        finally
        {
            foreach (var p in targets) p.Dispose();
        }
    }

    internal static bool IsProtected(string name) => Protected.Contains(name);

    private static IEnumerable<Node> Flatten(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            foreach (var c in n.Children) stack.Push(c);
        }
    }

    internal static Dictionary<int, Node> BuildTree()
    {
        var parents = Native.SnapshotProcesses().ToDictionary(e => e.Pid, e => e.ParentPid);
        var nodes = new Dictionary<int, Node>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                var n = new Node { Pid = p.Id, Name = p.ProcessName, ParentPid = parents.GetValueOrDefault(p.Id, -1) };
                try { n.Private = p.PrivateMemorySize64; } catch { }
                try { n.Start = p.StartTime; } catch { }
                try { n.Session = p.SessionId; } catch { }
                nodes[n.Pid] = n;
            }
        }

        foreach (var n in nodes.Values)
        {
            if (n.ParentPid <= 0 || n.ParentPid == n.Pid || !nodes.TryGetValue(n.ParentPid, out var parent)) continue;
            // A reused pid: the "parent" started after the child, so it is not the real parent.
            if (n.Start is not null && parent.Start is not null && parent.Start > n.Start) continue;
            n.Parent = parent;
            parent.Children.Add(n);
        }
        return nodes;
    }
}
