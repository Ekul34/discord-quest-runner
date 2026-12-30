using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiscordQuestRunner.UI;

/// <summary>What one quest row shows.</summary>
internal sealed class QuestCard : INotifyPropertyChanged
{
    private static readonly HttpClient Http = new() { BaseAddress = new("https://cdn.discordapp.com/"), Timeout = TimeSpan.FromSeconds(30) };

    private Quest _quest;

    public QuestCard(Quest quest)
    {
        _quest = quest;
        _ = LoadImageAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ImageSource? Image { get; private set; }

    public string Id => _quest.Id;
    public string Name => _quest.Name;
    public bool HasNote { get; private set; }
    public string Subtitle { get; private set; } = "";
    public string RewardName => _quest.Reward;
    public bool HasOrbs => _quest.Orbs > 0;
    public string RewardText => HasOrbs ? _quest.Orbs.ToString("N0") : _quest.Reward;
    public string Time { get; private set; } = "";

    public string Deadline => _quest switch
    {
        { ClaimedAt: { } claimedAt } => $"Claimed {claimedAt.LocalDateTime:d MMM}",
        { Claimed: true } => "Claimed",
        { Completed: true, ClaimBy: { } claimBy } => $"{TimeText.Rough(claimBy - DateTimeOffset.UtcNow)} to claim",
        _ => $"Ends in {TimeText.Rough(_quest.ExpiresAt - DateTimeOffset.UtcNow)}",
    };

    /// <summary>The exact date, for the tooltip.</summary>
    public string DeadlineDate => _quest switch
    {
        { ClaimedAt: { } claimedAt } => $"{claimedAt.LocalDateTime:d MMMM yyyy, HH:mm}",
        { Completed: true, ClaimBy: { } claimBy } => $"{claimBy.LocalDateTime:d MMMM yyyy, HH:mm}",
        _ => $"{_quest.ExpiresAt.LocalDateTime:d MMMM yyyy, HH:mm}",
    };

    public bool IsUrgent => _quest switch
    {
        { Claimed: true } => false,
        { Completed: true } => _quest.ClaimBy < DateTimeOffset.UtcNow.AddDays(3),
        _ => _quest.ExpiresAt < DateTimeOffset.UtcNow.AddDays(1),
    };

    public void Update(Quest quest, string? note)
    {
        _quest = quest;
        HasNote = note is not null;
        Subtitle = note ?? string.Join("  \u00B7  ", new[] { quest.Publisher, quest.IsSupported ? quest.TypeName : null, quest is { IsSupported: true, Enrolled: false } ? "Not accepted yet" : null }.Where(x => !string.IsNullOrEmpty(x)));
        Time = quest switch
        {
            { Claimed: false, CompletedAt: { } completedAt } => $"Finished {TimeText.Ago(completedAt)}",
            { IsSupported: false } or { Completed: true } => "",
            { Progress: > 0 } => $"Paused, {TimeText.Exact(quest.SecondsLeft)} left",
            _ => TimeText.Exact(quest.Target),
        };
        PropertyChanged?.Invoke(this, new(null));
    }

    /// <summary>Loads larger artwork for the banner. Not kept here, so only the one on screen uses memory.</summary>
    public static Task<ImageSource?> LoadBannerAsync(Quest quest) => DownloadAsync(quest.Image, 1200);

    private async Task LoadImageAsync()
    {
        Image = await DownloadAsync(_quest.Image, 210);
        PropertyChanged?.Invoke(this, new(nameof(Image)));
    }

    private static async Task<ImageSource?> DownloadAsync(string? path, int width)
    {
        if (path?.StartsWith("quests/", StringComparison.Ordinal) != true)
        {
            return null;
        }

        try
        {
            return Decode(await Http.GetByteArrayAsync(path), width);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or NotSupportedException or IOException)
        {
            // The app works without artwork.
            return null;
        }
    }

    private static BitmapImage Decode(byte[] data, int width)
    {
        using var stream = new MemoryStream(data);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.DecodePixelWidth = width;
        image.EndInit();
        image.Freeze();
        return image;
    }
}