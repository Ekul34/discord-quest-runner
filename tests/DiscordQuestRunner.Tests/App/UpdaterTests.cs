using DiscordQuestRunner.App;

namespace DiscordQuestRunner.Tests.App;

[TestClass]
public sealed class UpdaterTests
{
    private static readonly Version Current = new(0, 2, 4, 0);

    [TestMethod]
    [DataRow("v0.2.5", true)]
    [DataRow("v0.2.10", true)]
    [DataRow("v1.0.0", true)]
    [DataRow("v0.2.4", false)]
    [DataRow("v0.2.3", false)]
    [DataRow("nightly", false)]
    public void OnlyANewerVersionIsOffered(string tag, bool isOffered) =>
        Assert.AreEqual(isOffered, Updater.FindUpdate(Release(tag), Current) is not null);

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("md5:abc")]
    public void ADownloadWithoutAFingerprintIsNeverOffered(string? digest) =>
        Assert.IsNull(Updater.FindUpdate(Release("v0.2.5", digest), Current));

    [TestMethod]
    public void AReleaseWithoutTheAppIsNotOffered() =>
        Assert.IsNull(Updater.FindUpdate(Release("v0.2.5", name: "Source.zip"), Current));

    [TestMethod]
    public void TheOfferDescribesTheDownload()
    {
        var update = Updater.FindUpdate(Release("v0.2.5"), Current);

        Assert.AreEqual(new AvailableUpdate(new(0, 2, 5), "https://example.com/app.exe", 100, "abc", "https://example.com/release"), update);
    }

    private static Updater.Release Release(string tag, string? digest = "sha256:abc", string name = "DiscordQuestRunner.exe") =>
        new(tag, "https://example.com/release", [new(name, 100, digest, "https://example.com/app.exe")]);
}
