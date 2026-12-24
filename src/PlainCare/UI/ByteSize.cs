using System.Globalization;
using System.Windows.Data;

namespace PlainCare.UI;

/// <summary>Human-readable byte sizes ("1,9 GB") in Greek number formatting.</summary>
public static class ByteSize
{
    public static CultureInfo Culture { get; } = CreateCulture();

    private static CultureInfo CreateCulture()
    {
        try { return CultureInfo.GetCultureInfo("el-GR"); }
        catch (CultureNotFoundException) { return CultureInfo.CurrentCulture; }
    }

    public static string Format(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return bytes.ToString("N0", Culture) + " B";

        string[] units = { "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString("N1", Culture) + " " + units[unit];
    }
}

/// <summary>Lets DataGrid columns bind a raw byte count (long) and show it formatted, while sorting by the number.</summary>
public sealed class ByteSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            long l => ByteSize.Format(l),
            int i => ByteSize.Format(i),
            _ => "",
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
