using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class WindowsRaid0PathTests
{
    [TestMethod]
    [DataRow("8DPV11.bin")]
    [DataRow("ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin")]
    public void ReferenceImageExposesIntelRaidWindowsDriverPath(string relative)
    {
        string[] parts = relative.Split('/');
        byte[] data = File.ReadAllBytes(RepositoryTestFiles.Find(["tests", .. parts]));
        BiosImage image = BiosImageLoader.Analyze(data);
        WindowsRaid0PathReport report = WindowsRaid0Path.Analyze(image);

        Assert.AreEqual(WindowsRaid0PathKind.IntelRaidFirmware, report.Kind);
        Assert.IsTrue(report.ReadyForSignedWindowsDriver);
        Assert.AreEqual("RST", report.Branch);
        Assert.AreEqual("14.8.0.2377", report.Version);
        Assert.AreEqual(1, report.Modules.Count);
        Assert.AreEqual(WindowsRaid0Path.IntelRaidFileGuid, report.Modules[0].FileGuid);
        Assert.AreEqual("RST", report.Modules[0].Branch);
        Assert.AreEqual("14.8.0.2377", report.Modules[0].Version);
        Assert.IsFalse(report.FirmwareUpdateAvailable);
        Assert.IsNull(report.BlockReason);
    }

    [TestMethod]
    public void ImageWithoutIntelRaidModuleReportsUnavailablePath()
    {
        WindowsRaid0PathReport report = WindowsRaid0Path.Analyze(Array.Empty<X99UefiDriverUpdatePlan>());

        Assert.AreEqual(WindowsRaid0PathKind.Unavailable, report.Kind);
        Assert.AreEqual(0, report.Modules.Count);
        Assert.IsFalse(report.ReadyForSignedWindowsDriver);
        Assert.AreEqual(WindowsRaid0PathReport.NoFirmwareModule, report.BlockReason);
    }

    [TestMethod]
    public void DuplicateIntelRaidModulesBlockWindowsPath()
    {
        var first = Plan(X99UefiDriverUpdateDisposition.UpToDate, "RST", "14.8.0.2377", fileOffset: 0x100);
        var second = Plan(X99UefiDriverUpdateDisposition.UpToDate, "RSTe", "5.5.5.1005", fileOffset: 0x200);
        WindowsRaid0PathReport report = WindowsRaid0Path.Analyze([first, second]);

        Assert.AreEqual(WindowsRaid0PathKind.Unavailable, report.Kind);
        Assert.AreEqual(2, report.Modules.Count);
        Assert.IsFalse(report.ReadyForSignedWindowsDriver);
        Assert.AreEqual(WindowsRaid0PathReport.MultipleFirmwareModules, report.BlockReason);
    }

    [TestMethod]
    public void UnknownIntelRaidBranchBlocksWindowsPath()
    {
        X99UefiDriverUpdatePlan plan = Plan(X99UefiDriverUpdateDisposition.UpToDate, null, "1.0",
            component: "Intel RAID EFI") with { Branch = null };
        WindowsRaid0PathReport report = WindowsRaid0Path.Analyze([plan]);

        Assert.AreEqual(WindowsRaid0PathKind.Unavailable, report.Kind);
        Assert.IsFalse(report.ReadyForSignedWindowsDriver);
        Assert.AreEqual(WindowsRaid0PathReport.UnknownBranch, report.BlockReason);
    }

    [TestMethod]
    public void ReviewedFirmwareUpdateIsReportedWithoutHidingReadyPath()
    {
        X99UefiDriverUpdatePlan plan = Plan(X99UefiDriverUpdateDisposition.Ready, "RSTe", "4.6.0.1018") with
        {
            CandidateVersion = "5.5.5.1005"
        };
        WindowsRaid0PathReport report = WindowsRaid0Path.Analyze([plan]);

        Assert.AreEqual(WindowsRaid0PathKind.IntelRaidFirmware, report.Kind);
        Assert.IsTrue(report.ReadyForSignedWindowsDriver);
        Assert.AreEqual("RSTe", report.Branch);
        Assert.IsTrue(report.FirmwareUpdateAvailable);
        Assert.AreEqual("5.5.5.1005", report.Modules[0].CandidateVersion);
        Assert.IsTrue(report.Modules[0].UpdateAvailable);
    }

    private static X99UefiDriverUpdatePlan Plan(
        X99UefiDriverUpdateDisposition disposition,
        string? branch,
        string? version,
        string component = "Intel RST RAID EFI",
        long fileOffset = 0x100) =>
        new(
            disposition,
            [X99UefiDriverUpdateReason.None],
            component,
            branch,
            null,
            version,
            null,
            null,
            new string('A', 64),
            new UefiDriverMutationTarget(WindowsRaid0Path.IntelRaidFileGuid, 0x1000, fileOffset, new string('B', 64)),
            null,
            null);
}
