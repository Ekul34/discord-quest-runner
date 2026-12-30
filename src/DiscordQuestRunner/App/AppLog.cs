namespace DiscordQuestRunner.App;

/// <summary>The activity log file. The window shows the lines written while it is open.</summary>
internal static class AppLog
{
    private const long MaxBytes = 1024 * 1024;

    /// <summary>Returns the line as it was written.</summary>
    public static string Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}";
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            var file = new FileInfo(Path.Combine(AppSettings.Folder, "log.txt"));
            if (file is { Exists: true, Length: > MaxBytes })
            {
                file.MoveTo(Path.Combine(AppSettings.Folder, "log.old.txt"), true);
            }

            File.AppendAllText(Path.Combine(AppSettings.Folder, "log.txt"), line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The log on screen is enough if the file is in use.
        }

        return line;
    }
}
