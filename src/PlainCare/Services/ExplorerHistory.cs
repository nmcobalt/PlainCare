using System.Globalization;

namespace PlainCare.Services;

/// <summary>One reading of the shell's explorer.exe. Times are local.</summary>
public sealed record ExplorerSample(DateTime Time, int Pid, DateTime StartTime, int Handles, long PrivateBytes, int Threads)
{
    public bool SameSession(ExplorerSample o) =>
        Pid == o.Pid && Math.Abs((StartTime - o.StartTime).TotalSeconds) <= 1;
}

public enum ExplorerLevel { Normal, Approaching, High }

/// <param name="HandlesPerHour">Growth over the last hour, or null while there is too little data.</param>
/// <param name="TimeToLimit">When the limit is reached at that pace, or null if it is not heading there.</param>
public sealed record ExplorerTrend(ExplorerLevel Level, double? HandlesPerHour, TimeSpan? TimeToLimit);

/// <summary>
/// Keeps Explorer readings of the last days in %LOCALAPPDATA%\PlainCare\explorer-history.csv and
/// works out where they are heading. Records only while PlainCare is open. Changes nothing in Explorer.
/// </summary>
public sealed class ExplorerHistory
{
    public const int HandleLimit = HealthProbe.ExplorerHandlesCritical;
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(1);
    /// <summary>A longer silence than this means PlainCare was closed: the chart shows a gap.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan TrendWindow = TimeSpan.FromHours(1);
    private static readonly TimeSpan TrendMinSpan = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan WarmUp = TimeSpan.FromMinutes(10);   // handles always climb right after a start
    private static readonly TimeSpan WarnAhead = TimeSpan.FromHours(2);
    private const double MinGrowthPerHour = 300;                          // less than this is ordinary noise

    private readonly SampleStore<ExplorerSample> _store;

    public ExplorerHistory(string? path = null) =>
        _store = new(path ?? SampleStore<ExplorerSample>.DefaultPath("explorer-history.csv"), s => s.Time, Format, Parse);

    public IReadOnlyList<ExplorerSample> Samples => _store.Items;
    public void Load(DateTime now) => _store.Load(now);
    public void Add(ExplorerSample s) => _store.Add(s);

    public ExplorerTrend GetTrend()
    {
        if (Samples.Count == 0) return new ExplorerTrend(ExplorerLevel.Normal, null, null);
        var last = Samples[^1];
        var level = last.Handles >= HandleLimit ? ExplorerLevel.High : ExplorerLevel.Normal;

        var recent = Samples
            .Where(s => s.SameSession(last) && s.Time >= last.Time - TrendWindow && s.Time >= last.StartTime + WarmUp)
            .ToList();
        if (recent.Count < 10 || last.Time - recent[0].Time < TrendMinSpan)
            return new ExplorerTrend(level, null, null);

        double slope = Slope(recent);
        TimeSpan? eta = null;
        if (level == ExplorerLevel.Normal && slope >= MinGrowthPerHour)
        {
            eta = TimeSpan.FromHours((HandleLimit - last.Handles) / slope);
            if (eta <= WarnAhead) level = ExplorerLevel.Approaching;
        }
        return new ExplorerTrend(level, slope, eta);
    }

    /// <summary>Least-squares growth in handles per hour.</summary>
    private static double Slope(List<ExplorerSample> list)
    {
        double X(ExplorerSample s) => (s.Time - list[0].Time).TotalHours;
        double mx = list.Average(X), my = list.Average(s => (double)s.Handles);
        double den = list.Sum(s => (X(s) - mx) * (X(s) - mx));
        return den == 0 ? 0 : list.Sum(s => (X(s) - mx) * (s.Handles - my)) / den;
    }

    private static string Format(ExplorerSample s) => string.Join(",",
        s.Time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        s.Pid.ToString(CultureInfo.InvariantCulture),
        s.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        s.Handles.ToString(CultureInfo.InvariantCulture),
        s.PrivateBytes.ToString(CultureInfo.InvariantCulture),
        s.Threads.ToString(CultureInfo.InvariantCulture));

    private static ExplorerSample? Parse(string line)
    {
        var f = line.Split(',');
        var inv = CultureInfo.InvariantCulture;
        return f.Length == 6
               && DateTime.TryParse(f[0], inv, DateTimeStyles.RoundtripKind, out var time)
               && int.TryParse(f[1], NumberStyles.None, inv, out int pid)
               && DateTime.TryParse(f[2], inv, DateTimeStyles.RoundtripKind, out var start)
               && int.TryParse(f[3], NumberStyles.None, inv, out int handles)
               && long.TryParse(f[4], NumberStyles.None, inv, out long bytes)
               && int.TryParse(f[5], NumberStyles.None, inv, out int threads)
            ? new ExplorerSample(time.ToLocalTime(), pid, start.ToLocalTime(), handles, bytes, threads)
            : null;
    }
}
