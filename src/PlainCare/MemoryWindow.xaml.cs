using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PlainCare.Services;
using PlainCare.UI;

namespace PlainCare;

/// <summary>The heaviest applications, each with a close and a restart button. Opened from the memory cards.</summary>
public partial class MemoryWindow : Window
{
    private bool _busy;

    public MemoryWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await RunAsync("Ανάγνωση εφαρμογών…", async () =>
        {
            await LoadAsync();
            SetStatus(" ");
        });
        // Leaving half way would hide the question "it is still open, end it by force?".
        Closing += (_, e) => e.Cancel = _busy;
    }

    private async Task LoadAsync()
    {
        var (apps, perf) = await Task.Run(() =>
        {
            var list = MemoryApps.ListTop();
            long largest = Math.Max(1, list.Count == 0 ? 1 : list[0].PrivateBytes);
            return (list.Select(a => new MemoryAppRow(a, 100.0 * a.PrivateBytes / largest,
                a.ExePath is null ? null : Native.GetExeIcon(a.ExePath))).ToList(), Native.GetPerfInfo());
        });
        AppsList.ItemsSource = apps;
        SummaryText.Text = $"Ελεύθερη RAM: {ByteSize.Format(perf.PhysAvailable)} από {ByteSize.Format(perf.PhysTotal)}  ·  " +
                           $"Δεσμευμένη μνήμη: {ByteSize.Format(perf.CommitUsed)} από {ByteSize.Format(perf.CommitLimit)}";
    }

    private async Task RunAsync(string text, Func<Task> body)
    {
        if (_busy) return;
        _busy = true;
        RefreshButton.IsEnabled = AppsList.IsEnabled = false;
        BusyBar.Visibility = Visibility.Visible;
        SetStatus(text);
        try { await body(); }
        catch (Exception ex) { SetStatus("Δεν έγινε: " + ex.Message, "CritBrush"); }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = AppsList.IsEnabled = true;
            BusyBar.Visibility = Visibility.Hidden;
        }
    }

    private void SetStatus(string text, string brush = "TextBrush")
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(brush);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync("Ανάγνωση εφαρμογών…", async () =>
    {
        await LoadAsync();
        SetStatus("Η λίστα ανανεώθηκε.");
    });

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    // ---------------- Close / restart ----------------

    private async void Close_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MemoryAppRow row) await EndAsync(row.App, restart: false);
    }

    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MemoryAppRow row) return;
        if (row.IsExplorer) await RestartExplorerAsync();
        else await EndAsync(row.App, restart: true);
    }

    private async Task RestartExplorerAsync()
    {
        if (!Ask("Να ξεκινήσει ξανά ο Explorer;\n\nΗ γραμμή εργασιών θα εξαφανιστεί για λίγα δευτερόλεπτα και τα ανοιχτά παράθυρα φακέλων θα κλείσουν.",
                "Επανεκκίνηση", MessageBoxImage.Question)) return;
        await RunAsync("Επανεκκίνηση του Explorer…", async () =>
        {
            string message = await Task.Run(() => ProcessTools.RestartExplorerAsync());
            await LoadAsync();
            SetStatus(message, "OkBrush");
        });
    }

    private async Task EndAsync(MemoryApp app, bool restart)
    {
        string title = restart ? "Επανεκκίνηση εφαρμογής" : "Κλείσιμο εφαρμογής";
        bool background = app.WindowCount == 0;

        var text = new StringBuilder()
            .AppendLine(restart ? $"Να κλείσει και να ανοίξει ξανά: {app.Title};" : $"Να κλείσει: {app.Title};")
            .AppendLine()
            .AppendLine($"{MemoryAppRow.Processes(app.ProcessCount)}, {ByteSize.Format(app.PrivateBytes)} μνήμη.")
            .AppendLine();
        if (background)
        {
            text.AppendLine("Δεν έχει ανοιχτό παράθυρο, οπότε θα τερματιστεί αμέσως. Ό,τι έκανε εκείνη τη στιγμή θα διακοπεί.");
            if (app.RestartBlocked is not null)
                text.AppendLine().AppendLine("Μπορεί να τη χρησιμοποιεί άλλο πρόγραμμα, που θα σταματήσει να δουλεύει σωστά μέχρι να το ανοίξεις ξανά.");
            AppendHelpers(text, app);
        }
        else
        {
            text.AppendLine("Θα κλείσει κανονικά, σαν να πατάς το Χ. Αν έχεις κάτι που δεν αποθήκευσες, σώσε το πρώτα.");
        }
        if (!Ask(text.ToString().TrimEnd(), title, background ? MessageBoxImage.Warning : MessageBoxImage.Question)) return;

        await RunAsync($"Κλείσιμο: {app.Title}…", async () =>
        {
            // The start command can only be read while the app runs.
            var plan = restart ? await Task.Run(() => MemoryApps.GetLaunchPlan(app)) : null;

            var left = await Task.Run(() => MemoryApps.AskToCloseAsync(app));
            if (left.Processes > 0)
            {
                if (!background && !AskForce(app, left, title))
                {
                    await LoadAsync();
                    SetStatus($"{app.Title}: έμεινε ανοιχτή." + (restart ? " Δεν έγινε επανεκκίνηση." : ""), "WarnBrush");
                    return;
                }
                int alive = await Task.Run(() => MemoryApps.ForceClose(app));
                if (alive > 0)
                {
                    await LoadAsync();
                    SetStatus($"{app.Title}: δεν έκλεισε πλήρως, μένουν {alive}." + (restart ? " Δεν έγινε επανεκκίνηση." : ""), "WarnBrush");
                    return;
                }
            }

            if (plan is null)
            {
                await Task.Delay(600);   // let Windows give the memory back before measuring again
                await LoadAsync();
                SetStatus($"{app.Title}: έκλεισε.", "OkBrush");
                return;
            }

            SetStatus($"Άνοιγμα: {app.Title}…");
            bool running = await Task.Run(() => MemoryApps.LaunchAsync(app, plan));
            await Task.Delay(1500);
            await LoadAsync();
            if (running) SetStatus($"{app.Title}: ξεκίνησε ξανά.", "OkBrush");
            else SetStatus($"{app.Title}: έκλεισε, αλλά δεν φαίνεται να άνοιξε ξανά. Άνοιξέ την από το μενού Έναρξη.", "WarnBrush");
        });
    }

    private bool AskForce(MemoryApp app, MemoryAppLeft left, string title)
    {
        var text = new StringBuilder();
        if (left.Windows > 0)
            text.AppendLine($"Η εφαρμογή {app.Title} δεν έκλεισε. Μάλλον σε ρωτάει κάτι, π.χ. αν θέλεις αποθήκευση.")
                .AppendLine().AppendLine("Πάτα «Όχι» για να δεις το παράθυρό της.")
                .AppendLine().AppendLine("Αν την τερματίσεις τώρα, ό,τι δεν έχει αποθηκευτεί θα χαθεί.");
        else
            text.AppendLine($"Τα παράθυρα έκλεισαν, αλλά η εφαρμογή {app.Title} τρέχει ακόμη στο παρασκήνιο ({MemoryAppRow.Processes(left.Processes)}).");
        AppendHelpers(text, app);
        text.AppendLine().Append("Να τερματιστεί με το ζόρι;");
        return Ask(text.ToString(), title, MessageBoxImage.Warning);
    }

    private static void AppendHelpers(StringBuilder text, MemoryApp app)
    {
        if (app.HelperCount > 0)
            text.AppendLine().AppendLine($"Μαζί κλείνουν και όσα ξεκίνησε η ίδια: {app.HelperSummary}.");
    }

    private bool Ask(string text, string title, MessageBoxImage image) =>
        MessageBox.Show(this, text, title, MessageBoxButton.YesNo, image, MessageBoxResult.No) == MessageBoxResult.Yes;
}
