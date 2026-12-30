namespace DiscordQuestRunner.Quests;

/// <summary>Decides the running order. The window uses it too, so the list always matches what will run.</summary>
internal static class QuestQueue
{
    private static readonly TimeSpan TimeBetweenQuests = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SafetyMargin = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Part-done quests first, then quickest first. Quests which would end before their turn move ahead of both.
    /// </summary>
    public static Quest[] Order(IEnumerable<Quest> quests, DateTimeOffset now)
    {
        Quest[] order = [.. quests.OrderByDescending(q => q.Progress > 0).ThenBy(q => q.SecondsLeft).ThenBy(q => q.ExpiresAt)];
        HashSet<string> urgent = [];
        while (FindLate(order, urgent, now) is { } late)
        {
            urgent.Add(late.Id);
            order =
            [
                .. order.Where(q => urgent.Contains(q.Id)).OrderBy(q => q.ExpiresAt),
                .. order.Where(q => !urgent.Contains(q.Id)),
            ];
        }

        return order;
    }

    public static TimeSpan Duration(Quest quest) => TimeSpan.FromSeconds(quest.SecondsLeft) + TimeBetweenQuests;

    private static Quest? FindLate(Quest[] order, HashSet<string> urgent, DateTimeOffset now)
    {
        var finish = now;
        foreach (var quest in order)
        {
            finish += Duration(quest);
            var isLate = finish + SafetyMargin > quest.ExpiresAt;
            var canStillFinish = now + Duration(quest) <= quest.ExpiresAt;
            if (isLate && canStillFinish && !urgent.Contains(quest.Id))
            {
                return quest;
            }
        }

        return null;
    }
}
