using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmBiosRepairTests
{
    private const string X10EngineSha256 = "89912EF37AA1E4F00158DA3901432641919AE8521799946A8820F8A46DD9BE45";

    [TestMethod]
    public void EmbeddedX10EngineDonorMatchesPinnedIdentity()
    {
        byte[] donor = TpmBiosRepairPlanner.LoadEngineDonor();

        Assert.AreEqual(0x7FF000, donor.Length);
        Assert.AreEqual(X10EngineSha256, Convert.ToHexString(SHA256.HashData(donor)));
    }

    [TestMethod]
    [DataRow(BiosImageLoader.MinBiosImageBytes - 1)]
    [DataRow(BiosImageLoader.MaxImageBytes + 1)]
    public async Task Me9DonorRejectsFileOutsideTheBiosImageSizeRange(int length)
    {
        string path = Path.Combine(Path.GetTempPath(), $"me9-donor-{Guid.NewGuid():N}.bin");
        try
        {
            using (FileStream stream = File.Open(path, FileMode.CreateNew, FileAccess.Write))
                stream.SetLength(length);

            InvalidDataException error = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => TpmBiosRepairEngineProfiles.LoadConfiguredMe9FullImageAsync(path));

            Assert.AreEqual(TpmBiosRepairReason.Me9DonorImageMismatch, error.Message);
            Assert.AreEqual(FirmwareValidationError.ImageSize, error.InnerException?.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task F8dPlusStubPlansAndAppliesOnlyBoundedX10Repair()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        BiosImageLoader.EnsureValidBiosImage(image);

        Assert.AreEqual("Huananzhi", image.FirmwareIdentity.BoardManufacturer);
        Assert.AreEqual("X99-F8D Plus", image.FirmwareIdentity.BoardName);
        Assert.AreEqual(IntelEngineFirmwareFamily.ServerPlatformServices, image.IntelEngineFirmware.Family);
        Assert.AreEqual("3.1.3.72", image.IntelEngineFirmware.Version);

        TpmBiosRepairPlan plan = TpmBiosRepairPlanner.Plan(source, image);
        Assert.AreEqual(TpmBiosRepairDisposition.Ready, plan.Disposition);
        Assert.IsTrue(plan.BoardMatched);
        Assert.IsTrue(plan.EngineReplacementRequired);
        Assert.AreEqual(TpmBiosRepairEngineProfile.X10Sps31323, plan.EngineProfile);
        Assert.AreEqual(IntelEngineFirmwareFamily.ServerPlatformServices, plan.DonorEngineFamily);
        Assert.AreEqual("3.1.3.23", plan.DonorEngineVersion);
        Assert.AreEqual(X10EngineSha256, plan.DonorEngineSha256);
        Assert.AreEqual(17, plan.Modules.Count);
        Assert.AreEqual(0, plan.ProblemModuleCount,
            "A stock F8D Plus TPM/TCG stack must not trigger blind module insertion or an ambiguous replacement.");
        Assert.AreEqual(0, plan.ReplacementModuleCount,
            "Healthy F8D TPM/TCG modules must be preserved rather than downgraded to X10 variants.");
        Assert.IsTrue(plan.Modules.All(module => module.Disposition == TpmBiosRepairModuleDisposition.Healthy));

        byte[] repaired = TpmBiosRepairImageUpdater.Apply(source, plan);
        Assert.AreEqual(source.Length, repaired.Length);

        FlashRegion descriptor = image.Regions.Single(region => region.Kind == FlashRegionKind.Descriptor && region.WithinImage);
        FlashRegion engine = image.Regions.Single(region => region.Kind == FlashRegionKind.ME && region.WithinImage);
        FlashRegion bios = image.Regions.Single(region => region.Kind == FlashRegionKind.BIOS && region.WithinImage);
        CollectionAssert.AreEqual(
            source.AsSpan(checked((int)descriptor.Offset), checked((int)descriptor.Length)).ToArray(),
            repaired.AsSpan(checked((int)descriptor.Offset), checked((int)descriptor.Length)).ToArray(),
            "The F8D flash descriptor/soft straps must remain byte-for-byte unchanged.");
        CollectionAssert.AreEqual(
            source.AsSpan(checked((int)bios.Offset), checked((int)bios.Length)).ToArray(),
            repaired.AsSpan(checked((int)bios.Offset), checked((int)bios.Length)).ToArray(),
            "A healthy F8D TPM/TCG BIOS stack must remain byte-for-byte unchanged.");
        Assert.AreEqual(X10EngineSha256,
            Convert.ToHexString(SHA256.HashData(repaired.AsSpan(checked((int)engine.Offset), checked((int)engine.Length)))));

        BiosImage result = BiosImageLoader.Analyze(repaired);
        BiosImageLoader.EnsureValidBiosImage(result);
        Assert.AreEqual("3.1.3.23", result.IntelEngineFirmware.Version);
        Assert.AreEqual(X10EngineSha256, result.IntelEngineFirmware.RegionSha256);
        TpmBiosRepairPlan after = TpmBiosRepairPlanner.Plan(repaired, result);
        Assert.AreEqual(TpmBiosRepairDisposition.Current, after.Disposition);
        Assert.IsTrue(after.Modules.All(module => module.Disposition == TpmBiosRepairModuleDisposition.Healthy));
    }

    [TestMethod]
    public void TpmRepairCatalogPinsKnownGoodF8dPlusModuleHashes()
    {
        string manifest = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Firmware", "TpmRepair", "X10X99", "manifest.json"));

        StringAssert.Contains(manifest, "KnownHealthySourceSha256");
        Assert.AreEqual(17, manifest.Split("\"KnownHealthySourceSha256\"", StringSplitOptions.None).Length - 1);
    }

    [TestMethod]
    public void TpmRepairDonorCatalogExcludesTxtAndX10BmcPayloads()
    {
        string manifest = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Firmware", "TpmRepair", "X10X99", "manifest.json"));

        StringAssert.Contains(manifest, "Tpm20PlatformDxe");
        StringAssert.Contains(manifest, "AmiTpm20PlatformPei");
        Assert.IsFalse(manifest.Contains("TxtPei", StringComparison.Ordinal));
        Assert.IsFalse(manifest.Contains("TxtDxe", StringComparison.Ordinal));
        Assert.IsFalse(manifest.Contains("AST2400", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(manifest.Contains("IPMI", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void TpmRepairUiMakesFullImageBoundaryExplicit()
    {
        string view = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "TpmView.cs"));
        string session = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "SessionLifetime.cs"));

        StringAssert.Contains(view, "ShowIntelEngineRepairCard(TpmResults);");
        StringAssert.Contains(view, "if (!HasUsableIntelEngineRegion())");
        StringAssert.Contains(view, "TpmBiosRepairPlanner.Plan");
        StringAssert.Contains(view, "TpmBiosRepairImageUpdater.ApplyFileAsync");
        StringAssert.Contains(view, "TemporaryBiosArtifact.TpmBiosRepair");
        StringAssert.Contains(view, "ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Tpm);");
        StringAssert.Contains(view, "UiOperationKind.PreparingIntelEngineImage");
        StringAssert.Contains(view, "TpmBiosRepairFullImageWarningMessage");
        StringAssert.Contains(view, "FlashIntelEngine");
        StringAssert.Contains(view, "TpmBiosRepairFlashEngine");
        StringAssert.Contains(view, "X99SpiFlasher(driver).FlashEngine");
        StringAssert.Contains(view, "UiOperationKind.FlashingIntelEngine");
        StringAssert.Contains(view, "DefaultButton = ContentDialogButton.Close");
        StringAssert.Contains(view, "choice != ContentDialogResult.Primary");
        StringAssert.Contains(view, "plan.Disposition != TpmBiosRepairDisposition.Current");
        StringAssert.Contains(view, "IsEnabled = plan.CanApply");
        Assert.IsFalse(view.Contains("IsEnabled = plan.CanApply && operation is null", StringComparison.Ordinal),
            "A repair card rendered while an image-loading operation is active must not permanently latch the prepare button disabled.");
        Assert.IsFalse(view.Contains("IsEnabled = operation is null", StringComparison.Ordinal),
            "TPM repair buttons rely on the globally disabled ContentScroller while an operation is active and must be usable after the operation finishes without a re-render.");
        StringAssert.Contains(session, "TemporaryBiosArtifact.TpmBiosRepair => ApplicationIdentity.TpmBiosRepairedArtifactPrefix");
    }
    [TestMethod]
    public void TpmEngineTsWriterKeepsHardwareCapabilityBounded()
    {
        string driver = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Hardware", "ThrottleStopDriver.cs"));
        string flasher = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "X99SpiFlasher.cs"));

        StringAssert.Contains(driver, "engineRegionStart");
        StringAssert.Contains(driver, "engineRegionEndExclusive");
        StringAssert.Contains(driver, "IsPendingPermittedWrite");
        StringAssert.Contains(driver, "AddressWithinWindow(pendingFlashAddress, length, engineRegionStart, engineRegionEndExclusive)");
        StringAssert.Contains(flasher, "public FirmwareRegionFlashResult FlashEngine");
        StringAssert.Contains(flasher, "EnsureRegionReadWritePermission(protectionSnapshot.Permissions, FlashRegionKind.ME)");
        StringAssert.Contains(flasher, "TpmBiosRepairPlanner.IsKnownLiveEngineSource");
        StringAssert.Contains(flasher, "TpmBiosRepairPlanner.IsExactEngineDonor");
        StringAssert.Contains(flasher, "public LiveIntelEngineFirmwareReport ReadLiveEngineFirmware");
        StringAssert.Contains(flasher, "EnsureRegionReadPermission(permissions, FlashRegionKind.ME)");
        Assert.IsFalse(flasher.Contains("FlashRegionKind.Descriptor", StringComparison.Ordinal) &&
            flasher.Contains("FlashEngine", StringComparison.Ordinal),
            "The Engine writer must not grow into a descriptor writer.");
    }

    [TestMethod]
    public void Me9ProfilePinsExactConfiguredF8dDonorAndRejectsRawRepositoryGeometry()
    {
        string profiles = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "TpmBiosRepairEngineProfiles.cs"));
        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "TpmView.cs"));

        StringAssert.Contains(profiles, "EBF1D04E62BC95F697332D9C920177DDA7DCD49DBE90B4AEEF31D01A3AA836C5");
        StringAssert.Contains(profiles, "F8dMe9Version = \"9.1.40.1000\"");
        StringAssert.Contains(profiles, "F8dEngineLength = 0x7FF000");
        StringAssert.Contains(profiles, "IntelMe91401000FiveMbRgnLength = 0x8D2000");
        StringAssert.Contains(profiles, "LoadConfiguredMe9FullImage");
        string planner = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "TpmBiosRepair.cs"));
        StringAssert.Contains(planner, "catalog.EngineRegion.Sha256",
            "A live X10 control Engine must remain a known source when transitioning to the ME9 profile.");
        StringAssert.Contains(planner, "sourceIsX10Control",
            "An X10-repaired full image must be accepted as a bounded source for the ME9 A/B profile.");
        StringAssert.Contains(planner, "catalog.Target.StubEngineSha256",
            "The stock SPS source must be pinned by Engine SHA rather than version text alone.");
        StringAssert.Contains(view, "TpmBiosRepairProfileMe9");
        StringAssert.Contains(view, "SelectIntelMe9RepairDonor");
        StringAssert.Contains(view, "TpmBiosRepairEngineProfiles.LoadConfiguredMe9FullImage");
        StringAssert.Contains(view, "TpmBiosRepairPlanner.Plan(bytes, image, donor)");
        StringAssert.Contains(view, "TpmBiosRepairImageUpdater.ApplyFileAsync(sourceImage.FilePath, destination, plan, donor, token)");
    }

}
