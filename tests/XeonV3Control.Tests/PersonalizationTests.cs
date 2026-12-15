using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class PersonalizationTests
{
    [TestMethod]
    public void SectionParserAcceptsUnalignedFinalSectionWithoutTrailingPadding()
    {
        byte[] stream =
        [
            0x08, 0x00, 0x00, AmiSecureBootSpecification.RawSectionType,
            0x11, 0x22, 0x33, 0x44,
            0x06, 0x00, 0x00, AmiSecureBootSpecification.RawSectionType,
            0x55, 0x66
        ];

        Assert.IsTrue(AmiLzmaFfsEditor.TryReadSections(
            stream,
            out IReadOnlyList<AmiLzmaFfsEditor.SectionInfo> sections));
        Assert.AreEqual(2, sections.Count);
        Assert.AreEqual(8, sections[1].Offset);
        Assert.AreEqual(6, sections[1].Size);
    }

    [TestMethod]
    public async Task KnownX99ImageExposesStartupBeeper()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(path);

        Assert.AreEqual(StartupBeeperStatus.Enabled, image.Personalization.Beeper.Status);
    }

    [TestMethod]
    [DataRow("tests", "8DPV11.bin")]
    [DataRow("tests", "TurboUnlock/ForeignCleanup/8DPV11_nalex_upt.bin")]
    [DataRow("tests", "TurboUnlock/ForeignCleanup/jg_x99m_gaming_d4_stock.bin")]
    [DataRow("tests", "TurboUnlock/ForeignCleanup/jg_x99m_gaming_d4_ser8989_unlock.bin")]
    [DataRow("tests", "ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin")]
    [DataRow("tests", "ReferenceBios/X10X9916DV10_DONOR.bin")]
    public async Task StartupBeeperIsLocatedWithoutFixedFunctionOffsets(string directory, string fileName)
    {
        string[] parts = directory.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Append(fileName)
            .ToArray();
        string path = RepositoryTestFiles.Find(parts);
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(path);

        Assert.AreEqual(StartupBeeperStatus.Enabled, image.Personalization.Beeper.Status);
    }

    [TestMethod]
    [DataRow("8DPV11.bin", 0x4080)]
    [DataRow("ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin", 0x4108)]
    [DataRow("ReferenceBios/X10X9916DV10_DONOR.bin", 0x4084)]
    public async Task StartupBeeperCanBeDisabledAndRestoredWithoutChangingNeighbouringFirmware(
        string fileName, int expectedSignalOffset)
    {
        string sourcePath = RepositoryTestFiles.Find("tests", fileName);
        BiosImage source = await BiosImageLoader.LoadValidatedAsync(sourcePath);
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath);
        Assert.IsTrue(PersonalizationInspector.TryLocateBeeperFunction(
            sourceBytes,
            source,
            CancellationToken.None,
            out AmiLzmaFfsEditor.LocatedFile beeperLocated,
            out AmiLzmaFfsEditor.SectionInfo beeperPeSection,
            out byte[] beeperExpanded,
            out int beeperFunctionOffset,
            out _));
        Assert.AreEqual(expectedSignalOffset, beeperFunctionOffset);
        Assert.IsTrue(PersonalizationInspector.TryBuildBeeperDisablePatches(
            beeperExpanded, beeperPeSection, beeperFunctionOffset, out IReadOnlyList<byte[]> disablePatches));
        Assert.IsTrue(disablePatches.Any(patch => patch.Length == 5 && patch[0] == 0xE9));
        Assert.IsTrue(PersonalizationInspector.TryBuildBeeperEnablePatch(
            beeperExpanded, beeperPeSection, beeperFunctionOffset, out int restoreOffset, out byte[] enablePatch));
        Assert.AreEqual(beeperFunctionOffset, restoreOffset);
        int enabledBodyOffset = beeperPeSection.Offset + beeperPeSection.HeaderSize + beeperFunctionOffset;
        Assert.IsTrue(beeperExpanded.AsSpan(enabledBodyOffset, enablePatch.Length).SequenceEqual(enablePatch));
        Assert.IsTrue(beeperExpanded.AsSpan(enabledBodyOffset + 20).StartsWith<byte>(
            [0xBA, 0x01, 0x81, 0x00, 0x00, 0xE8]));

        string disabledPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        string restoredPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        string redisabledPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            BiosImage disabled = await PersonalizationImageUpdater.SetStartupBeeperDisabledAsync(
                sourcePath, disabledPath, source, disabled: true);
            Assert.AreEqual(StartupBeeperStatus.Disabled, disabled.Personalization.Beeper.Status);

            byte[] disabledBytes = await File.ReadAllBytesAsync(disabledPath);
            Assert.IsTrue(PersonalizationInspector.TryLocateBeeperFunction(
                disabledBytes, disabled, CancellationToken.None, out _, out _, out byte[] disabledExpanded,
                out int disabledOffset, out _));
            Assert.AreEqual(expectedSignalOffset, disabledOffset);
            Assert.IsTrue(disablePatches.Any(patch =>
                disabledExpanded.AsSpan(enabledBodyOffset).StartsWith(patch)));
            // Protocol installation, the shared status reporter and all diagnostic paths stay intact.
            Assert.IsTrue(beeperExpanded.AsSpan(0, enabledBodyOffset)
                .SequenceEqual(disabledExpanded.AsSpan(0, enabledBodyOffset)));
            Assert.IsTrue(beeperExpanded.AsSpan(enabledBodyOffset + 5)
                .SequenceEqual(disabledExpanded.AsSpan(enabledBodyOffset + 5)));
            Assert.IsTrue(sourceBytes.AsSpan(0, beeperLocated.File.Offset)
                .SequenceEqual(disabledBytes.AsSpan(0, beeperLocated.File.Offset)));
            Assert.IsTrue(sourceBytes.AsSpan(beeperLocated.File.NextOffset)
                .SequenceEqual(disabledBytes.AsSpan(beeperLocated.File.NextOffset)));

            BiosImage restored = await PersonalizationImageUpdater.SetStartupBeeperDisabledAsync(
                disabledPath, restoredPath, disabled, disabled: false);
            Assert.AreEqual(StartupBeeperStatus.Enabled, restored.Personalization.Beeper.Status);

            byte[] restoredBytes = await File.ReadAllBytesAsync(restoredPath);
            Assert.IsTrue(PersonalizationInspector.TryLocateBeeperFunction(
                restoredBytes, restored, CancellationToken.None, out _, out _, out byte[] restoredExpanded,
                out _, out _));
            CollectionAssert.AreEqual(beeperExpanded, restoredExpanded);
            Assert.IsTrue(sourceBytes.AsSpan(0, beeperLocated.File.Offset)
                .SequenceEqual(restoredBytes.AsSpan(0, beeperLocated.File.Offset)));
            Assert.IsTrue(sourceBytes.AsSpan(beeperLocated.File.NextOffset)
                .SequenceEqual(restoredBytes.AsSpan(beeperLocated.File.NextOffset)));

            BiosImage redisabled = await PersonalizationImageUpdater.SetStartupBeeperDisabledAsync(
                restoredPath, redisabledPath, restored, disabled: true);
            Assert.AreEqual(StartupBeeperStatus.Disabled, redisabled.Personalization.Beeper.Status);
        }
        finally
        {
            File.Delete(disabledPath);
            File.Delete(restoredPath);
            File.Delete(redisabledPath);
        }
    }

    [TestMethod]
    public async Task BeeperPatchRejectsShiftedDispatchAndChangedStatusReports()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        BiosImage image = await BiosImageLoader.LoadValidatedAsync(path);
        Assert.IsTrue(PersonalizationInspector.TryLocateBeeperFunction(
            await File.ReadAllBytesAsync(path), image, CancellationToken.None, out _, out var section,
            out byte[] expanded, out int signal, out _));
        const int Protocol = 0x40F4;
        Assert.AreEqual(0x4108, signal);
        Assert.IsFalse(PersonalizationInspector.TryBuildBeeperDisablePatches(expanded, section, Protocol, out _));

        int start = section.Offset + section.HeaderSize;
        int[] invalidOffsets =
        [
            0x4752, 0x475F,       // First and subsequent loads from the dispatch table
            0x14D8,               // Function list terminator
            0x1570, 0x1578,       // Protocol and beep name pointers
            Protocol + 10,        // ConInDev RIP target
            signal + 21,          // Status code
            signal + 26,          // Reporter target
            signal + 34           // RET
        ];
        foreach (int offset in invalidOffsets)
        {
            byte[] changed = expanded.ToArray();
            changed[start + offset] ^= 1;
            Assert.IsFalse(PersonalizationInspector.TryBuildBeeperDisablePatches(
                changed, section, signal, out _), $"Unexpectedly accepted change at 0x{offset:X}");
            Assert.IsFalse(PersonalizationInspector.TryBuildBeeperEnablePatch(
                changed, section, signal, out _, out _), $"Unexpectedly repaired change at 0x{offset:X}");
        }

        // A second caller sharing the beep routine must never be silenced.
        byte[] shared = expanded.ToArray();
        shared.AsSpan(start + 0x1398, 8).CopyTo(shared.AsSpan(start + 0x13A0));
        Assert.IsFalse(PersonalizationInspector.TryBuildBeeperDisablePatches(shared, section, signal, out _));
    }

    [TestMethod]
    [DataRow("E96F7E0000")] // Legacy live-v15 jump from 0x40F4 to xor eax,eax; ret at 0xBF68
    [DataRow("31C0C3")]
    public async Task LegacyProtocolPatchCanOnlyBeRepairedBeforeEditingTheActualBeep(string prefix)
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        BiosImage original = await BiosImageLoader.LoadValidatedAsync(path);
        byte[] bytes = await File.ReadAllBytesAsync(path);
        Assert.IsTrue(PersonalizationInspector.TryLocateBeeperFunction(
            bytes, original, CancellationToken.None, out var located, out var section, out byte[] originalStream,
            out int signal, out _));
        Assert.IsTrue(UefiFfsVolumeScanner.TryGetLayout(bytes, located.Volume, out var layout));
        int protocol = section.Offset + section.HeaderSize + 0x40F4;
        byte[] patched = originalStream.ToArray();
        Convert.FromHexString(prefix).CopyTo(patched, protocol);
        Assert.IsFalse(PersonalizationInspector.TryBuildBeeperDisablePatches(patched, section, signal, out _));
        byte[] damaged = patched.ToArray();
        damaged[protocol + 5] ^= 1;
        Assert.IsFalse(PersonalizationInspector.TryBuildBeeperEnablePatch(
            damaged, section, signal, out _, out _));

        byte[] candidate = AmiLzmaFfsEditor.RewriteExpandedSectionStreamCandidates(
            bytes.AsSpan(located.File.Offset, located.File.Size), _ => [patched],
            CancellationToken.None, exhaustive: false);
        bytes.AsSpan(located.File.Offset, located.File.NextOffset - located.File.Offset).Fill(layout.EraseByte);
        candidate.CopyTo(bytes, located.File.Offset);

        string legacyPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        string repairedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllBytesAsync(legacyPath, bytes);
            BiosImage legacy = await BiosImageLoader.LoadValidatedAsync(legacyPath);
            Assert.AreEqual(StartupBeeperStatus.LegacyPatch, legacy.Personalization.Beeper.Status);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                PersonalizationImageUpdater.SetStartupBeeperDisabledAsync(
                    legacyPath, repairedPath, legacy, disabled: true));
            Assert.IsFalse(File.Exists(repairedPath));

            BiosImage repaired = await PersonalizationImageUpdater.SetStartupBeeperDisabledAsync(
                legacyPath, repairedPath, legacy, disabled: false);
            Assert.AreEqual(StartupBeeperStatus.Enabled, repaired.Personalization.Beeper.Status);
            Assert.IsTrue(PersonalizationInspector.TryLocateBeeperFunction(
                await File.ReadAllBytesAsync(repairedPath), repaired, CancellationToken.None, out _, out _,
                out byte[] repairedStream, out int repairedSignal, out _));
            Assert.AreEqual(signal, repairedSignal);
            CollectionAssert.AreEqual(originalStream, repairedStream);
        }
        finally
        {
            File.Delete(legacyPath);
            File.Delete(repairedPath);
        }
    }
}
