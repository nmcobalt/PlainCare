using System.Diagnostics;

namespace PlainCare.Services;

/// <summary>Read-only snapshot of system health. Changes nothing.</summary>
public sealed class HealthProbe
{
    // ---- Thresholds ----
    private const double CommitCriticalPercent = 85;
    private const double CommitWarningPercent = 75;
    private const double AvailableCriticalPercent = 10;   // available physical RAM below this = critical
    private const double AvailableWarningPercent = 20;

    // A large pool is normal on a PC with much RAM and security software; growth is watched by DriverMemoryHistory.
    public static Severity NonPagedLevel(long bytes, long totalPhys) =>
        bytes >= Math.Max(2L << 30, totalPhys / 5) ? Severity.Critical
        : bytes >= Math.Max(1L << 30, totalPhys / 10) ? Severity.Warning
        : Severity.Ok;

    internal const int ExplorerHandlesCritical = 8000;
    private const int ExplorerHandlesWarning = 5000;
    private const long ExplorerPrivateWarningBytes = 500L * 1024 * 1024; // 500 MiB
    private static readonly TimeSpan UptimeWarning = TimeSpan.FromDays(7);
    private static readonly TimeSpan UptimeInfo = TimeSpan.FromDays(3);
    private const int TopGroupCount = 12;

    /// <summary>Synchronous; the UI calls it through Task.Run.</summary>
    public HealthSnapshot Take()
    {
        var perf = Native.GetPerfInfo();
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);

        var explorer = ReadExplorer();
        var groups = ReadGroups();

        var snapshot = new HealthSnapshot(
            TakenAt: DateTime.Now,
            CommitUsedBytes: perf.CommitUsed,
            CommitLimitBytes: perf.CommitLimit,
            TotalPhysBytes: perf.PhysTotal,
            AvailablePhysBytes: perf.PhysAvailable,
            NonPagedPoolBytes: perf.KernelNonpaged,
            PagedPoolBytes: perf.KernelPaged,
            SystemHandleCount: perf.HandleCount,
            ProcessCount: perf.ProcessCount,
            Uptime: uptime,
            Explorer: explorer,
            TopGroups: groups,
            Warnings: Array.Empty<HealthWarning>());

        return snapshot with { Warnings = BuildWarnings(snapshot) };
    }

    /// <summary>Cheap enough to call every minute.</summary>
    internal static ExplorerInfo? ReadExplorer()
    {
        try
        {
            int pid = Native.GetShellProcessId();
            if (pid == 0) return null;

            using var p = Process.GetProcessById(pid);
            if (!p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) return null;

            return new ExplorerInfo(pid, p.PrivateMemorySize64, p.HandleCount, p.Threads.Count, p.StartTime);
        }
        catch
        {
            // Process ended, access denied, etc.: report no Explorer info rather than fail.
            return null;
        }
    }

    private static IReadOnlyList<ProcessGroup> ReadGroups()
    {
        var map = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        var procs = Process.GetProcesses();
        foreach (var p in procs)
        {
            try
            {
                string name = p.ProcessName;
                long bytes = 0;
                try { bytes = p.PrivateMemorySize64; } catch { }
                map.TryGetValue(name, out var cur);
                map[name] = (cur.Count + 1, cur.Bytes + bytes);
            }
            catch
            {
                // Process ended while reading: skip it.
            }
            finally
            {
                p.Dispose();
            }
        }

        return map
            .Select(kv => new ProcessGroup(kv.Key, kv.Value.Count, kv.Value.Bytes))
            .OrderByDescending(g => g.PrivateBytes)
            .Take(TopGroupCount)
            .ToList();
    }

    private static List<HealthWarning> BuildWarnings(HealthSnapshot s)
    {
        var list = new List<HealthWarning>();

        // Commit charge
        double commit = s.CommitPercent;
        if (s.CommitLimitBytes > 0 && commit >= CommitWarningPercent)
        {
            list.Add(new HealthWarning(
                commit >= CommitCriticalPercent ? Severity.Critical : Severity.Warning,
                $"Η δεσμευμένη μνήμη είναι στο {commit:0}% του ορίου.",
                "Πάτα την κάρτα της μνήμης για να δεις ποιες εφαρμογές τη γεμίζουν και να κλείσεις όσες δεν χρειάζεσαι."));
        }

        // Available physical RAM
        double avail = s.AvailablePercent;
        if (s.TotalPhysBytes > 0 && avail < AvailableWarningPercent)
        {
            list.Add(new HealthWarning(
                avail < AvailableCriticalPercent ? Severity.Critical : Severity.Warning,
                $"Η διαθέσιμη μνήμη RAM είναι μόνο {avail:0}%.",
                "Πάτα την κάρτα της μνήμης για να δεις ποιες εφαρμογές τη γεμίζουν και να κλείσεις όσες δεν χρειάζεσαι."));
        }

        // Non-paged pool
        var pool = NonPagedLevel(s.NonPagedPoolBytes, s.TotalPhysBytes);
        if (pool != Severity.Ok)
        {
            list.Add(new HealthWarning(
                pool,
                $"Οι drivers κρατούν πολλή μνήμη (nonpaged pool): {s.NonPagedPoolBytes / (1024.0 * 1024 * 1024):0.0} GB.",
                "Δες στην κάρτα «Μνήμη drivers» ποιος την κρατάει. Μια επανεκκίνηση συνήθως την ελευθερώνει."));
        }

        // Explorer
        if (s.Explorer is { } ex)
        {
            if (ex.Handles >= ExplorerHandlesWarning)
            {
                list.Add(new HealthWarning(
                    ex.Handles >= ExplorerHandlesCritical ? Severity.Critical : Severity.Warning,
                    $"Ο Explorer έχει {ex.Handles} ανοιχτά handles.",
                    "Restart Explorer (καρτέλα Ενέργειες)."));
            }
            if (ex.PrivateBytes >= ExplorerPrivateWarningBytes)
            {
                list.Add(new HealthWarning(
                    Severity.Warning,
                    $"Ο Explorer χρησιμοποιεί {ex.PrivateBytes / (1024 * 1024)} MB μνήμης.",
                    "Restart Explorer (καρτέλα Ενέργειες)."));
            }
        }

        // Uptime
        if (s.Uptime >= UptimeInfo)
        {
            list.Add(new HealthWarning(
                s.Uptime >= UptimeWarning ? Severity.Warning : Severity.Info,
                $"Ο υπολογιστής είναι ανοιχτός εδώ και {(int)s.Uptime.TotalDays} ημέρες.",
                "Μια επανεκκίνηση καθαρίζει ό,τι έχει μαζευτεί."));
        }

        if (list.Count == 0)
            list.Add(new HealthWarning(Severity.Ok, "Όλα φαίνονται εντάξει.", null));

        return list;
    }
}
