using System.Globalization;

namespace AccessDeck;

internal static class Format
{
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalDays >= 1) return t.Hours > 0 ? $"{(int)t.TotalDays}d {t.Hours}h" : $"{(int)t.TotalDays}d";
        if (t.TotalHours >= 1) return t.Minutes > 0 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{(int)t.TotalHours}h";
        return $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))}m";
    }

    public static string Remaining(DateTimeOffset? end, DateTimeOffset now)
        => end is null ? "permanent" : end <= now ? "expired" : Duration(end.Value - now);

    public static string Local(DateTimeOffset? value)
        => value is null ? "—" : value.Value.ToLocalTime().ToString("ddd dd MMM HH:mm", CultureInfo.CurrentCulture);

    public static string Hours(double hours) => hours.ToString("0.##", CultureInfo.InvariantCulture);
}
