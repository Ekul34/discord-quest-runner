using System.Text.Json;

namespace DiscordQuestRunner.App;

internal sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiscordQuestRunner");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public bool OrbsOnly { get; set; } = true;
    public bool KeepChecking { get; set; } = true;
    public bool PauseForGames { get; set; } = true;
    public int CheckIntervalMinutes { get; set; } = 60;

    /// <summary>Set once the user has signed in to the hidden copy of Discord.</summary>
    public bool SignedIn { get; set; }

    public static AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
    }
}
