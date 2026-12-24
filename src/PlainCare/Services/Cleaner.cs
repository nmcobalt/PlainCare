using System.Diagnostics;
using System.IO;

namespace PlainCare.Services;

/// <summary>
/// Two-step cleanup: Preview lists exactly what would go; Execute deletes only files from that list,
/// after re-checking each one. Safety rules:
///  - only files strictly under the target's root folder,
///  - never follows junctions/symlinks (reparse points are skipped, not entered),
///  - only files whose creation AND last-write time are older than the cut-off,
///  - read-only and system files are left alone, locked files are skipped,
///  - folders are removed only when empty, never the root itself.
/// </summary>
public sealed class Cleaner
{
    public const int DefaultOlderThanDays = 2;

    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public IReadOnlyList<CleanupTargetInfo> Targets { get; } = new[]
    {
        new CleanupTargetInfo("user-temp", "Προσωρινά αρχεία χρήστη (%TEMP%)",
            "Αρχεία παλαιότερα από τις ημέρες που ορίζεις. Όσα είναι σε χρήση παραλείπονται.", false, false),
        new CleanupTargetInfo("crash-dumps", "Crash dumps εφαρμογών",
            "Αρχεία .dmp που αφήνουν εφαρμογές όταν κρασάρουν (%LOCALAPPDATA%\\CrashDumps).", false, false),
        new CleanupTargetInfo("wer-user", "Αναφορές σφαλμάτων Windows (χρήστη)",
            "Παλιές αναφορές Windows Error Reporting του χρήστη σου.", false, false),
        new CleanupTargetInfo("recycle-bin", "Κάδος ανακύκλωσης",
            "Αδειάζει τον κάδο σε όλους τους δίσκους. Δεν αναιρείται.", false, false),
        new CleanupTargetInfo("npm-cache", "npm cache",
            "Τρέχει «npm cache clean --force». Τα πακέτα ξανακατεβαίνουν όταν χρειαστούν.", false, true),
        new CleanupTargetInfo("uv-cache", "uv cache (Python)",
            "Τρέχει «uv cache prune»: σβήνει μόνο ό,τι δεν χρησιμοποιείται.", false, true),
        new CleanupTargetInfo("cleanmgr", "Εκκαθάριση δίσκου των Windows",
            "Ανοίγει το ενσωματωμένο Disk Cleanup της Microsoft για τον C:. Εσύ διαλέγεις τι σβήνεται.", false, true),
        new CleanupTargetInfo("dism-components", "Καθαρισμός παλιών ενημερώσεων (DISM)",
            "DISM /StartComponentCleanup: το εργαλείο της Microsoft για τα παλιά components του WinSxS. Ζητά admin.", true, true),
    };

    // ---------------- Preview ----------------

    public CleanupPreview Preview(string targetId, int olderThanDays = DefaultOlderThanDays)
    {
        olderThanDays = Math.Max(0, olderThanDays);
        switch (targetId)
        {
            case "recycle-bin":
            {
                var (bytes, items) = Native.QueryRecycleBin();
                return new CleanupPreview(targetId, (int)Math.Min(items, int.MaxValue), bytes, Array.Empty<string>(),
                    items == 0 ? "Ο κάδος είναι άδειος." : $"{items} αντικείμενα.");
            }
            case "npm-cache":
            {
                var dir = Path.Combine(LocalAppData, "npm-cache", "_cacache");
                var exists = FindOnPath("npm.cmd") is not null;
                return new CleanupPreview(targetId, 0, DirectorySize(dir), Array.Empty<string>(),
                    exists ? "Μέγεθος του _cacache. Το npm το σβήνει μόνο του." : "Δεν βρέθηκε npm στο PATH.");
            }
            case "uv-cache":
            {
                var dir = Path.Combine(LocalAppData, "uv", "cache");
                var exists = FindOnPath("uv.exe") is not null;
                return new CleanupPreview(targetId, 0, DirectorySize(dir), Array.Empty<string>(),
                    exists ? "Μέγιστο: σβήνονται μόνο αχρησιμοποίητα. Συνήθως ελευθερώνει λιγότερα." : "Δεν βρέθηκε uv στο PATH.");
            }
            case "cleanmgr":
                return new CleanupPreview(targetId, 0, 0, Array.Empty<string>(), "Ανοίγει το παράθυρο της Microsoft.");
            case "dism-components":
                return new CleanupPreview(targetId, 0, 0, Array.Empty<string>(),
                    "Τρέχει σε ξεχωριστό παράθυρο ως admin (θα δεις UAC). Διαρκεί λίγα λεπτά.");
        }

        var roots = RootsFor(targetId);
        var cutoff = DateTime.UtcNow.AddDays(-olderThanDays);
        var files = new List<string>();
        long total = 0;
        foreach (var root in roots)
            foreach (var f in EnumerateEligibleFiles(root, cutoff))
            {
                files.Add(f.FullName);
                total += f.Length;
            }

        var note = roots.Count == 0 ? "Ο φάκελος δεν υπάρχει." : $"Αρχεία παλαιότερα από {olderThanDays} ημέρες.";
        return new CleanupPreview(targetId, files.Count, total, files, note);
    }

    // ---------------- Execute ----------------

    public CleanupResult Execute(CleanupPreview preview, int olderThanDays = DefaultOlderThanDays)
    {
        var id = preview.TargetId;
        switch (id)
        {
            case "recycle-bin":
            {
                int hr = Native.EmptyRecycleBin();
                // S_OK, or 0x8000FFFF (E_UNEXPECTED) which the shell returns when the bin was already empty.
                var ok = hr == 0 || hr == unchecked((int)0x8000FFFF);
                ActionLog.Write("empty-recycle-bin", $"hr=0x{hr:X8} bytes={preview.Bytes}");
                return new CleanupResult(id, ok ? preview.FileCount : 0, ok ? preview.Bytes : 0, 0,
                    ok ? "Ο κάδος άδειασε." : $"Αποτυχία (0x{hr:X8}).");
            }
            case "npm-cache":
                return RunTool(id, "cmd.exe", "/d /c npm cache clean --force", preview.Bytes,
                    Path.Combine(LocalAppData, "npm-cache", "_cacache"));
            case "uv-cache":
            {
                var uv = FindOnPath("uv.exe");
                if (uv is null) return new CleanupResult(id, 0, 0, 0, "Δεν βρέθηκε uv.");
                return RunTool(id, uv, "cache prune", preview.Bytes, Path.Combine(LocalAppData, "uv", "cache"));
            }
            case "cleanmgr":
                Process.Start(new ProcessStartInfo("cleanmgr.exe", "/d C") { UseShellExecute = true });
                ActionLog.Write("launch", "cleanmgr.exe /d C");
                return new CleanupResult(id, 0, 0, 0, "Άνοιξε το Disk Cleanup.");
            case "dism-components":
                try
                {
                    Process.Start(new ProcessStartInfo("cmd.exe",
                        "/d /k dism.exe /Online /Cleanup-Image /StartComponentCleanup")
                    { UseShellExecute = true, Verb = "runas" });
                    ActionLog.Write("launch-elevated", "dism.exe /Online /Cleanup-Image /StartComponentCleanup");
                    return new CleanupResult(id, 0, 0, 0, "Ξεκίνησε σε νέο παράθυρο.");
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return new CleanupResult(id, 0, 0, 0, "Ακυρώθηκε στο UAC.");
                }
        }

        var roots = RootsFor(id);
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(0, olderThanDays));
        int deleted = 0, skipped = 0;
        long freed = 0;

        foreach (var path in preview.Files)
        {
            try
            {
                var fi = new FileInfo(path);
                var root = roots.FirstOrDefault(r => IsStrictlyUnder(fi.FullName, r));
                if (root is null || !fi.Exists || !IsEligible(fi, cutoff) || HasReparseAncestor(fi.Directory, root))
                {
                    skipped++;
                    continue;
                }
                long len = fi.Length;
                fi.Delete();
                deleted++;
                freed += len;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++; // in use or protected: leave it
            }
        }

        foreach (var root in roots)
            RemoveEmptyFolders(root, cutoff);

        ActionLog.Write("cleanup", $"{id} deleted={deleted} freed={freed} skipped={skipped}");
        return new CleanupResult(id, deleted, freed, skipped,
            skipped > 0 ? $"{skipped} αρχεία ήταν σε χρήση ή άλλαξαν και αφέθηκαν." : "Ολοκληρώθηκε.");
    }

    // ---------------- helpers ----------------

    private static List<string> RootsFor(string targetId)
    {
        IEnumerable<string> candidates = targetId switch
        {
            "user-temp" => new[] { Path.GetTempPath() },
            "crash-dumps" => new[] { Path.Combine(LocalAppData, "CrashDumps") },
            "wer-user" => new[]
            {
                Path.Combine(LocalAppData, "Microsoft", "Windows", "WER", "ReportArchive"),
                Path.Combine(LocalAppData, "Microsoft", "Windows", "WER", "ReportQueue"),
            },
            _ => throw new ArgumentException($"Unknown file target '{targetId}'.", nameof(targetId)),
        };

        var result = new List<string>();
        foreach (var c in candidates)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(c));
            // A root must be a real folder inside the user's profile, never a drive root or a link.
            if (full.Length <= 3 || !Directory.Exists(full)) continue;
            if (new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            result.Add(full);
        }
        return result;
    }

    private static IEnumerable<FileInfo> EnumerateEligibleFiles(string root, DateTime cutoffUtc)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            FileSystemInfo[] entries;
            try { entries = dir.GetFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var e in entries)
            {
                FileAttributes attr;
                try { attr = e.Attributes; } catch { continue; }
                if (attr.HasFlag(FileAttributes.ReparsePoint)) continue; // never follow or delete links

                if (e is DirectoryInfo sub) stack.Push(sub);
                else if (e is FileInfo fi && IsEligible(fi, cutoffUtc)) yield return fi;
            }
        }
    }

    private static bool IsEligible(FileInfo fi, DateTime cutoffUtc)
    {
        var a = fi.Attributes;
        if (a.HasFlag(FileAttributes.ReparsePoint) || a.HasFlag(FileAttributes.ReadOnly) || a.HasFlag(FileAttributes.System))
            return false;
        var newest = fi.LastWriteTimeUtc > fi.CreationTimeUtc ? fi.LastWriteTimeUtc : fi.CreationTimeUtc;
        return newest < cutoffUtc;
    }

    private static bool IsStrictlyUnder(string fullPath, string root) =>
        fullPath.Length > root.Length + 1
        && fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && !fullPath.Contains(".." + Path.DirectorySeparatorChar);

    private static bool HasReparseAncestor(DirectoryInfo? dir, string root)
    {
        for (var d = dir; d is not null && d.FullName.Length > root.Length; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        return false;
    }

    private static void RemoveEmptyFolders(string root, DateTime cutoffUtc)
    {
        // Deepest first; only empty, old, non-link folders strictly under root.
        List<DirectoryInfo> dirs = new();
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            DirectoryInfo[] subs;
            try { subs = d.GetDirectories(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var s in subs)
            {
                try { if (s.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
                dirs.Add(s);
                stack.Push(s);
            }
        }

        foreach (var d in dirs.OrderByDescending(x => x.FullName.Length))
        {
            try
            {
                d.Refresh();
                if (!d.Exists || !IsStrictlyUnder(d.FullName, root)) continue;
                if (d.CreationTimeUtc >= cutoffUtc) continue;
                if (d.EnumerateFileSystemInfos().Any()) continue;
                d.Delete(recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static CleanupResult RunTool(string id, string exe, string args, long bytesBefore, string measureDir)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(TimeSpan.FromMinutes(10)))
            {
                ActionLog.Write("tool-timeout", $"{exe} {args}");
                return new CleanupResult(id, 0, 0, 0, "Δεν τελείωσε σε 10 λεπτά· αφέθηκε να τρέχει.");
            }
            long after = DirectorySize(measureDir);
            long freed = Math.Max(0, bytesBefore - after);
            ActionLog.Write("tool", $"{exe} {args} exit={p.ExitCode} freed={freed}");
            var err = stderr.Result.Trim();
            return new CleanupResult(id, 0, freed, 0,
                p.ExitCode == 0 ? "Ολοκληρώθηκε." : $"Έξοδος {p.ExitCode}: {Truncate(err, 200)}");
        }
        catch (Exception ex)
        {
            return new CleanupResult(id, 0, 0, 0, "Δεν ξεκίνησε: " + ex.Message);
        }
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    internal static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>Total size of a folder, not following links. 0 if missing.</summary>
    public static long DirectorySize(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(dir));
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            FileSystemInfo[] entries;
            try { entries = d.GetFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var e in entries)
            {
                try
                {
                    if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (e is DirectoryInfo sub) stack.Push(sub);
                    else if (e is FileInfo f) total += f.Length;
                }
                catch { }
            }
        }
        return total;
    }
}
