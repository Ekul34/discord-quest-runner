using DiscordQuestRunner.Quests;

namespace DiscordQuestRunner.Tests.Quests;

[TestClass]
public sealed class QuestQueueTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void QuickestRunsFirst() =>
        AssertOrder(["video", "short", "long"], Quest("long", 30), Quest("video", 1), Quest("short", 15));

    [TestMethod]
    public void PartDoneRunsBeforeQuicker() =>
        AssertOrder(["part done", "video"], Quest("video", 1), Quest("part done", 15, minutesDone: 3));

    [TestMethod]
    public void OneThatWouldEndBeforeItsTurnGoesFirst() =>
        AssertOrder(["ending", "part done", "video"], Quest("video", 1), Quest("part done", 15, minutesDone: 3), Quest("ending", 15, endsInMinutes: 30));

    [TestMethod]
    public void OneThatCannotFinishInTimeDoesNotJumpAhead() =>
        AssertOrder(["video", "too late"], Quest("too late", 15, endsInMinutes: 5), Quest("video", 1));

    private static void AssertOrder(string[] expected, params Quest[] quests) =>
        CollectionAssert.AreEqual(expected, QuestQueue.Order(quests, Now).Select(q => q.Id).ToArray());

    private static Quest Quest(string id, double minutes, double minutesDone = 0, double endsInMinutes = 60 * 24 * 7) =>
        new(id, id, null, null, 0, "", "PLAY_ON_DESKTOP", minutes * 60, minutesDone * 60, true, false, false, Now.AddMinutes(endsInMinutes), null, null, null);
}
