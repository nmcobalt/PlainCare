using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace PlainCare.Services;

/// <summary>Nonpaged pool at one moment: the total and the bytes per pool tag (only tags of 2 MB or more).</summary>
public sealed record DriverMemorySample(DateTime Time, DateTime BootTime, long TotalBytes, IReadOnlyDictionary<string, long> Tags)
{
    // The boot time is worked out from the clock, so it moves a little when the clock is corrected.
    public bool SameSession(DriverMemorySample o) => Math.Abs((BootTime - o.BootTime).TotalMinutes) <= 5;
}

/// <param name="BytesPerHour">Growth over the last hours, or null while there is too little data.</param>
/// <param name="GrowingTag">When it grows steadily: the pool tag that grew most.</param>
public sealed record DriverMemoryTrend(bool SteadyGrowth, double? BytesPerHour, string? GrowingTag, long GrowingTagBytes);

/// <summary>
/// History of the memory held by drivers (nonpaged pool), to tell a leak from a pool that is simply large.
/// Records only while PlainCare is open. Read-only for the system.
/// </summary>
public sealed class DriverMemoryHistory
{
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan Window = TimeSpan.FromHours(6), MinSpan = TimeSpan.FromHours(3);
    private static readonly TimeSpan WarmUp = TimeSpan.FromHours(1);     // drivers fill their buffers after boot
    private const long MinTagBytes = 2L << 20;
    private const long MinGrowth = 150L << 20;                           // over the window
    private const long MinStep = 40L << 20;                              // from each third of the window to the next

    private readonly SampleStore<DriverMemorySample> _store;

    public DriverMemoryHistory(string? path = null) =>
        _store = new(path ?? SampleStore<DriverMemorySample>.DefaultPath("driver-memory-history.csv"), s => s.Time, Format, Parse);

    public IReadOnlyList<DriverMemorySample> Samples => _store.Items;
    public void Load(DateTime now) => _store.Load(now);
    public void Add(DriverMemorySample s) => _store.Add(s);

    public static DriverMemorySample Read()
    {
        var tags = Native.GetNonPagedTags();
        return new DriverMemorySample(DateTime.Now, DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64),
            Native.GetPerfInfo().KernelNonpaged,
            tags.Where(t => t.Value >= MinTagBytes).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal));
    }

    /// <summary>
    /// Steady growth means every third of the last hours sits clearly above the one before.
    /// A single jump (a game, a big copy) or ups and downs do not count.
    /// </summary>
    public DriverMemoryTrend GetTrend()
    {
        var none = new DriverMemoryTrend(false, null, null, 0);
        if (Samples.Count == 0) return none;
        var last = Samples[^1];
        var recent = Samples.Where(s => s.SameSession(last) && s.Time >= last.Time - Window && s.Time >= last.BootTime + WarmUp).ToList();
        if (recent.Count < 12 || last.Time - recent[0].Time < MinSpan) return none;

        var from = recent[0].Time;
        var third = (last.Time - from) / 3;
        var parts = new[]
        {
            recent.Where(s => s.Time < from + third).ToList(),
            recent.Where(s => s.Time >= from + third && s.Time < from + 2 * third).ToList(),
            recent.Where(s => s.Time >= from + 2 * third).ToList(),
        };
        if (parts.Any(p => p.Count < 3)) return none;   // PlainCare was closed for part of the time

        long a = Median(parts[0].Select(s => s.TotalBytes)), b = Median(parts[1].Select(s => s.TotalBytes)), c = Median(parts[2].Select(s => s.TotalBytes));
        double perHour = (c - a) / (2 * third).TotalHours;
        // Medians sit two thirds of the window apart, hence x1.5 for the whole window.
        bool steady = b - a >= MinStep && c - b >= MinStep && (c - a) * 1.5 >= MinGrowth;
        if (!steady) return none with { BytesPerHour = perHour };

        var grew = parts[2].SelectMany(s => s.Tags.Keys).Distinct(StringComparer.Ordinal)
            .Select(t => (Tag: t, Bytes: TagMedian(parts[2], t) - TagMedian(parts[0], t)))
            .MaxBy(x => x.Bytes);
        return new DriverMemoryTrend(true, perHour, grew.Tag, grew.Bytes);
    }

    // A tag that is not in a sample was below the recording limit.
    private static long TagMedian(List<DriverMemorySample> list, string tag) =>
        Median(list.Select(s => s.Tags.GetValueOrDefault(tag, MinTagBytes)));

    private static long Median(IEnumerable<long> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v[v.Count / 2];
    }

    // time,boot,total,tagHex=bytes;tagHex=bytes   (tags may hold any byte, so they are written in hex)
    private static string Format(DriverMemorySample s) => string.Join(",",
        s.Time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        s.BootTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        s.TotalBytes.ToString(CultureInfo.InvariantCulture),
        string.Join(";", s.Tags.Select(t => Convert.ToHexString(Encoding.Latin1.GetBytes(t.Key)) + "=" + t.Value.ToString(CultureInfo.InvariantCulture))));

    private static DriverMemorySample? Parse(string line)
    {
        var f = line.Split(',');
        var inv = CultureInfo.InvariantCulture;
        if (f.Length != 4
            || !DateTime.TryParse(f[0], inv, DateTimeStyles.RoundtripKind, out var time)
            || !DateTime.TryParse(f[1], inv, DateTimeStyles.RoundtripKind, out var boot)
            || !long.TryParse(f[2], NumberStyles.None, inv, out long total)) return null;
        var tags = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var part in f[3].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=');
            if (kv.Length != 2 || kv[0].Length != 8 || !long.TryParse(kv[1], NumberStyles.None, inv, out long bytes)) return null;
            try { tags[Encoding.Latin1.GetString(Convert.FromHexString(kv[0]))] = bytes; }
            catch (FormatException) { return null; }
        }
        return new DriverMemorySample(time.ToLocalTime(), boot.ToLocalTime(), total, tags);
    }
}

/// <summary>
/// Guesses whose driver uses a pool tag, by looking for the tag inside the installed driver files.
/// A tag also found in a core Windows file counts as Windows, so the vendors' share is a careful estimate.
/// </summary>
public sealed class DriverTagOwners
{
    public const string Windows = "Windows και άλλα";

    private static readonly string[] CoreFiles =
    {
        "ntoskrnl.exe", "win32kbase.sys", "win32kfull.sys", @"drivers\fltmgr.sys", @"drivers\ntfs.sys", @"drivers\tcpip.sys",
        @"drivers\ndis.sys", @"drivers\afd.sys", @"drivers\dxgkrnl.sys", @"drivers\storport.sys",
    };

    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    public string this[string tag] => _owners.GetValueOrDefault(tag, Windows);

    /// <summary>Reads driver files only when there are tags it has not seen yet. Call from a background thread.</summary>
    public void Resolve(IEnumerable<string> tags)
    {
        var open = tags.Where(t => !_owners.ContainsKey(t)).ToDictionary(t => t, t => Encoding.Latin1.GetBytes(t), StringComparer.Ordinal);
        if (open.Count == 0) return;

        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        foreach (var f in CoreFiles)
            foreach (var t in FindIn(Path.Combine(sys, f), open))
            {
                _owners[t] = Windows;
                open.Remove(t);
            }

        var vendors = open.Keys.ToDictionary(t => t, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        foreach (var (file, vendor) in VendorDrivers(sys))
            foreach (var t in FindIn(file, open)) vendors[t].Add(vendor);
        foreach (var (tag, names) in vendors)
            _owners[tag] = names.Count == 1 ? names.First() : Windows;   // several vendors: not telling
    }

    private static List<string> FindIn(string file, Dictionary<string, byte[]> tags)
    {
        try
        {
            var bytes = File.ReadAllBytes(file);
            return tags.Where(t => bytes.AsSpan().IndexOf(t.Value) >= 0).Select(t => t.Key).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    /// <summary>Installed, not disabled, non-Microsoft drivers with a short vendor name.</summary>
    private static IEnumerable<(string File, string Vendor)> VendorDrivers(string sys)
    {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (services is null) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in services.GetSubKeyNames())
        {
            string? file = null, company = null;
            try
            {
                using var k = services.OpenSubKey(name);
                if (k?.GetValue("Type") is not (1 or 2) || k.GetValue("Start") is 4) continue;
                file = ResolvePath(k.GetValue("ImagePath") as string, name, sys);
                if (!File.Exists(file) || !seen.Add(file)) continue;
                company = FileVersionInfo.GetVersionInfo(file).CompanyName?.Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            {
                continue;
            }
            if (string.IsNullOrEmpty(company) || company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;
            var vendor = company.Split(' ', ',', '(')[0];
            if (vendor.Length > 0) yield return (file, vendor);
        }
    }

    private static string ResolvePath(string? image, string service, string sys)
    {
        if (string.IsNullOrWhiteSpace(image)) return Path.Combine(sys, "drivers", service + ".sys");
        var windir = Path.GetDirectoryName(sys)!;
        if (image.StartsWith(@"\??\", StringComparison.Ordinal)) return image[4..];
        if (image.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(windir, image[12..]);
        return Path.IsPathRooted(image) ? image : Path.Combine(windir, image);
    }
}
