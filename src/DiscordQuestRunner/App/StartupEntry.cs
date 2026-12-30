using Microsoft.Win32;

namespace DiscordQuestRunner.App;

/// <summary>Opens the app in the tray when the user signs in to Windows.</summary>
internal static class StartupEntry
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Where Windows records entries the user switched off in Task Manager. The first byte is odd when off.</summary>
    private const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "DiscordQuestRunner";

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled => Read(RunPath) is not null && !(Read(ApprovedPath) is byte[] { Length: > 0 } state && state[0] % 2 == 1);

    public static void Set(bool enabled)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunPath);
        if (enabled)
        {
            run.SetValue(ValueName, Command);
        }
        else
        {
            run.DeleteValue(ValueName, throwOnMissingValue: false);
        }

        // Otherwise an entry switched off in Task Manager would stay off after turning it on here.
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedPath, writable: true);
        approved?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Points the entry at this file if the app has been moved since it was turned on.</summary>
    public static void Repair()
    {
        if (Read(RunPath) is string command && command != Command)
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunPath);
            run.SetValue(ValueName, Command);
        }
    }

    private static object? Read(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key?.GetValue(ValueName);
    }
}
