using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class EngineUpgradeSelectionTests
{
    [TestMethod]
    [DataRow(IntelEngineFirmwareFamily.ManagementEngine, "9.1.9.1000", "9.1.40.1000")]
    [DataRow(IntelEngineFirmwareFamily.ManagementEngine, "9.1.40.1000", null)]
    [DataRow(IntelEngineFirmwareFamily.ManagementEngine, "9.1.45.3000", null)]
    [DataRow(IntelEngineFirmwareFamily.ManagementEngine, "9.0.9.1000", null)]
    [DataRow(IntelEngineFirmwareFamily.ServerPlatformServices, "3.1.3.72", "3.1.3.121")]
    [DataRow(IntelEngineFirmwareFamily.ServerPlatformServices, "3.1.3.121", null)]
    [DataRow(IntelEngineFirmwareFamily.Unknown, "3.1.3.72", null)]
    [DataRow(IntelEngineFirmwareFamily.ServerPlatformServices, "invalid", null)]
    public void ChoosesOnlyANewerEmbeddedPackageInTheSameBranch(
        IntelEngineFirmwareFamily family, string version, string? expected)
    {
        IntelEngineFirmwareReport source = new(true, 0, 1024, null, family, version, [], []);
        EngineUpdateChoices choices = EngineUpdateLibrary.UpgradesFor(source);
        string? actual = choices.Me.Select(package => package.Version)
            .Concat(choices.Sps.Select(package => package.Version)).SingleOrDefault();
        Assert.AreEqual(expected, actual);
    }
}
