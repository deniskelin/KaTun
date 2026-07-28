namespace AppTun.Core.Monitoring;

public static class ByteSizeFormatter
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB"];

    public static string Format(long bytes)
    {
        var value = Math.Max(0, bytes);
        var unit = 0;
        var scaled = (double)value;
        while (scaled >= 1024 && unit < Units.Length - 1)
        {
            scaled /= 1024;
            unit++;
        }

        var format = unit switch
        {
            0 => "F0",
            < 3 => "F1",
            _ => "F2"
        };
        return $"{scaled.ToString(format, System.Globalization.CultureInfo.CurrentCulture)} {Units[unit]}";
    }

    public static string FormatRate(double bytesPerSecond) =>
        Format((long)Math.Max(0, bytesPerSecond)) + "/s";

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        return duration.TotalDays >= 1
            ? $"{(int)duration.TotalDays}d {duration.Hours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }
}
