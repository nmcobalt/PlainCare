using System.IO;
using System.Text;

namespace PlainCare.Services;

/// <summary>Timed readings in a text file, one per line, kept for two weeks. File trouble never stops the app.</summary>
public sealed class SampleStore<T> where T : class
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(14);

    private readonly string _path;
    private readonly Func<T, DateTime> _time;
    private readonly Func<T, string> _format;
    private readonly Func<string, T?> _parse;
    private readonly List<T> _items = new();

    public SampleStore(string path, Func<T, DateTime> time, Func<T, string> format, Func<string, T?> parse) =>
        (_path, _time, _format, _parse) = (path, time, format, parse);

    public static string DefaultPath(string fileName) => Path.Combine(Path.GetDirectoryName(ActionLog.LogPath)!, fileName);

    public IReadOnlyList<T> Items => _items;

    /// <summary>Reads the file and drops old readings. Bad lines are skipped.</summary>
    public void Load(DateTime now)
    {
        _items.Clear();
        try
        {
            if (!File.Exists(_path)) return;
            var all = File.ReadAllLines(_path).Select(l => _parse(l.Trim('\uFEFF', ' '))).OfType<T>().OrderBy(_time).ToList();
            _items.AddRange(all.Where(s => _time(s) >= now - Keep && _time(s) <= now));
            if (_items.Count < all.Count)
            {
                var tmp = _path + ".tmp";
                File.WriteAllLines(tmp, _items.Select(_format));
                File.Move(tmp, _path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Go on with what was read.
        }
    }

    public void Add(T item)
    {
        _items.Add(item);
        int firstKept = _items.FindIndex(x => _time(x) >= _time(item) - Keep);
        if (firstKept > 0) _items.RemoveRange(0, firstKept);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, _format(item) + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still kept in memory for this run.
        }
    }
}
