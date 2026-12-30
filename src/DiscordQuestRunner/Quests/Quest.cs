namespace DiscordQuestRunner.Quests;

internal sealed record Quest(
    string Id,
    string Name,
    string? Publisher,
    string? Image,
    int Orbs,
    string Reward,
    string? Task,
    double Target,
    double Progress,
    bool Enrolled,
    bool Completed,
    bool Claimed,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ClaimBy,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ClaimedAt)
{
    public bool IsSupported => Task is not null;
    public bool IsExpired => ExpiresAt <= DateTimeOffset.UtcNow;
    public double SecondsLeft => Math.Max(0, Target - Progress);

    public string TypeName => Task switch
    {
        "PLAY_ON_DESKTOP" => "Play",
        "WATCH_VIDEO" => "Watch",
        "WATCH_VIDEO_ON_MOBILE" => "Watch (phone)",
        _ => "Not supported",
    };
}

internal sealed record JobStatus(string Id, double Progress, double Target, bool Finished, bool Cancelled, string? Error, string? RealGame);

internal sealed record PageState(bool OnQuestPage, bool Captcha, string? Dialog);

internal sealed record EngineState(bool Ready, string[] Missing);

/// <summary>Why the run is waiting, worded for the banner.</summary>
internal sealed record WaitReason(string Title, string Detail);
