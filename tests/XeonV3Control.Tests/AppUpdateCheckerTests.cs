using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class AppUpdateCheckerTests
{
    [TestMethod]
    public void SelectsNewestPublishedReleaseIncludingPrereleasesAndIgnoresDrafts()
    {
        const string json = """
            [
              {"tag_name":"v9.9.9","name":"Draft","draft":true,"prerelease":false,"html_url":"https://github.com/SlimRG/XeonV3Control2/releases/tag/v9.9.9"},
              {"tag_name":"v1.2.0","name":"Release 1.2","draft":false,"prerelease":true,"html_url":"https://github.com/SlimRG/XeonV3Control2/releases/tag/v1.2.0"},
              {"tag_name":"v1.1.5","name":"Release 1.1.5","draft":false,"prerelease":false,"html_url":"https://github.com/SlimRG/XeonV3Control2/releases/tag/v1.1.5"}
            ]
            """;
        AppUpdateCheckResult result = AppUpdateChecker.ParseReleases(json, new Version(1, 0, 0));

        Assert.AreEqual(AppUpdateStatus.UpdateAvailable, result.Status);
        Assert.AreEqual(new Version(1, 2, 0), result.LatestVersion);
        Assert.AreEqual("v1.2.0", result.ReleaseTag);
        Assert.AreEqual("https://github.com/SlimRG/XeonV3Control2/releases/tag/v1.2.0", result.ReleaseUrl);
    }

    [TestMethod]
    public void TreatsShortAndNormalizedVersionsAsEquivalent()
    {
        const string json = """
            [{"tag_name":"v0.1","name":"Version 0.1.451","draft":false,"prerelease":true,"html_url":"https://github.com/SlimRG/XeonV3Control2/releases/tag/v0.1"}]
            """;
        AppUpdateCheckResult result = AppUpdateChecker.ParseReleases(json, new Version(0, 1, 0, 0));

        Assert.AreEqual(AppUpdateStatus.UpToDate, result.Status);
        Assert.AreEqual(new Version(0, 1), result.LatestVersion);
    }

    [TestMethod]
    public void UsesReleaseNameWhenTagHasNoVersion()
    {
        const string json = """
            [{"tag_name":"latest","name":"Version 0.3.451","draft":false,"prerelease":false,"html_url":"https://github.com/SlimRG/XeonV3Control2/releases/tag/latest"}]
            """;
        AppUpdateCheckResult result = AppUpdateChecker.ParseReleases(json, new Version(0, 2, 0));

        Assert.AreEqual(AppUpdateStatus.UpdateAvailable, result.Status);
        Assert.AreEqual(new Version(0, 3, 451), result.LatestVersion);
    }

    [TestMethod]
    public void RejectsForeignReleaseUrlAndFallsBackToRepositoryReleases()
    {
        const string json = """
            [{"tag_name":"v2.0.0","name":"Release 2","draft":false,"prerelease":false,"html_url":"https://evil.example/SlimRG/XeonV3Control2/releases/tag/v2.0.0"}]
            """;
        AppUpdateCheckResult result = AppUpdateChecker.ParseReleases(json, new Version(1, 0, 0));

        Assert.AreEqual(AppUpdateStatus.UpdateAvailable, result.Status);
        Assert.AreEqual(AppUpdateChecker.ReleasesUrl, result.ReleaseUrl);
    }

    [TestMethod]
    public void ReturnsNoReleasesWhenNoPublishedReleaseHasAVersion()
    {
        const string json = """
            [
              {"tag_name":"v9.0.0","name":"Draft","draft":true,"prerelease":false},
              {"tag_name":"latest","name":"Nightly","draft":false,"prerelease":true}
            ]
            """;
        AppUpdateCheckResult result = AppUpdateChecker.ParseReleases(json, new Version(1, 0, 0));

        Assert.AreEqual(AppUpdateStatus.NoReleases, result.Status);
        Assert.IsNull(result.LatestVersion);
    }
}
