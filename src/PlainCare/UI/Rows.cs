using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace PlainCare.UI;

public abstract class ObservableBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>One line in the Health tab's warnings list.</summary>
public sealed class WarningRow
{
    public WarningRow(Brush fill, string glyph, string message, string? suggestion)
    {
        Fill = fill;
        Glyph = glyph;
        Message = message;
        Suggestion = suggestion ?? "";
    }

    public Brush Fill { get; }
    public string Glyph { get; }
    public string Message { get; }
    public string Suggestion { get; }
    public Visibility SuggestionVisibility =>
        string.IsNullOrWhiteSpace(Suggestion) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>One application in the memory window. Share is relative to the heaviest one.</summary>
public sealed class MemoryAppRow
{
    public MemoryAppRow(MemoryApp app, double share, ImageSource? icon)
    {
        App = app;
        Share = share;
        Icon = icon;
    }

    public MemoryApp App { get; }
    public double Share { get; }
    public ImageSource? Icon { get; }
    public string Memory => ByteSize.Format(App.PrivateBytes);
    public string Details => $"{App.ProcessName} · {Processes(App.ProcessCount)}" + (App.WindowCount == 0 ? " · στο παρασκήνιο" + (App.ExePath is null ? "" : " · " + App.ExePath) : "");
    public bool IsExplorer => App.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
    public bool CanClose => App.CloseBlocked is null;
    public bool CanRestart => App.RestartBlocked is null;
    public string CloseTip => App.CloseBlocked ?? "Κλείνει την εφαρμογή";
    public string RestartTip => App.RestartBlocked ?? "Την κλείνει και την ανοίγει ξανά";

    public static string Processes(int n) => n == 1 ? "1 διεργασία" : $"{n} διεργασίες";
}

/// <summary>One cleanup target in the Cleanup tab, with its checkbox, scan result and run result.</summary>
public sealed class CleanupRow : ObservableBase
{
    private bool _isChecked;
    private CleanupPreview? _preview;
    private string _previewText = "";
    private string _resultText = "";
    private bool _showFiles;
    private string? _filesText;

    public CleanupRow(CleanupTargetInfo target, bool isChecked)
    {
        Target = target;
        _isChecked = isChecked;
    }

    public CleanupTargetInfo Target { get; }
    public string Title => Target.Title;
    public string Description => Target.Description;
    public bool RequiresAdmin => Target.RequiresAdmin;
    public bool IsExternalTool => Target.IsExternalTool;

    /// <summary>True for targets where Execute deletes the exact listed files itself.</summary>
    public bool IsFileBased => !Target.IsExternalTool && Target.Id != "recycle-bin";

    public bool IsChecked
    {
        get => _isChecked;
        set => Set(ref _isChecked, value);
    }

    public CleanupPreview? Preview => _preview;

    public string PreviewText
    {
        get => _previewText;
        private set { if (Set(ref _previewText, value)) Raise(nameof(HasPreviewText)); }
    }

    public bool HasPreviewText => !string.IsNullOrEmpty(_previewText);

    public string ResultText
    {
        get => _resultText;
        set { if (Set(ref _resultText, value)) Raise(nameof(HasResultText)); }
    }

    public bool HasResultText => !string.IsNullOrEmpty(_resultText);

    public bool CanShowFiles => _preview is not null && IsFileBased;

    public bool ShowFiles
    {
        get => _showFiles;
        set { if (Set(ref _showFiles, value)) Raise(nameof(FilesVisible)); }
    }

    public bool FilesVisible => _showFiles && CanShowFiles;

    public string FilesText
    {
        get
        {
            if (_filesText is not null) return _filesText;
            if (_preview is null || _preview.Files.Count == 0) return _filesText = "(Κανένα αρχείο)";
            const int max = 500;
            var text = string.Join(Environment.NewLine, _preview.Files.Take(max));
            if (_preview.Files.Count > max)
                text += Environment.NewLine + $"… και {(_preview.Files.Count - max).ToString("N0", ByteSize.Culture)} ακόμη αρχεία.";
            return _filesText = text;
        }
    }

    public void SetPreview(CleanupPreview? p)
    {
        _preview = p;
        _filesText = null;
        ShowFiles = false;

        if (p is null)
        {
            PreviewText = "";
        }
        else
        {
            var note = string.IsNullOrWhiteSpace(p.Note) ? "" : p.Note;
            if (IsFileBased)
                PreviewText = $"{p.FileCount.ToString("N0", ByteSize.Culture)} αρχεία · {ByteSize.Format(p.Bytes)}"
                              + (note.Length > 0 ? " — " + note : "");
            else
                PreviewText = (p.Bytes > 0 ? ByteSize.Format(p.Bytes) + " — " : "") + note;
        }

        Raise(nameof(Preview));
        Raise(nameof(CanShowFiles));
        Raise(nameof(FilesVisible));
        Raise(nameof(FilesText));
    }

    public void SetError(string message)
    {
        SetPreview(null);
        PreviewText = "Σφάλμα σάρωσης: " + message;
    }
}

/// <summary>One startup entry in the Startup tab. Enabled is two-way bound to the checkbox.</summary>
public sealed class StartupRow : ObservableBase
{
    private bool _enabled;

    public StartupRow(StartupEntry entry)
    {
        Entry = entry;
        _enabled = entry.Enabled;
    }

    public StartupEntry Entry { get; set; }
    public string Name => Entry.Name;
    public string Command => Entry.Command;
    public bool RequiresAdmin => Entry.RequiresAdmin;
    public bool IsSecurity => PlainCare.Services.StartupManager.IsSecuritySoftware(Entry);
    public bool CanToggle => !IsSecurity;

    public string SourceLabel => Entry.Source switch
    {
        StartupSource.UserRun => "Χρήστης (Run)",
        StartupSource.MachineRun => "Υπολογιστής (Run)",
        StartupSource.MachineRun32 => "Υπολογιστής 32-bit (Run)",
        StartupSource.UserStartupFolder => "Φάκελος Startup χρήστη",
        StartupSource.CommonStartupFolder => "Κοινός φάκελος Startup",
        _ => Entry.Source.ToString(),
    };

    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }
}
