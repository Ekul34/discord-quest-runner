using DiscordQuestRunner.UI;

namespace DiscordQuestRunner.Tests.UI;

[TestClass]
public sealed class TimeTextTests
{
    [TestMethod]
    [DataRow(0, "0 sec")]
    [DataRow(59, "59 sec")]
    [DataRow(60, "1 min")]
    [DataRow(61, "2 min")]
    [DataRow(60 * 60, "1 h")]
    [DataRow(94 * 60, "1 h 34 min")]
    [DataRow(24 * 60 * 60, "1 day")]
    [DataRow(80 * 60 * 60, "3 days")]
    public void Rough(int seconds, string expected) => Assert.AreEqual(expected, TimeText.Rough(TimeSpan.FromSeconds(seconds)));

    [TestMethod]
    [DataRow(29, "29 sec")]
    [DataRow(92, "1 min 32 sec")]
    [DataRow(900, "15 min")]
    public void Exact(int seconds, string expected) => Assert.AreEqual(expected, TimeText.Exact(seconds));
}
