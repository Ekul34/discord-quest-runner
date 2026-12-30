namespace DiscordQuestRunner.UI;

/// <summary>Words every time in the app as a length of time, never as a clock time.</summary>
internal static class TimeText
{
    /// <summary>For countdowns, such as "1 h 34 min" or "3 days".</summary>
    public static string Rough(TimeSpan time)
    {
        if (time.TotalSeconds < 60)
        {
            return $"{Math.Max(0, Math.Ceiling(time.TotalSeconds)):0} sec";
        }

        if (time.TotalDays >= 1)
        {
            var days = (int)time.TotalDays;
            return days == 1 ? "1 day" : $"{days} days";
        }

        var minutes = (int)Math.Ceiling(time.TotalMinutes);
        return minutes < 60 ? $"{minutes} min"
            : minutes % 60 == 0 ? $"{minutes / 60} h"
            : $"{minutes / 60} h {minutes % 60} min";
    }

    public static string Ago(DateTimeOffset time)
    {
        var elapsed = DateTimeOffset.UtcNow - time;
        return elapsed.TotalMinutes < 1 ? "just now" : $"{Rough(elapsed)} ago";
    }

    /// <summary>For the length of a quest, such as "1 min 32 sec".</summary>
    public static string Exact(double seconds) => seconds switch
    {
        < 60 => $"{seconds:0} sec",
        _ when seconds % 60 == 0 => $"{seconds / 60:0} min",
        _ => $"{Math.Floor(seconds / 60):0} min {Math.Floor(seconds % 60):0} sec",
    };
}
