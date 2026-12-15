using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmDebugTests
{
    [TestMethod]
    public async Task ReferenceX99ImageReportsTpmEvidenceOnlyFromImage()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(path);

        Assert.IsTrue(image.TpmFirmware.Evidence.Any(item => item.Key == "MSFT0101"));
        Assert.IsTrue(image.TpmFirmware.Evidence.Any(item => item.Key == "TrEE"));
        Assert.IsTrue(image.TpmFirmware.Evidence.Any(item => item.Key == "PTP"));
        Assert.IsTrue(image.TpmFirmware.Descriptor.Available);
        Assert.AreEqual(0x100, image.TpmFirmware.Descriptor.PchStrapBase);
        Assert.AreEqual(21, image.TpmFirmware.Descriptor.DeclaredStrapCount);
        Assert.IsTrue(image.TpmFirmware.Descriptor.PchStraps.Count >= 4);
        Assert.AreEqual(0x41209783u, image.TpmFirmware.Descriptor.PchStraps[0]);
        Assert.AreEqual(0x041F00CFu, image.TpmFirmware.Descriptor.PchStraps[1]);
        Assert.AreEqual(0x91000000u, image.TpmFirmware.Descriptor.PchStraps[2]);
        Assert.AreEqual(TpmTransportHint.Lpc, image.TpmFirmware.Descriptor.Transport);
    }


    [TestMethod]
    public async Task WellsburgSoftStrap1Bit25SelectsSpiTransport()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage baseline = BiosImageLoader.Analyze(source);

        Assert.IsTrue(baseline.TpmFirmware.Descriptor.Available);
        Assert.IsTrue(baseline.TpmFirmware.Descriptor.PchStraps.Count > 1);
        Assert.AreEqual(TpmTransportHint.Lpc, baseline.TpmFirmware.Descriptor.Transport);

        byte[] spiSelected = source.ToArray();
        int strap1Offset = checked(baseline.TpmFirmware.Descriptor.PchStrapBase + sizeof(uint));
        uint strap1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spiSelected.AsSpan(strap1Offset, sizeof(uint)));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
            spiSelected.AsSpan(strap1Offset, sizeof(uint)), strap1 | (1u << 25));

        BiosImage changed = BiosImageLoader.Analyze(spiSelected);
        Assert.AreEqual(TpmTransportHint.Spi, changed.TpmFirmware.Descriptor.Transport);
        Assert.AreEqual(strap1 | (1u << 25), changed.TpmFirmware.Descriptor.PchStraps[1]);
    }

    [TestMethod]
    public async Task DebugDriverInstallAndRemovePreserveUnrelatedFirmwareAndImageEvidence()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage sourceImage = await BiosImageLoader.LoadValidatedAsync(path);
        TpmFirmwareEvidence[] baselineEvidence = sourceImage.TpmFirmware.Evidence.ToArray();

        Assert.IsFalse(TpmRouteFixPackageInspector.IsCurrentInstallation(source, sourceImage));

        TpmDebugDriverPlan install = LegacyTpmPackageBuilder.Plan(source, sourceImage);
        Assert.IsTrue(install.CanExecute);
        Assert.AreEqual(TpmDebugDriverMutation.Install, install.Mutation);
        Assert.IsNotNull(install.FileOffset);
        Assert.IsTrue(install.DriverSize > 0);

        byte[] installedBytes = LegacyTpmPackageBuilder.Apply(source, install);
        BiosImage installed = BiosImageLoader.Analyze(installedBytes);
        BiosImageLoader.EnsureValidBiosImage(installed);

        Assert.AreEqual(source.Length, installedBytes.Length);
        Assert.IsTrue(TpmRouteFixPackageInspector.IsCurrentInstallation(installedBytes, installed));
        TpmRouteFixPackageReport installedPackage = TpmRouteFixPackageInspector.InspectInstallation(installedBytes, installed, default);
        Assert.AreEqual(TpmRouteFixPackageStatus.Current, installedPackage.Status);
        Assert.IsTrue(installedPackage.IsCurrentInstallation);
        Assert.AreEqual(1, installedPackage.DxeCopies);
        Assert.IsTrue(installedPackage.DxeCurrent);
        Assert.AreEqual(1, installedPackage.GetsecCopies);
        Assert.IsTrue(installedPackage.GetsecCurrent);
        if (installedPackage.PeiLayoutCompatible)
        {
            Assert.AreEqual(1, installedPackage.PeiObserverCopies);
            Assert.IsTrue(installedPackage.PeiInstalled);
            Assert.IsTrue(installedPackage.PeiCurrent);
            Assert.IsTrue(installedPackage.PeiAprioriHooked);
        }
        UefiDriverInfo getsec = installed.UefiDrivers.Drivers.Single(driver =>
            driver.FileGuid == TpmTxtGetsecProbePackage.ProbeFileGuid);
        Assert.AreEqual(install.VolumeOffset!.Value, getsec.VolumeOffset);

        byte[] alteredBytes = installedBytes.ToArray();
        alteredBytes[checked((int)install.FileOffset!.Value + install.DriverSize - 1)] ^= 0x01;
        BiosImage altered = BiosImageLoader.Analyze(alteredBytes);
        BiosImageLoader.EnsureValidBiosImage(altered);
        Assert.IsFalse(TpmRouteFixPackageInspector.IsCurrentInstallation(alteredBytes, altered),
            "A byte-different debug-driver FFS must not be authorized for direct flashing.");

        byte[] alteredGetsecBytes = installedBytes.ToArray();
        alteredGetsecBytes[checked((int)getsec.FileOffset + getsec.FileSize - 1)] ^= 0x01;
        BiosImage alteredGetsec = BiosImageLoader.Analyze(alteredGetsecBytes);
        BiosImageLoader.EnsureValidBiosImage(alteredGetsec);
        Assert.IsFalse(TpmRouteFixPackageInspector.IsCurrentInstallation(alteredGetsecBytes, alteredGetsec),
            "A byte-different GETSEC companion must make the diagnostic package non-current.");
        Assert.AreEqual(TpmRouteFixPackageStatus.IncompleteOrForeign,
            TpmRouteFixPackageInspector.InspectInstallation(alteredGetsecBytes, alteredGetsec, default).Status);

        byte[] strandedPeiBytes = installedBytes.ToArray();
        strandedPeiBytes.AsSpan(checked((int)install.FileOffset!.Value), install.DriverSize).Fill(0xFF);
        BiosImage strandedPei = BiosImageLoader.Analyze(strandedPeiBytes);
        BiosImageLoader.EnsureValidBiosImage(strandedPei);
        TpmRouteFixPackageReport strandedPeiPackage = TpmRouteFixPackageInspector.InspectInstallation(strandedPeiBytes, strandedPei, default);
        Assert.IsTrue(strandedPeiPackage.AnyComponentPresent);
        Assert.IsFalse(strandedPeiPackage.IsCurrentInstallation);
        Assert.AreEqual(TpmRouteFixPackageStatus.IncompleteOrForeign, strandedPeiPackage.Status);
        TpmDebugDriverPlan strandedPlan = LegacyTpmPackageBuilder.Plan(strandedPeiBytes, strandedPei);
        Assert.IsFalse(strandedPlan.CanExecute, "A stranded PEIM/companion state must not be stacked with a new owner DXE.");

        CollectionAssert.AreEqual(baselineEvidence, installed.TpmFirmware.Evidence.ToArray(),
            "The debug driver's own strings must not become TPM evidence.");
        AssertOnlyRangesChanged(source, installedBytes,
            (install.FileOffset!.Value, install.DriverSize),
            (getsec.FileOffset, getsec.FileSize));
        AssertFfsEndsAtLastSectionAndKeepsExternalErasePadding(installedBytes,
            checked((int)install.FileOffset!.Value), install.DriverSize);
        AssertFfsEndsAtLastSectionAndKeepsExternalErasePadding(installedBytes,
            checked((int)getsec.FileOffset), getsec.FileSize);

        TpmDebugDriverPlan remove = LegacyTpmPackageBuilder.Plan(installedBytes, installed);
        Assert.IsTrue(remove.CanExecute);
        Assert.AreEqual(TpmDebugDriverMutation.Remove, remove.Mutation);
        byte[] removedBytes = LegacyTpmPackageBuilder.Apply(installedBytes, remove);
        BiosImage removed = BiosImageLoader.Analyze(removedBytes);
        BiosImageLoader.EnsureValidBiosImage(removed);

        TpmRouteFixPackageReport removedPackage = TpmRouteFixPackageInspector.InspectInstallation(removedBytes, removed, default);
        Assert.AreEqual(TpmRouteFixPackageStatus.NotInstalled, removedPackage.Status);
        Assert.IsFalse(removedPackage.AnyComponentPresent);
        CollectionAssert.AreEqual(baselineEvidence, removed.TpmFirmware.Evidence.ToArray(),
            "Deleted debug-driver bytes must not become TPM evidence.");
        AssertOnlyRangesChanged(installedBytes, removedBytes,
            (remove.FileOffset!.Value, remove.DriverSize),
            (getsec.FileOffset, getsec.FileSize));

        TpmDebugDriverPlan reinstall = LegacyTpmPackageBuilder.Plan(removedBytes, removed);
        Assert.IsTrue(reinstall.CanExecute);
        Assert.AreEqual(TpmDebugDriverMutation.Install, reinstall.Mutation);
        Assert.AreEqual(install.FileOffset, reinstall.FileOffset, "Removal must reclaim the owned FFS slot.");
        byte[] reinstalledBytes = LegacyTpmPackageBuilder.Apply(removedBytes, reinstall);
        CollectionAssert.AreEqual(installedBytes, reinstalledBytes,
            "Install -> remove -> install must be byte-for-byte deterministic.");
    }

    private static void AssertFfsEndsAtLastSectionAndKeepsExternalErasePadding(byte[] image, int fileOffset, int fileSize)
    {
        Assert.IsTrue(fileSize >= 24);
        Assert.AreEqual(fileSize, image[fileOffset + 20] | (image[fileOffset + 21] << 8) |
            (image[fileOffset + 22] << 16), "FFS FileSize must equal the actual FFS byte count.");

        int relative = 24;
        int lastSectionEnd = 24;
        while (relative <= fileSize - 4)
        {
            int absolute = checked(fileOffset + relative);
            int sectionSize = image[absolute] | (image[absolute + 1] << 8) | (image[absolute + 2] << 16);
            Assert.IsTrue(sectionSize >= 4, $"Invalid zero/small section at FFS+0x{relative:X}.");
            Assert.IsTrue(relative <= fileSize - sectionSize, $"Section overruns FFS at FFS+0x{relative:X}.");
            lastSectionEnd = checked(relative + sectionSize);
            if (lastSectionEnd == fileSize)
            {
                break;
            }

            relative = checked((lastSectionEnd + 3) & ~3);
        }

        Assert.AreEqual(fileSize, lastSectionEnd,
            "FFS FileSize must end on the last real section, not include alignment padding or a fake zero-sized section.");

        int alignedEnd = checked((fileOffset + fileSize + 7) & ~7);
        for (int index = fileOffset + fileSize; index < alignedEnd; index++)
        {
            Assert.AreEqual(0xFF, image[index],
                $"FFS 8-byte alignment byte at 0x{index:X} must remain outside FileSize and retain erase polarity.");
        }
    }

    private static void AssertOnlyRangesChanged(byte[] before, byte[] after, params (long Offset, int Length)[] ranges)
    {
        Assert.AreEqual(before.Length, after.Length);
        var normalized = ranges.Select(range =>
        {
            int start = checked((int)range.Offset);
            int end = checked(start + range.Length);
            Assert.IsTrue(start >= 0 && end <= before.Length);
            return (Start: start, End: end);
        }).ToArray();

        bool changed = false;
        for (int index = 0; index < before.Length; index++)
        {
            if (before[index] == after[index]) continue;
            changed = true;
            Assert.IsTrue(normalized.Any(range => index >= range.Start && index < range.End),
                $"Unexpected firmware change at 0x{index:X}; outside owned diagnostic FFS ranges.");
        }
        Assert.IsTrue(changed);
    }
}
