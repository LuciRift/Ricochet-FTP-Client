using System.Globalization;

namespace Ricochet.Ftp.Design;

/// <summary>Turning values into the words people use for them.</summary>
public static class Humanise
{
    /// <summary>How long ago, said the way a person would. Coarse past an
    /// hour, because "3 hr ago" is all a site list needs.</summary>
    public static string Ago(DateTimeOffset? at, DateTimeOffset? now = null)
    {
        if (at is null) return "Never";

        var span = (now ?? DateTimeOffset.Now) - at.Value;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;

        if (span.TotalSeconds < 45) return "Just now";
        if (span.TotalMinutes < 60) return $"{Math.Max(1, (int)span.TotalMinutes)} min ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} hr ago";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays} days ago";
        return at.Value.ToLocalTime().ToString("d MMM", CultureInfo.CurrentCulture);
    }

    /// <summary>A file's modified time in a listing: the time today, the
    /// date this year, the full date before that.</summary>
    public static string Modified(DateTimeOffset? at, DateTimeOffset? now = null)
    {
        if (at is null) return "—";
        var local = at.Value.ToLocalTime();
        var today = (now ?? DateTimeOffset.Now).ToLocalTime();
        if (local.Date == today.Date) return local.ToString("HH:mm", CultureInfo.CurrentCulture);
        if (local.Year == today.Year) return local.ToString("d MMM HH:mm", CultureInfo.CurrentCulture);
        return local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    public static string FullStamp(DateTimeOffset? at) =>
        at is null ? string.Empty : at.Value.ToLocalTime().ToString("dddd d MMMM yyyy, HH:mm:ss", CultureInfo.CurrentCulture);

    /// <summary>Bytes in binary units, the way Explorer shows them: "0 B",
    /// "980 B", "1.2 KB", "34 MB", "2.05 GB".</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1000) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var format = value >= 100 ? "0" : value >= 10 ? "0.#" : "0.##";
        return value.ToString(format, CultureInfo.CurrentCulture) + " " + units[unit];
    }

    public static string Speed(double bytesPerSecond) =>
        bytesPerSecond < 1 ? string.Empty : Bytes((long)bytesPerSecond) + "/s";

    /// <summary>Time left, rounded to what is worth reading.</summary>
    public static string Eta(TimeSpan? left)
    {
        if (left is not { } span) return string.Empty;
        if (span.TotalSeconds < 5) return "a moment left";
        if (span.TotalSeconds < 60) return $"{(int)span.TotalSeconds} s left";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min {span.Seconds:00} s left";
        return $"{(int)span.TotalHours} hr {span.Minutes:00} min left";
    }

    public static string Count(int n, string one, string many) =>
        n.ToString("N0", CultureInfo.CurrentCulture) + " " + (n == 1 ? one : many);
}
