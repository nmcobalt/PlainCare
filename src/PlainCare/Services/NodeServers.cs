using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PlainCare.Services;

/// <summary>
/// Finds node.exe processes that listen on a TCP port and says what each one is.
/// Ending one only happens from a button the user pressed after a confirmation dialog.
/// </summary>
public static class NodeServers
{
    private sealed class Proc
    {
        public int Pid;
        public int ParentPid;
        public string Name = "";          // without ".exe", lower case
        public DateTime? Start;
        public long Private;
        public Proc? Parent;
        public readonly List<Proc> Children = new();
        public string? CmdCache;
        public bool CmdRead;
    }

    /// <summary>Shells that npm/npx put between the wrapper and the real server.</summary>
    private static readonly HashSet<string> ShimShells = new(StringComparer.OrdinalIgnoreCase) { "cmd", "sh", "bash" };

    /// <summary>Process names that are only plumbing when we look for "who started this".</summary>
    private static readonly HashSet<string> Plumbing = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "cmd", "sh", "bash", "conhost", "openconsole", "powershell", "pwsh", "npm", "npx", "pnpm", "yarn", "bun",
    };

    private static readonly Dictionary<string, string> HostNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["windowsterminal"] = "Windows Terminal",
        ["code"] = "VS Code",
        ["code - insiders"] = "VS Code Insiders",
        ["cursor"] = "Cursor",
        ["windsurf"] = "Windsurf",
        ["claude"] = "Claude",
        ["devenv"] = "Visual Studio",
        ["rider64"] = "Rider",
        ["webstorm64"] = "WebStorm",
        ["idea64"] = "IntelliJ IDEA",
        ["explorer"] = "Explorer (διπλό κλικ / συντόμευση)",
        ["services"] = "Υπηρεσία Windows",
        ["svchost"] = "Windows",
        ["pm2"] = "pm2",
    };

    public static IReadOnlyList<NodeServerInfo> List()
    {
        var procs = BuildTree();
        var byPid = Native.GetTcpListeners()
            .Where(l => procs.TryGetValue(l.Pid, out var p) && p.Name == "node")
            .GroupBy(l => l.Pid);

        var result = new List<NodeServerInfo>();
        foreach (var g in byPid)
        {
            var p = procs[g.Key];
            if (p.Start is null) continue;

            var ports = g.Select(l => l.Port).Distinct().OrderBy(x => x).ToList();
            bool localOnly = g.All(l => l.Address is "127.0.0.1" or "::1" || l.Address.StartsWith("127.", StringComparison.Ordinal));

            string cmd = Cmd(p) ?? "";
            string? cwd = Native.GetCurrentDirectory(p.Pid);
            var launcher = FindLauncher(p);
            string launchedWith = launcher is null ? ShortNodeCommand(cmd) : LauncherText(Cmd(launcher) ?? "");
            var killRoot = FindKillRoot(p);

            var (project, projectDir) = FindProject(cmd, cwd);
            string kind = Describe(cmd + " " + (launcher is null ? "" : Cmd(launcher)), launchedWith);
            string host = FindHost(p);

            // A node.exe shipped inside an installed app (…\resources\node\node.exe) is part of that app.
            var nodeExe = SplitArgs(cmd).FirstOrDefault() ?? "";
            if (nodeExe.Contains(@"\resources\", StringComparison.OrdinalIgnoreCase) && kind.StartsWith("Node", StringComparison.Ordinal))
                kind = "Μέρος της εφαρμογής " + host;

            var tree = Flatten(killRoot).ToList();
            result.Add(new NodeServerInfo(
                p.Pid, p.Start.Value, ports, localOnly, kind, project, projectDir, launchedWith,
                host, cmd, killRoot.Pid, killRoot.Name, killRoot.Start ?? p.Start.Value,
                tree.Count, tree.Sum(x => x.Private)));
        }

        return result.OrderBy(r => r.Ports.FirstOrDefault()).ToList();
    }

    /// <summary>
    /// Ends the server's tree (its npm/npx wrapper and everything under it), after checking that the root
    /// and the listening node are still the same processes the user saw.
    /// </summary>
    public static string Stop(NodeServerInfo s)
    {
        if (!SameProcess(s.Pid, "node", s.StartTime))
            return $":{s.PortsText} — έχει ήδη κλείσει ή άλλαξε· ανανέωσε τη λίστα.";

        Process root;
        try { root = Process.GetProcessById(s.KillRootPid); }
        catch (ArgumentException) { return $":{s.PortsText} — έχει ήδη κλείσει."; }

        using (root)
        {
            try
            {
                if (!root.ProcessName.Equals(s.KillRootName, StringComparison.OrdinalIgnoreCase)
                    || Math.Abs((root.StartTime - s.KillRootStartTime).TotalSeconds) > 1)
                    return $":{s.PortsText} — η διεργασία άλλαξε· ανανέωσε τη λίστα.";

                int alive = ProcessTools.KillTree(s.KillRootPid);
                bool stopped = alive == 0 && !SameProcess(s.Pid, "node", s.StartTime);
                ActionLog.Write(stopped ? "stop-node-server" : "stop-node-server-failed",
                    $"ports={s.PortsText} kind={s.Kind} project={s.Project} root={s.KillRootName} pid={s.KillRootPid} " +
                    $"node={s.Pid} procs={s.TreeProcessCount} alive={alive} cmd={s.CommandLine}");
                return stopped
                    ? $"Έκλεισε: {s.Kind} στη θύρα {s.PortsText}."
                    : $":{s.PortsText} — δεν έκλεισε πλήρως ({alive} διεργασίες τρέχουν ακόμη).";
            }
            catch (Exception ex)
            {
                return $":{s.PortsText} — αποτυχία: {ex.Message}";
            }
        }
    }

    // ---------------- what is it ----------------

    /// <summary>Best guess at the tool behind a node command line.</summary>
    internal static string Describe(string commandLines, string launchedWith)
    {
        var c = commandLines.Replace('\\', '/').ToLowerInvariant();
        bool dev = c.Contains(" dev") || c.Contains("--dev") || c.Contains(" serve") || c.Contains(" start:dev");

        if (c.Contains("/next/") || c.Contains(" next ") || c.EndsWith(" next") || c.Contains("next dev") || c.Contains("next start"))
            return c.Contains("next start") || c.Contains("/next start") ? "Next.js (production)" : "Next.js dev server";
        if (c.Contains("/nuxt") || c.Contains("nuxi")) return "Nuxt dev server";
        if (c.Contains("/astro/") || c.Contains("astro dev")) return "Astro dev server";
        if (c.Contains("@remix-run") || c.Contains("remix dev")) return "Remix dev server";
        if (c.Contains("@sveltejs/kit") || c.Contains("svelte-kit")) return "SvelteKit dev server";
        if (c.Contains("storybook")) return "Storybook";
        if (c.Contains("@angular/cli") || c.Contains("ng serve") || c.Contains("/ng ")) return "Angular dev server";
        if (c.Contains("react-scripts")) return "Create React App dev server";
        if (c.Contains("gatsby")) return "Gatsby dev server";
        if (c.Contains("@expo") || c.Contains("/expo/") || c.Contains("expo start")) return "Expo (React Native)";
        if (c.Contains("react-native") && c.Contains("start")) return "React Native Metro bundler";
        if (c.Contains("/vite/") || c.Contains(" vite") || c.Contains("vite.js")) return dev || !c.Contains("preview") ? "Vite dev server" : "Vite preview";
        if (c.Contains("webpack-dev-server") || c.Contains("webpack serve")) return "Webpack dev server";
        if (c.Contains("@nestjs") || c.Contains("nest start")) return "NestJS API";
        if (c.Contains("@11ty") || c.Contains("eleventy")) return "Eleventy";
        if (c.Contains("docusaurus")) return "Docusaurus";
        if (c.Contains("vitepress")) return "VitePress";
        if (c.Contains("@playwright") || c.Contains("playwright")) return "Playwright (test server)";
        if (c.Contains("vitest")) return "Vitest UI";
        if (c.Contains("json-server")) return "json-server (mock API)";
        if (c.Contains("live-server")) return "live-server (στατικά αρχεία)";
        if (c.Contains("http-server") || c.Contains("/serve/") || c.Contains(" serve ")) return "Στατικός server αρχείων";
        if (c.Contains("browser-sync")) return "BrowserSync";
        if (c.Contains("firebase") && c.Contains("emulators")) return "Firebase emulators";
        if (c.Contains("netlify")) return "Netlify dev";
        if (c.Contains("vercel")) return "Vercel dev";
        if (c.Contains("wrangler")) return "Cloudflare Wrangler";
        if (c.Contains("modelcontextprotocol") || c.Contains("-mcp") || c.Contains("mcp-") || c.Contains("/mcp/") || c.Contains(" mcp"))
            return "MCP server (εργαλείο για AI βοηθό)";
        if (c.Contains("nodemon")) return "Node app με nodemon (auto-restart)";
        if (c.Contains("--inspect")) return "Node (debugger ενεργός)";
        if (c.Contains("typescript/lib/tsserver")) return "TypeScript language server";

        var script = ScriptPath(commandLines);
        if (script is not null)
        {
            var file = Path.GetFileName(script);
            if (c.Contains("tsx") || c.Contains("ts-node")) return "TypeScript script: " + file;
            return "Node script: " + file;
        }
        if (c.Contains(" -e ") || c.Contains(" --eval") || c.Contains(" -p ")) return "Node (inline κώδικας -e)";
        return string.IsNullOrWhiteSpace(launchedWith) ? "Node διεργασία" : "Node: " + launchedWith;
    }

    /// <summary>The package.json above the script or the working directory: (name, folder).</summary>
    private static (string Name, string Dir) FindProject(string cmd, string? cwd)
    {
        var starts = new List<string>();
        if (!string.IsNullOrEmpty(cwd)) starts.Add(cwd);
        var script = ScriptPath(cmd);
        if (script is not null) starts.Add(Path.GetDirectoryName(script) ?? "");

        foreach (var start in starts.Where(s => s.Length > 0))
        {
            var dir = start.TrimEnd('\\', '/');
            // Skip past node_modules: the project is the folder that holds node_modules.
            int nm = dir.IndexOf(@"\node_modules", StringComparison.OrdinalIgnoreCase);
            if (nm > 0) dir = dir[..nm];

            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                var pkg = Path.Combine(dir, "package.json");
                if (File.Exists(pkg))
                {
                    var name = ReadPackageName(pkg);
                    return (string.IsNullOrWhiteSpace(name) ? Path.GetFileName(dir) : name!, dir);
                }
                dir = Path.GetDirectoryName(dir) ?? "";
            }
        }

        if (!string.IsNullOrEmpty(cwd)) return (Path.GetFileName(cwd.TrimEnd('\\')) is { Length: > 0 } n ? n : cwd, cwd);
        return ("—", "");
    }

    private static string? ReadPackageName(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>The first argument after node.exe that looks like a file, or null.</summary>
    private static string? ScriptPath(string cmd)
    {
        foreach (var arg in SplitArgs(cmd).Skip(1))
        {
            if (arg.StartsWith('-')) continue;
            if (arg.Contains('\\') || arg.Contains('/') || arg.EndsWith(".js") || arg.EndsWith(".mjs") ||
                arg.EndsWith(".cjs") || arg.EndsWith(".ts"))
            {
                try { return Path.GetFullPath(arg); } catch { return arg; }
            }
            return null; // first non-flag argument is not a file: probably "-e" code or a REPL
        }
        return null;
    }

    // ---------------- how was it started ----------------

    /// <summary>Nearest npm / npx / pnpm / yarn / bun ancestor, walking up through node and shim shells.</summary>
    private static Proc? FindLauncher(Proc p)
    {
        for (var cur = p.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur.Name == "node")
            {
                var c = (Cmd(cur) ?? "").ToLowerInvariant();
                if (c.Contains("npm-cli.js") || c.Contains("npx-cli.js") || c.Contains("pnpm") ||
                    c.Contains("yarn") || c.Contains("/bun") || c.Contains("\\bun"))
                    return cur;
                continue;
            }
            if (ShimShells.Contains(cur.Name)) continue;
            return null;
        }
        return null;
    }

    /// <summary>"npm run dev" from "node.exe C:\...\npm-cli.js run dev".</summary>
    private static string LauncherText(string cmd)
    {
        var args = SplitArgs(cmd).ToList();
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i].Replace('\\', '/').ToLowerInvariant();
            string? tool = a.EndsWith("npm-cli.js") ? "npm" : a.EndsWith("npx-cli.js") ? "npx"
                : a.Contains("/pnpm") ? "pnpm" : a.Contains("/yarn") ? "yarn" : null;
            if (tool is not null) return tool + " " + string.Join(" ", args.Skip(i + 1));
        }
        return ShortNodeCommand(cmd);
    }

    /// <summary>"node server.js --port 3000" instead of the full paths.</summary>
    private static string ShortNodeCommand(string cmd)
    {
        var args = SplitArgs(cmd).ToList();
        if (args.Count == 0) return "";
        var parts = new List<string> { "node" };
        foreach (var a in args.Skip(1))
        {
            var t = a.Replace('\\', '/');
            int nm = t.LastIndexOf("/node_modules/", StringComparison.OrdinalIgnoreCase);
            if (nm >= 0) t = t[(nm + "/node_modules/".Length)..];
            else if (t.Contains('/')) t = Path.GetFileName(t);
            parts.Add(t);
        }
        return string.Join(" ", parts);
    }

    /// <summary>
    /// The tree to end: climb from the server through node and shim-shell ancestors, but only past a shell
    /// that node itself started (so a cmd window the user opened is never closed).
    /// </summary>
    private static Proc FindKillRoot(Proc p)
    {
        var root = p;
        for (var cur = p.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur.Name == "node") { root = cur; continue; }
            if (ShimShells.Contains(cur.Name) && cur.Parent?.Name == "node") continue;
            break;
        }
        return root;
    }

    /// <summary>The first ancestor that is an app, not plumbing: Windows Terminal, VS Code, Claude…</summary>
    private static string FindHost(Proc p)
    {
        string? shell = null;
        for (var cur = p.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur.Name is "powershell" or "pwsh" or "cmd" or "bash") shell ??= cur.Name == "pwsh" ? "PowerShell" : cur.Name;
            if (Plumbing.Contains(cur.Name)) continue;
            var name = HostNames.TryGetValue(cur.Name, out var friendly) ? friendly
                : char.ToUpperInvariant(cur.Name[0]) + cur.Name[1..];
            return shell is null ? name : $"{name} ({shell})";
        }
        return shell ?? "—";
    }

    // ---------------- process plumbing ----------------

    private static string? Cmd(Proc p)
    {
        if (!p.CmdRead) { p.CmdCache = Native.GetCommandLine(p.Pid); p.CmdRead = true; }
        return p.CmdCache;
    }

    private static bool SameProcess(int pid, string name, DateTime start)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)
                   && Math.Abs((p.StartTime - start).TotalSeconds) <= 1;
        }
        catch { return false; }
    }

    private static IEnumerable<string> SplitArgs(string cmd)
    {
        var cur = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (var ch in cmd)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (cur.Length > 0) { yield return cur.ToString(); cur.Clear(); }
                continue;
            }
            cur.Append(ch);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }

    private static IEnumerable<Proc> Flatten(Proc root)
    {
        var stack = new Stack<Proc>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            foreach (var c in n.Children) stack.Push(c);
        }
    }

    private static Dictionary<int, Proc> BuildTree()
    {
        var parents = Native.SnapshotProcesses().ToDictionary(e => e.Pid, e => e.ParentPid);
        var nodes = new Dictionary<int, Proc>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                var n = new Proc { Pid = p.Id, Name = p.ProcessName.ToLowerInvariant(), ParentPid = parents.GetValueOrDefault(p.Id, -1) };
                try { n.Private = p.PrivateMemorySize64; } catch { }
                try { n.Start = p.StartTime; } catch { }
                nodes[n.Pid] = n;
            }
        }
        foreach (var n in nodes.Values)
        {
            if (n.ParentPid <= 0 || n.ParentPid == n.Pid || !nodes.TryGetValue(n.ParentPid, out var parent)) continue;
            if (n.Start is not null && parent.Start is not null && parent.Start > n.Start) continue; // reused pid
            n.Parent = parent;
            parent.Children.Add(n);
        }
        return nodes;
    }
}
