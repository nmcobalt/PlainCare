using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using PlainCare.Services;
using PlainCare.UI;

namespace PlainCare;

public partial class MainWindow : Window
{
    private enum StatusKind { Normal, Success, Warning, Error }

    private static readonly HashSet<string> DefaultCheckedTargets =
        new(StringComparer.OrdinalIgnoreCase) { "user-temp", "crash-dumps", "wer-user" };

    private const long MB = 1024L * 1024;

    private static CultureInfo Culture => ByteSize.Culture;

    private readonly HealthProbe _health = new();
    private readonly StartupManager _startupManager = new();
    private readonly Cleaner _cleaner = new();

    private readonly ObservableCollection<ProcessTreeInfo> _trees = new();
    private readonly ObservableCollection<NodeServerInfo> _nodeServers = new();
    private readonly ObservableCollection<CleanupRow> _cleanupRows = new();
    private readonly ObservableCollection<StartupRow> _startupRows = new();
    private readonly DispatcherTimer _healthTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    private readonly ExplorerHistory _explorerHistory = new();
    private readonly DispatcherTimer _explorerTimer = new() { Interval = ExplorerHistory.SampleInterval };
    private ExplorerTrend _explorerTrend = new(ExplorerLevel.Normal, null, null);

    private readonly DriverMemoryHistory _driverHistory = new();
    private readonly DriverTagOwners _tagOwners = new();
    private readonly DispatcherTimer _driverTimer = new() { Interval = DriverMemoryHistory.SampleInterval };
    private DriverMemoryTrend _driverTrend = new(false, null, null, 0);

    private int _busy;               // >0 while a long-running operation holds the UI
    private bool _scanned;           // a cleanup scan exists that "Καθαρισμός" may act on
    private int _scanDays;           // the "older than" value that scan used
    private bool _startupLoaded;
    private bool _healthRunning;
    private int _healthSeq;

    public MainWindow()
    {
        InitializeComponent();

        TreesGrid.ItemsSource = _trees;
        NodeGrid.ItemsSource = _nodeServers;
        CleanupList.ItemsSource = _cleanupRows;
        StartupGrid.ItemsSource = _startupRows;

        foreach (var t in _cleaner.Targets)
            _cleanupRows.Add(new CleanupRow(t, DefaultCheckedTargets.Contains(t.Id)));
        DaysBox.Text = Cleaner.DefaultOlderThanDays.ToString(Culture);

        LogRun.Text = "Log: " + ActionLog.LogPath;
        LogLink.ToolTip = ActionLog.LogPath;
        try
        {
            bool admin = ProcessTools.IsElevated;
            AdminText.Text = admin ? "Admin" : "Χρήστης";
            if (admin)
            {
                AdminBadge.Background = (Brush)FindResource("AccentSoftBrush");
                AdminText.Foreground = (Brush)FindResource("AccentBrush");
            }
        }
        catch
        {
            AdminText.Text = "Χρήστης";
        }

        _healthTimer.Tick += async (_, _) =>
        {
            if (ReferenceEquals(MainTabs.SelectedItem, HealthTab) && IsVisible && WindowState != WindowState.Minimized)
                await RefreshHealthAsync(manual: false);
        };

        // Runs on every tab and while minimized, unlike the health refresh.
        _explorerTimer.Tick += async (_, _) => await SampleExplorerAsync();
        _driverTimer.Tick += async (_, _) => await SampleDriversAsync();

        Loaded += async (_, _) =>
        {
            await Task.Run(() => _explorerHistory.Load(DateTime.Now));
            await SampleExplorerAsync();
            _explorerTimer.Start();
            _healthTimer.Start();
            await RefreshHealthAsync(manual: true);
            await Task.Run(() => _driverHistory.Load(DateTime.Now));
            await SampleDriversAsync();
            _driverTimer.Start();
        };

        RefreshControls();
    }

    protected override void OnClosed(EventArgs e)
    {
        _healthTimer.Stop();
        _explorerTimer.Stop();
        _driverTimer.Stop();
        base.OnClosed(e);
    }

    // ======================= shared plumbing =======================

    private Brush Res(string key) => (Brush)FindResource(key);

    private void SetStatus(string text, StatusKind kind = StatusKind.Normal)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        StatusText.Foreground = kind switch
        {
            StatusKind.Success => Res("OkBrush"),
            StatusKind.Warning => Res("WarnBrush"),
            StatusKind.Error => Res("CritBrush"),
            _ => Res("TextBrush"),
        };
    }

    private void BeginBusy(string text)
    {
        _busy++;
        BusyBar.Visibility = Visibility.Visible;
        SetStatus(text);
        RefreshControls();
    }

    private void EndBusy()
    {
        if (_busy > 0) _busy--;
        if (_busy == 0) BusyBar.Visibility = Visibility.Collapsed;
        RefreshControls();
    }

    /// <summary>Runs <paramref name="body"/> with the busy indicator on and the buttons off. Never throws.</summary>
    private async Task RunBusyAsync(string busyText, Func<Task> body)
    {
        BeginBusy(busyText);
        try
        {
            await body();
        }
        catch (Exception ex)
        {
            SetStatus("Σφάλμα: " + ex.Message, StatusKind.Error);
        }
        finally
        {
            EndBusy();
        }
    }

    private void RefreshControls()
    {
        bool idle = _busy == 0;
        HealthRefreshButton.IsEnabled = idle;
        RestartExplorerButton.IsEnabled = idle;
        ScanTreesButton.IsEnabled = idle;
        TreesGrid.IsEnabled = idle;
        EndTreeButton.IsEnabled = idle && TreesGrid.SelectedItem is ProcessTreeInfo;
        NodeRefreshButton.IsEnabled = idle;
        NodeGrid.IsEnabled = idle;
        NodeOpenButton.IsEnabled = idle && NodeGrid.SelectedItems.Count == 1;
        NodeStopButton.IsEnabled = idle && NodeGrid.SelectedItems.Count > 0;
        NodeStopAllButton.IsEnabled = idle && _nodeServers.Count > 0;
        DaysPanel.IsEnabled = idle;
        ScanCleanupButton.IsEnabled = idle;
        CleanButton.IsEnabled = idle && _scanned;
        CleanupList.IsEnabled = idle;
        StartupRefreshButton.IsEnabled = idle;
        StartupGrid.IsEnabled = idle;
    }

    /// <summary>DataGrids that grow to fit their rows swallow the mouse wheel; pass it on to the page scroller.</summary>
    private void ForwardWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        var args = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender,
        };
        (VisualTreeHelper.GetParent((DependencyObject)sender) as UIElement)?.RaiseEvent(args);
    }

    private async void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged also bubbles up from the grids inside the tabs.
        if (!ReferenceEquals(e.OriginalSource, MainTabs) || !IsLoaded) return;

        if (ReferenceEquals(MainTabs.SelectedItem, HealthTab))
            await RefreshHealthAsync(manual: false);
        else if (ReferenceEquals(MainTabs.SelectedItem, StartupTab) && !_startupLoaded)
            await LoadStartupAsync();
        else if (ReferenceEquals(MainTabs.SelectedItem, NodeTab) && _busy == 0)
            await RunBusyAsync("Αναζήτηση node servers…", LoadNodeServersAsync);
    }

    private static string Plural(long n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    private static string FormatDuration(TimeSpan t)
    {
        int days = (int)t.TotalDays;
        if (days > 0) return Plural(days, "ημέρα", "ημέρες") + " " + Plural(t.Hours, "ώρα", "ώρες");
        return Plural(t.Hours, "ώρα", "ώρες") + " " + Plural(t.Minutes, "λεπτό", "λεπτά");
    }

    // ======================= 1. Health =======================

    private async void HealthRefresh_Click(object sender, RoutedEventArgs e) => await RefreshHealthAsync(manual: true);

    private async void Memory_Click(object sender, RoutedEventArgs e)
    {
        new MemoryWindow { Owner = this }.ShowDialog();
        await RefreshHealthAsync(manual: false);
    }

    private async Task RefreshHealthAsync(bool manual)
    {
        if (!manual && _healthRunning) return;

        int seq = ++_healthSeq;
        _healthRunning = true;
        if (manual) BeginBusy("Ανάγνωση υγείας συστήματος…");
        try
        {
            var snap = await Task.Run(() => _health.Take());
            if (seq == _healthSeq)
            {
                ApplyHealth(snap);
                if (manual) SetStatus("Η υγεία του συστήματος ανανεώθηκε.", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            SetStatus("Σφάλμα ανάγνωσης υγείας: " + ex.Message, StatusKind.Error);
        }
        finally
        {
            _healthRunning = false;
            if (manual) EndBusy();
        }
    }

    private void ApplyHealth(HealthSnapshot s)
    {
        // Commit
        double pct = s.CommitPercent;
        var commitBrush = pct >= 85 ? Res("CritBrush") : pct >= 75 ? Res("WarnBrush") : Res("OkBrush");
        CommitValue.Text = $"{ByteSize.Format(s.CommitUsedBytes)} / {ByteSize.Format(s.CommitLimitBytes)}";
        CommitBar.Value = Math.Clamp(pct, 0, 100);
        CommitBar.Foreground = commitBrush;
        CommitSub.Text = $"{pct.ToString("0.#", Culture)} % του ορίου σε χρήση";
        CommitSub.Foreground = commitBrush;

        // RAM
        double availPct = s.AvailablePercent;
        RamValue.Text = $"{ByteSize.Format(s.AvailablePhysBytes)} / {ByteSize.Format(s.TotalPhysBytes)}";
        RamBar.Value = Math.Clamp(100 - availPct, 0, 100);
        RamBar.Foreground = availPct < 10 ? Res("CritBrush") : availPct < 20 ? Res("WarnBrush") : Res("AccentBrush");
        RamSub.Text = $"{availPct.ToString("0.#", Culture)} % ελεύθερη";

        // Nonpaged pool
        long np = s.NonPagedPoolBytes;
        NonPagedValue.Text = ByteSize.Format(np);
        NonPagedValue.Foreground = HealthProbe.NonPagedLevel(np, s.TotalPhysBytes) switch
        {
            Severity.Critical => Res("CritBrush"),
            Severity.Warning => Res("WarnBrush"),
            _ => Res("TextBrush"),
        };
        NonPagedSub.Text = $"Paged pool: {ByteSize.Format(s.PagedPoolBytes)}";

        // Explorer
        if (s.Explorer is { } ex)
        {
            ExplorerValue.Text = $"{ex.Handles.ToString("N0", Culture)} handles";
            ExplorerSub1.Text = $"Private μνήμη: {ByteSize.Format(ex.PrivateBytes)} · {ex.Threads} threads";
            var running = DateTime.Now - ex.StartTime;
            ExplorerSub2.Text = $"Τρέχει από {ex.StartTime.ToString("dd/MM HH:mm", Culture)} ({FormatDuration(running < TimeSpan.Zero ? TimeSpan.Zero : running)})";
        }
        else
        {
            ExplorerValue.Text = "Δεν βρέθηκε";
            ExplorerSub1.Text = " ";
            ExplorerSub2.Text = " ";
        }

        // Uptime
        UptimeValue.Text = FormatDuration(s.Uptime);
        UptimeSub.Text = "Από " + (DateTime.Now - s.Uptime).ToString("dd/MM/yyyy HH:mm", Culture);

        // System
        SystemValue.Text = Plural(s.ProcessCount, "διεργασία", "διεργασίες");
        SystemSub1.Text = $"Handles συστήματος: {s.SystemHandleCount.ToString("N0", Culture)}";
        SystemSub2.Text = " ";

        // Warnings (worst first)
        IEnumerable<HealthWarning> warnings = s.Warnings;
        if (_explorerTrend is { Level: ExplorerLevel.Approaching, TimeToLimit: { } eta })
            warnings = warnings.Where(w => w.Severity != Severity.Ok).Append(new HealthWarning(Severity.Warning,
                $"Ο Explorer φουσκώνει: με αυτόν τον ρυθμό φτάνει τα {ExplorerHistory.HandleLimit.ToString("N0", Culture)} handles σε περίπου {FormatDuration(eta)}.",
                "Κάνε Restart Explorer (καρτέλα Ενέργειες) όταν σε βολεύει."));
        if (_driverTrend is { SteadyGrowth: true, BytesPerHour: { } rate })
            warnings = warnings.Where(w => w.Severity != Severity.Ok).Append(new HealthWarning(Severity.Warning,
                $"Η μνήμη των drivers ανεβαίνει σταθερά, περίπου {ByteSize.Format((long)rate)} την ώρα.",
                $"Μεγαλώνει κυρίως: {GrowingDriver()}. Αν συνεχίζει, ενημέρωσε αυτό το πρόγραμμα ή τον driver· μια επανεκκίνηση την ελευθερώνει προσωρινά."));
        var rows = warnings
            .OrderByDescending(w => w.Severity)
            .Select(w => new WarningRow(SeverityBrush(w.Severity), SeverityGlyph(w.Severity), w.Message, w.SuggestedAction))
            .ToList();
        if (rows.Count == 0)
            rows.Add(new WarningRow(Res("OkBrush"), "✓", "Δεν βρέθηκε κανένα πρόβλημα.", null));
        WarningsList.ItemsSource = rows;

        // Top groups
        GroupsGrid.ItemsSource = s.TopGroups.OrderByDescending(g => g.PrivateBytes).ToList();

        HealthStamp.Text = $"Τελευταία ενημέρωση {s.TakenAt.ToString("HH:mm:ss", Culture)} · αυτόματη ανανέωση κάθε 10 δευτ.";
    }

    // ---------------- Explorer history ----------------

    private async Task SampleExplorerAsync()
    {
        try
        {
            var ex = await Task.Run(HealthProbe.ReadExplorer);
            if (ex is not null)
                _explorerHistory.Add(new ExplorerSample(DateTime.Now, ex.Pid, ex.StartTime, ex.Handles, ex.PrivateBytes, ex.Threads));

            var before = _explorerTrend.Level;
            _explorerTrend = _explorerHistory.GetTrend();
            ShowExplorerHistory();

            ShowTaskbarState();
            if (_explorerTrend.Level > before && _busy == 0)
                SetStatus(_explorerTrend.Level == ExplorerLevel.High
                    ? "Ο Explorer ξεπέρασε το όριο: κάνε Restart Explorer από τις Ενέργειες."
                    : "Ο Explorer φουσκώνει και πλησιάζει το όριο.", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            ExplorerTrendText.Text = "Σφάλμα παρακολούθησης: " + ex.Message;
        }
    }

    /// <summary>The taskbar button turns yellow or red, so it is seen while PlainCare is minimized.</summary>
    private void ShowTaskbarState()
    {
        TaskbarInfo.ProgressValue = 1;
        TaskbarInfo.ProgressState =
            _explorerTrend.Level == ExplorerLevel.High ? TaskbarItemProgressState.Error
            : _explorerTrend.Level == ExplorerLevel.Approaching || _driverTrend.SteadyGrowth ? TaskbarItemProgressState.Paused
            : TaskbarItemProgressState.None;
    }

    private void ExplorerWeek_Click(object sender, RoutedEventArgs e) => ShowExplorerHistory();

    private void ShowExplorerHistory()
    {
        var now = DateTime.Now;
        var span = ExplorerWeekToggle.IsChecked == true ? TimeSpan.FromDays(7) : TimeSpan.FromHours(24);
        var all = _explorerHistory.Samples;
        ExplorerHistoryChart.Show(all.Select((s, i) => new ChartPoint(s.Time, s.Handles,
                i > 0 && s.SameSession(all[i - 1]) && s.Time - all[i - 1].Time <= ExplorerHistory.MaxGap,
                $"{s.Handles.ToString("N0", Culture)} handles\n{ByteSize.Format(s.PrivateBytes)} μνήμη")),
            now, span, ExplorerHistory.HandleLimit, "Όριο για restart");

        if (_explorerHistory.Samples.Count == 0)
        {
            ExplorerTrendText.Text = "Ο Explorer δεν βρέθηκε.";
            return;
        }
        var last = _explorerHistory.Samples[^1];
        string trend = _explorerTrend.HandlesPerHour switch
        {
            null => "η τάση θα φανεί μετά από περίπου μισή ώρα",
            > 100 and var up => $"ανεβαίνει περίπου {up.ToString("N0", Culture)} την ώρα",
            < -100 and var down => $"πέφτει περίπου {(-down).ToString("N0", Culture)} την ώρα",
            _ => "σταθερός",
        };
        var peak = _explorerHistory.Samples.Where(s => s.Time >= now - span).MaxBy(s => s.Handles) ?? last;
        ExplorerTrendText.Text = $"Τώρα {last.Handles.ToString("N0", Culture)} handles · {trend}" +
            (_explorerTrend.TimeToLimit is { } eta ? $" · φτάνει το όριο σε περίπου {FormatDuration(eta)}" : "") +
            $" · κορυφή {peak.Handles.ToString("N0", Culture)} στις {peak.Time.ToString("dd/MM HH:mm", Culture)}";
        ExplorerTrendText.Foreground = Res(_explorerTrend.Level == ExplorerLevel.Normal ? "MutedBrush" : "TextBrush");
    }

    // ---------------- Driver memory history ----------------

    private async Task SampleDriversAsync()
    {
        try
        {
            var sample = await Task.Run(() =>
            {
                var s = DriverMemoryHistory.Read();
                _tagOwners.Resolve(s.Tags.Keys);
                return s;
            });
            _driverHistory.Add(sample);
            bool before = _driverTrend.SteadyGrowth;
            _driverTrend = _driverHistory.GetTrend();
            ShowDriverHistory();
            ShowTaskbarState();
            if (_driverTrend.SteadyGrowth && !before && _busy == 0)
                SetStatus($"Η μνήμη των drivers ανεβαίνει σταθερά (κυρίως {GrowingDriver()}).", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            DriverTrendText.Text = "Σφάλμα παρακολούθησης: " + ex.Message;
        }
    }

    private string GrowingDriver() => _driverTrend.GrowingTag is { } tag
        ? $"{_tagOwners[tag]} (ετικέτα {tag.Trim()}, +{ByteSize.Format(_driverTrend.GrowingTagBytes)})"
        : "άγνωστο";

    private void DriverWeek_Click(object sender, RoutedEventArgs e) => ShowDriverHistory();

    private void ShowDriverHistory()
    {
        var all = _driverHistory.Samples;
        if (all.Count == 0) return;
        var now = DateTime.Now;
        var span = DriverWeekToggle.IsChecked == true ? TimeSpan.FromDays(7) : TimeSpan.FromHours(24);
        DriverHistoryChart.Show(all.Select((s, i) => new ChartPoint(s.Time, (double)s.TotalBytes / MB,
                i > 0 && s.SameSession(all[i - 1]) && s.Time - all[i - 1].Time <= DriverMemoryHistory.MaxGap,
                ByteSize.Format(s.TotalBytes))),
            now, span);

        var last = all[^1];
        string trend = _driverTrend switch
        {
            { BytesPerHour: null } => "η τάση θα φανεί μετά από περίπου 3 ώρες",
            { SteadyGrowth: true, BytesPerHour: { } up } => $"ανεβαίνει σταθερά, περίπου {ByteSize.Format((long)up)} την ώρα",
            _ => "καμία σταθερή αύξηση",
        };
        var peak = all.Where(s => s.Time >= now - span).MaxBy(s => s.TotalBytes) ?? last;
        DriverTrendText.Text = $"Τώρα {ByteSize.Format(last.TotalBytes)} · {trend} · κορυφή {ByteSize.Format(peak.TotalBytes)} στις {peak.Time.ToString("dd/MM HH:mm", Culture)}";
        DriverTrendText.Foreground = Res(_driverTrend.SteadyGrowth ? "TextBrush" : "MutedBrush");

        var vendors = last.Tags.GroupBy(t => _tagOwners[t.Key], StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key != DriverTagOwners.Windows)
            .Select(g => (Name: g.Key, Bytes: g.Sum(t => t.Value)))
            .OrderByDescending(v => v.Bytes).Take(4).ToList();
        DriverOwnersText.Text = string.Join(" · ", vendors.Select(v => $"{v.Name} {ByteSize.Format(v.Bytes)}")
            .Append($"{DriverTagOwners.Windows} {ByteSize.Format(Math.Max(0, last.TotalBytes - vendors.Sum(v => v.Bytes)))}"));
    }

    private Brush SeverityBrush(Severity s) => s switch
    {
        Severity.Critical => Res("CritBrush"),
        Severity.Warning => Res("WarnBrush"),
        Severity.Info => Res("InfoBrush"),
        _ => Res("OkBrush"),
    };

    private static string SeverityGlyph(Severity s) => s switch
    {
        Severity.Critical => "✕",
        Severity.Warning => "!",
        Severity.Info => "i",
        _ => "✓",
    };

    // ======================= 2. Actions =======================

    private async void RestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Να γίνει επανεκκίνηση του Explorer;\n\nΗ γραμμή εργασιών θα εξαφανιστεί για λίγα δευτερόλεπτα και τα ανοιχτά παράθυρα φακέλων θα κλείσουν.",
            "Restart Explorer", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync("Επανεκκίνηση του Explorer…", async () =>
        {
            string msg = await Task.Run(() => ProcessTools.RestartExplorerAsync());
            ExplorerResult.Text = msg;
            ExplorerResult.Visibility = Visibility.Visible;
            SetStatus(msg, StatusKind.Success);
        });
    }

    private async void ScanTrees_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync("Σάρωση διεργασιών…", async () =>
        {
            await ScanTreesCoreAsync();
            SetStatus(_trees.Count == 0
                ? "Δεν βρέθηκαν βαριές ομάδες διεργασιών."
                : $"Βρέθηκαν {_trees.Count} ομάδες διεργασιών.");
        });
    }

    private async Task ScanTreesCoreAsync()
    {
        var list = await Task.Run(() => ProcessTools.ListHeavyTrees());
        _trees.Clear();
        foreach (var t in list) _trees.Add(t);
        TreesInfo.Text = list.Count == 0
            ? "Δεν βρέθηκε ομάδα διεργασιών με πάνω από 300 MB μνήμη. Όλα καλά."
            : $"{list.Count} ομάδες, ταξινομημένες κατά μνήμη. Επίλεξε μία για να τη τερματίσεις.";
    }

    private void TreesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshControls();

    private async void EndTree_Click(object sender, RoutedEventArgs e)
    {
        if (TreesGrid.SelectedItem is not ProcessTreeInfo tree) return;

        var text = new StringBuilder()
            .AppendLine("Να τερματιστεί αυτή η ομάδα διεργασιών;")
            .AppendLine()
            .AppendLine($"Βασική διεργασία: {tree.RootName} (PID {tree.RootPid})")
            .AppendLine($"Γονέας: {tree.ParentName}")
            .AppendLine($"Διεργασίες: {tree.ProcessCount}")
            .AppendLine($"Private μνήμη: {ByteSize.Format(tree.TotalPrivateBytes)}")
            .AppendLine($"Ξεκίνησε: {tree.RootStartTime.ToString("dd/MM/yyyy HH:mm", Culture)}")
            .AppendLine($"Θυγατρικές: {(string.IsNullOrWhiteSpace(tree.ChildSummary) ? "—" : tree.ChildSummary)}")
            .AppendLine()
            .Append("Προσοχή: ό,τι δεν έχει αποθηκευτεί σε αυτές τις διεργασίες θα χαθεί.")
            .ToString();

        var answer = MessageBox.Show(this, text, "Τερματισμός ομάδας διεργασιών",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync("Τερματισμός ομάδας διεργασιών…", async () =>
        {
            string msg = await Task.Run(() => ProcessTools.EndTree(tree));
            await Task.Delay(600);                // let Windows finish tearing the processes down
            await ScanTreesCoreAsync();
            SetStatus(msg + $" Νέα σάρωση: {_trees.Count} ομάδες.",
                msg.StartsWith("Τερματίστηκε", StringComparison.Ordinal) ? StatusKind.Success : StatusKind.Warning);
        });
    }

    // ======================= 2b. Node localhost servers =======================

    private async void NodeRefresh_Click(object sender, RoutedEventArgs e) =>
        await RunBusyAsync("Αναζήτηση node servers…", LoadNodeServersAsync);

    private async Task LoadNodeServersAsync()
    {
        var list = await Task.Run(NodeServers.List);
        _nodeServers.Clear();
        foreach (var s in list) _nodeServers.Add(s);
        NodeInfo.Text = list.Count == 0
            ? "Κανένας node server δεν ακούει σε θύρα αυτή τη στιγμή."
            : $"{Plural(list.Count, "node server", "node servers")} σε " +
              $"{Plural(list.SelectMany(s => s.Ports).Distinct().Count(), "θύρα", "θύρες")}. Διπλό κλικ ανοίγει τη σελίδα στον browser.";
        SetStatus(list.Count == 0 ? "Δεν βρέθηκαν node servers." : $"Βρέθηκαν {list.Count} node servers.");
        ShowNodeDetails();
    }

    private void NodeGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowNodeDetails();
        RefreshControls();
    }

    private void ShowNodeDetails()
    {
        if (NodeGrid.SelectedItems.Count != 1 || NodeGrid.SelectedItem is not NodeServerInfo s)
        {
            NodeDetails.Visibility = Visibility.Collapsed;
            return;
        }
        NodeDetails.Text = new StringBuilder()
            .AppendLine($"URL:      {s.Url}  ({s.ExposureText})")
            .AppendLine($"Φάκελος:  {(s.ProjectDir.Length > 0 ? s.ProjectDir : "—")}")
            .AppendLine($"PID:      {s.Pid}   ·  κλείνει μαζί: {s.KillRootName} (PID {s.KillRootPid}), {Plural(s.TreeProcessCount, "διεργασία", "διεργασίες")}")
            .Append($"Εντολή:   {s.CommandLine}")
            .ToString();
        NodeDetails.Visibility = Visibility.Visible;
    }

    private void NodeOpen_Click(object sender, RoutedEventArgs e)
    {
        if (NodeGrid.SelectedItem is NodeServerInfo s) OpenInBrowser(s);
    }

    private void NodeGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_busy == 0 && (e.OriginalSource as FrameworkElement)?.DataContext is NodeServerInfo s) OpenInBrowser(s);
    }

    private void OpenInBrowser(NodeServerInfo s)
    {
        if (s.Url.Length == 0) return;
        try
        {
            Process.Start(new ProcessStartInfo(s.Url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Δεν άνοιξε ο browser: " + ex.Message, StatusKind.Error);
        }
    }

    private async void NodeStop_Click(object sender, RoutedEventArgs e) =>
        await StopNodeServersAsync(NodeGrid.SelectedItems.Cast<NodeServerInfo>().ToList());

    private async void NodeStopAll_Click(object sender, RoutedEventArgs e) =>
        await StopNodeServersAsync(_nodeServers.ToList());

    private async Task StopNodeServersAsync(List<NodeServerInfo> servers)
    {
        if (servers.Count == 0) return;

        var text = new StringBuilder()
            .AppendLine(servers.Count == 1 ? "Να κλείσει αυτός ο node server;" : $"Να κλείσουν αυτοί οι {servers.Count} node servers;")
            .AppendLine();
        foreach (var s in servers.Take(15))
            text.AppendLine($"• :{s.PortsText}  {s.Kind} — {s.Project}  ({s.LaunchedWith})");
        if (servers.Count > 15) text.AppendLine($"… και {servers.Count - 15} ακόμη.");
        if (servers.Any(s => s.Kind.StartsWith("MCP", StringComparison.Ordinal)))
            text.AppendLine().AppendLine("Προσοχή: τα MCP servers τα χρησιμοποιεί κάποιος AI βοηθός (π.χ. Claude)· μπορεί να σταματήσουν να δουλεύουν τα εργαλεία του.");
        text.AppendLine()
            .Append("Κλείνει και ό,τι τα ξεκίνησε (π.χ. το «npm run dev»). Το παράθυρο του terminal μένει ανοιχτό.");

        var answer = MessageBox.Show(this, text.ToString(), "Κλείσιμο node servers",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync("Κλείσιμο node servers…", async () =>
        {
            // Several servers can share one npm wrapper: end each tree once.
            var messages = await Task.Run(() => servers
                .GroupBy(s => s.KillRootPid)
                .Select(g => NodeServers.Stop(g.First()))
                .ToList());
            await Task.Delay(600);
            await LoadNodeServersAsync();
            int failed = messages.Count(m => !m.StartsWith("Έκλεισε", StringComparison.Ordinal));
            SetStatus(messages.Count == 1
                    ? messages[0]
                    : $"Έκλεισαν {messages.Count - failed} από {messages.Count}." + (failed > 0 ? " " + string.Join(" ", messages.Where(m => !m.StartsWith("Έκλεισε", StringComparison.Ordinal))) : ""),
                failed == 0 ? StatusKind.Success : StatusKind.Warning);
        });
    }

    // ======================= 3. Cleanup =======================

    private int ReadDays(bool normalize)
    {
        int days = int.TryParse(DaysBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            ? v
            : Cleaner.DefaultOlderThanDays;
        days = Math.Clamp(days, 0, 365);
        if (normalize)
        {
            var text = days.ToString(Culture);
            if (DaysBox.Text != text) DaysBox.Text = text;
        }
        return days;
    }

    private void DaysBox_PreviewTextInput(object sender, TextCompositionEventArgs e) =>
        e.Handled = !e.Text.All(char.IsAsciiDigit);

    private void DaysBox_LostFocus(object sender, RoutedEventArgs e) => ReadDays(normalize: true);

    private void DaysUp_Click(object sender, RoutedEventArgs e) =>
        DaysBox.Text = Math.Min(365, ReadDays(false) + 1).ToString(Culture);

    private void DaysDown_Click(object sender, RoutedEventArgs e) =>
        DaysBox.Text = Math.Max(0, ReadDays(false) - 1).ToString(Culture);

    private void DaysBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // A scan only describes the days value it was run with; changing it makes the scan stale.
        if (!IsLoaded || !_scanned) return;
        foreach (var r in _cleanupRows) r.SetPreview(null);
        _scanned = false;
        RefreshControls();
        SetStatus("Οι ημέρες άλλαξαν· κάνε νέα σάρωση πριν τον καθαρισμό.", StatusKind.Warning);
    }

    private async void ScanCleanup_Click(object sender, RoutedEventArgs e)
    {
        int days = ReadDays(normalize: true);
        var selected = _cleanupRows.Where(r => r.IsChecked).ToList();
        if (selected.Count == 0)
        {
            SetStatus("Επίλεξε τουλάχιστον ένα αντικείμενο για σάρωση.", StatusKind.Warning);
            return;
        }

        await RunBusyAsync("Σάρωση (χωρίς αλλαγές)…", async () =>
        {
            _scanned = false;
            foreach (var r in _cleanupRows)
            {
                r.SetPreview(null);
                r.ResultText = "";
            }

            int ok = 0;
            long total = 0;
            foreach (var row in selected)
            {
                SetStatus($"Σάρωση: {row.Title}…");
                try
                {
                    var preview = await Task.Run(() => _cleaner.Preview(row.Target.Id, days));
                    row.SetPreview(preview);
                    ok++;
                    total += preview.Bytes;
                }
                catch (Exception ex)
                {
                    row.SetError(ex.Message);
                }
            }

            _scanDays = days;
            _scanned = ok > 0;
            SetStatus(ok == selected.Count
                ? $"Η σάρωση τελείωσε: {ByteSize.Format(total)} σε {ok} αντικείμενα. Δεν άλλαξε τίποτα."
                : $"Η σάρωση τελείωσε με σφάλματα ({ok} από {selected.Count} επιτυχημένα).",
                ok == selected.Count ? StatusKind.Success : StatusKind.Warning);
        });
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _cleanupRows.Where(r => r.IsChecked && r.Preview is not null).ToList();
        var unscanned = _cleanupRows.Where(r => r.IsChecked && r.Preview is null).ToList();
        if (chosen.Count == 0)
        {
            SetStatus("Κανένα επιλεγμένο αντικείμενο δεν έχει σαρωθεί· πάτα πρώτα «Σάρωση».", StatusKind.Warning);
            return;
        }

        int days = _scanDays;
        var sb = new StringBuilder();
        sb.AppendLine("Θα γίνει καθαρισμός των παρακάτω:").AppendLine();
        foreach (var r in chosen)
        {
            var p = r.Preview!;
            string detail = r.IsFileBased
                ? $"{ByteSize.Format(p.Bytes)} ({p.FileCount.ToString("N0", Culture)} αρχεία)"
                : p.Bytes > 0 ? ByteSize.Format(p.Bytes) : "εξωτερικό εργαλείο";
            sb.AppendLine($"  •  {r.Title} — {detail}");
        }
        sb.AppendLine().AppendLine($"Αρχεία παλαιότερα από {days} ημέρες. Όσα είναι σε χρήση παραλείπονται.");
        if (chosen.Any(r => r.Target.Id == "recycle-bin"))
            sb.AppendLine("Ο κάδος ανακύκλωσης δεν αναιρείται.");
        if (unscanned.Count > 0)
            sb.AppendLine($"Δεν θα γίνει τίποτα για όσα δεν έχουν σαρωθεί: {string.Join(", ", unscanned.Select(r => r.Title))}.");
        sb.AppendLine().Append("Συνέχεια;");

        var answer = MessageBox.Show(this, sb.ToString(), "Καθαρισμός",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        await RunBusyAsync("Καθαρισμός…", async () =>
        {
            long freedTotal = 0;
            int failed = 0;
            foreach (var row in chosen)
            {
                SetStatus($"Καθαρισμός: {row.Title}…");
                try
                {
                    var preview = row.Preview!;
                    var res = await Task.Run(() => _cleaner.Execute(preview, days));
                    freedTotal += res.FreedBytes;
                    row.ResultText = DescribeResult(row, res);
                }
                catch (Exception ex)
                {
                    failed++;
                    row.ResultText = "Σφάλμα: " + ex.Message;
                }
            }

            // The previews describe files that no longer exist; require a fresh scan.
            foreach (var r in _cleanupRows) r.SetPreview(null);
            _scanned = false;

            SetStatus($"Ο καθαρισμός τελείωσε: ελευθερώθηκαν {ByteSize.Format(freedTotal)}."
                      + (failed > 0 ? $" {failed} αντικείμενα απέτυχαν." : ""),
                failed > 0 ? StatusKind.Warning : StatusKind.Success);
        });
    }

    private static string DescribeResult(CleanupRow row, CleanupResult res)
    {
        var parts = new List<string>();
        if (row.IsFileBased || res.FreedBytes > 0 || res.DeletedFiles > 0)
        {
            parts.Add($"Ελευθερώθηκαν {ByteSize.Format(res.FreedBytes)}");
            if (res.DeletedFiles > 0) parts.Add($"διαγράφηκαν {res.DeletedFiles.ToString("N0", Culture)}");
            if (res.SkippedFiles > 0) parts.Add($"παραλείφθηκαν {res.SkippedFiles.ToString("N0", Culture)}");
        }
        var text = string.Join(" · ", parts);
        if (!string.IsNullOrWhiteSpace(res.Note))
            text = text.Length > 0 ? text + " — " + res.Note : res.Note;
        return text;
    }

    // ======================= 4. Startup =======================

    private async void StartupRefresh_Click(object sender, RoutedEventArgs e) => await LoadStartupAsync();

    private Task LoadStartupAsync() => RunBusyAsync("Φόρτωση εφαρμογών εκκίνησης…", async () =>
    {
        var list = await Task.Run(() => _startupManager.List());
        _startupRows.Clear();
        foreach (var entry in list
                     .OrderBy(x => !x.Enabled)
                     .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
            _startupRows.Add(new StartupRow(entry));
        _startupLoaded = true;
        SetStatus($"{list.Count} εγγραφές εκκίνησης.");
    });

    private async void StartupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.DataContext is not StartupRow row) return;

        // The two-way binding has already moved row.Enabled to the new value.
        bool desired = row.Enabled;
        var entry = row.Entry with { Enabled = desired };

        await RunBusyAsync($"Αλλαγή: {row.Name}…", async () =>
        {
            try
            {
                await Task.Run(() => _startupManager.SetEnabled(entry, desired));
                row.Entry = entry;
                SetStatus($"{row.Name}: {(desired ? "ενεργοποιήθηκε" : "απενεργοποιήθηκε")}.", StatusKind.Success);
            }
            catch (UnauthorizedAccessException)
            {
                row.Enabled = !desired;
                SetStatus("Χρειάζεται εκτέλεση ως διαχειριστής για αυτή την εγγραφή.", StatusKind.Warning);
            }
            catch (Exception ex)
            {
                row.Enabled = !desired;
                SetStatus($"Δεν άλλαξε το «{row.Name}»: {ex.Message}", StatusKind.Error);
            }
        });
    }

    // ======================= status bar =======================

    private void LogLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = ActionLog.LogPath;
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }

            string? dir = System.IO.Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            else
                SetStatus("Δεν υπάρχει ακόμη αρχείο log· δημιουργείται με την πρώτη ενέργεια.");
        }
        catch (Exception ex)
        {
            SetStatus("Δεν άνοιξε ο φάκελος του log: " + ex.Message, StatusKind.Error);
        }
    }
}
