using System.Globalization;

namespace DynaZip.App.Logic.Formatting;

/// <summary>
/// Sizes and times as people read them. Sizes follow File Explorer (1 KB = 1,024 bytes, labelled
/// KB, MB, GB), so a number in DynaZip matches the one Explorer shows for the same file.
/// </summary>
public static class SizeText
{
    private static readonly string[] Units = ["bytes", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (bytes < 0) return string.Empty;
        if (bytes < 1024) return bytes == 1 ? "1 byte" : bytes.ToString("N0", culture) + " bytes";

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // Three significant digits, like Explorer: 1.23 MB, 12.3 MB, 123 MB.
        string format = value < 10 ? "0.##" : value < 100 ? "0.#" : "0";
        return value.ToString(format, culture) + " " + Units[unit];
    }

    /// <summary>Bytes per second as "12.3 MB/s".</summary>
    public static string Speed(double bytesPerSecond, CultureInfo? culture = null) =>
        bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) ? string.Empty : Format((long)bytesPerSecond, culture) + "/s";

    /// <summary>Time left as "5 s", "3 min 20 s" or "1 h 5 min".</summary>
    public static string Duration(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        if (time.TotalSeconds < 60) return $"{Math.Max(1, (int)Math.Ceiling(time.TotalSeconds))} s";
        if (time.TotalMinutes < 60) return time.Seconds == 0 ? $"{time.Minutes} min" : $"{time.Minutes} min {time.Seconds} s";
        return $"{(int)time.TotalHours} h {time.Minutes} min";
    }

    /// <summary>How much smaller the packed data is, as "64%"; empty when it did not shrink.</summary>
    public static string Saving(long size, long packed)
    {
        if (size <= 0 || packed >= size) return size > 0 ? "0%" : string.Empty;
        return ((int)Math.Round(100.0 * (size - packed) / size)).ToString(CultureInfo.InvariantCulture) + "%";
    }

    public static string Date(DateTimeOffset? time, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        return time is { } t ? t.ToLocalTime().ToString("g", culture) : string.Empty;
    }
}
