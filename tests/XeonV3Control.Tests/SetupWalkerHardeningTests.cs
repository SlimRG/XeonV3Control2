using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SetupWalkerHardeningTests
{
    private static readonly Guid AmiDefaultsGuid = new("4599d26f-1a11-49b8-b91f-858745cff824");
    private static readonly Guid NvarStoreFile = new("cef5b9a3-476d-497f-9fdc-e98143e0422c");

    [TestMethod]
    public void FieldLayoutRejectsOverlappingAndOutOfRangeFields()
    {
        Assert.IsTrue(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, 0, 2), (1, 2, 1), (1, 3, 2)], storeSize: 5));
        Assert.IsTrue(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, 4, 1)], storeSize: 5));
        Assert.IsFalse(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, 0, 2), (1, 1, 1)], storeSize: 8));
        Assert.IsFalse(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, 1, 1), (1, 0, 2)], storeSize: 8));
        Assert.IsFalse(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, 4, 2)], storeSize: 5));
        Assert.IsFalse(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, 0, 1), (2, 1, 1)], storeSize: 5));
        Assert.IsFalse(AmiCStateDefaultsEditor.TryValidateFieldLayout(
            [(1, -1, 1)], storeSize: 5));
    }

    [TestMethod]
    public async Task CorruptedBackupNvarCopyBlocksSetupQuestionAccess()
    {
        string path = RepositoryTestFiles.Find("tests", "8DPV11.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        const int primary = 0x800000;
        const int backup = 0x840000;
        int volumeSize = backup - primary;
        source.AsSpan(primary, volumeSize).CopyTo(source.AsSpan(backup, volumeSize));
        SetupQuestionValue? original = SetupQuestionAccess.Read(source, "ACPI T-States");
        if (original is null)
        {
            Assert.Inconclusive("fixture does not expose the Setup question");
        }
        BiosImage bios = BiosImageLoader.Analyze(source);
        UefiFfsFileLocation? backupNvar = null;
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            if (!volume.HeaderChecksumValid ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(source, volume, CancellationToken.None, out _,
                    out IReadOnlyList<UefiFfsFileLocation> files))
            {
                continue;
            }
            foreach (UefiFfsFileLocation file in files)
            {
                if (file.State == FfsFileState.DataValid && file.Guid == NvarStoreFile && file.Offset >= backup)
                {
                    backupNvar = file;
                }
            }
        }
        Assert.IsTrue(backupNvar.HasValue, "backup NVAR FFS copy was not found");
        UefiFfsFileLocation backupFile = backupNvar.Value;
        int rawOffset = backupFile.Offset + backupFile.HeaderSize;
        ReadOnlySpan<byte> raw = source.AsSpan(rawOffset, backupFile.Size - backupFile.HeaderSize);
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            raw, "StdDefaults", AmiDefaultsGuid, out int defaultsOffset, out _));

        source[rawOffset + defaultsOffset] ^= 0xFF; // break the nested StdDefaults NVAR signature
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(
            source.AsSpan(backupFile.Offset, backupFile.Size), backupFile.HeaderSize));
        byte[] corrupted = source.ToArray();
        byte candidate = original.Options.First(option => option.Value != original.Value).Value;

        Assert.IsNull(SetupQuestionAccess.Read(source, original.Prompt));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SetupQuestionAccess.Write(source, original.Prompt, candidate));
        CollectionAssert.AreEqual(corrupted, source, "Failed write must not alter the input image.");
    }

    [TestMethod]
    public void SpfExpandedCountsCannotOverflowAndDuplicatePagesAreDiagnosed()
    {
        byte[] valid = BuildValidSpfAcrossTwoDuplicatePages();
        AmiSetupDataReport report = AmiSetupDataReader.ReadExpanded(valid);
        Assert.AreEqual(2, report.PageCount);
        Assert.AreEqual(1, report.Controls.Count);
        Assert.IsTrue(report.Issues.Any(issue => issue.Contains("reuses page offset", StringComparison.Ordinal)));

        byte[] pageOverflow = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(pageOverflow.AsSpan(0x74), 0x4000_0000);
        AmiSetupDataReport pageOverflowReport = AmiSetupDataReader.ReadExpanded(pageOverflow);
        Assert.AreEqual(0, pageOverflowReport.PageCount);
        Assert.IsTrue(pageOverflowReport.Issues.Count > 0);

        byte[] formSetOverflow = (byte[])valid.Clone();
        int formSetTable = 0x180;
        BinaryPrimitives.WriteUInt32LittleEndian(formSetOverflow.AsSpan(formSetTable), 0x4000_0000);
        AmiSetupDataReport formSetOverflowReport = AmiSetupDataReader.ReadExpanded(formSetOverflow);
        Assert.AreEqual(0, formSetOverflowReport.PageCount);
        Assert.IsTrue(formSetOverflowReport.Issues.Count > 0);

        byte[] truncatedFormSet = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedFormSet.AsSpan(0x54), 0x1FF - 0x14);
        AmiSetupDataReport truncatedReport = AmiSetupDataReader.ReadExpanded(truncatedFormSet);
        Assert.IsTrue(truncatedReport.Issues.Count > 0);

        byte[] overflowControlOffset = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(overflowControlOffset.AsSpan(0xB0), 0xFFFF_FFFF);
        AmiSetupDataReport overflowControlReport = AmiSetupDataReader.ReadExpanded(overflowControlOffset);
        Assert.AreEqual(0, overflowControlReport.Controls.Count);
        Assert.IsTrue(overflowControlReport.Issues.Count > 0);
        Assert.IsFalse(overflowControlReport.Issues.Any(issue => issue.Contains("budget", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SpfExpandedReaderHonorsCancellation()
    {
        byte[] valid = BuildValidSpfAcrossTwoDuplicatePages();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            AmiSetupDataReader.ReadExpanded(valid, new CancellationToken(canceled: true)));
    }

    private static byte[] BuildValidSpfAcrossTwoDuplicatePages()
    {
        const int length = 0x200;
        const int payload = 0x14;
        const int pageArray = 0x78;
        const int controlBase = 0x100;
        const int varStoreTable = 0x140;
        const int formSetTable = 0x180;
        const int end = 0x200;
        const int pageOffset = 0x90;
        byte[] expanded = new byte[length];
        expanded.AsSpan().Fill(0xFF);
        "$SPF"u8.CopyTo(expanded.AsSpan(payload));
        WriteU32(expanded, 0x44, controlBase - payload);
        WriteU32(expanded, 0x48, varStoreTable - payload);
        WriteU32(expanded, 0x54, formSetTable - payload);
        WriteU32(expanded, 0x58, end - payload);
        WriteU32(expanded, 0x74, 2); // page count
        WriteU32(expanded, pageArray, pageOffset - payload);
        WriteU32(expanded, pageArray + 4, pageOffset - payload);

        expanded.AsSpan(pageOffset, 0x20).Clear();
        WriteU32(expanded, pageOffset + 0x1C, 1); // one control
        WriteU32(expanded, pageOffset + 0x20, 0); // control offset == controlBase
        WriteU32(expanded, formSetTable, 1); // one formset
        WriteU32(expanded, formSetTable + 4, 0x10); // entry at formSetTable + 0x10
        Guid.NewGuid().TryWriteBytes(expanded.AsSpan(formSetTable + 0x10, 16));
        return expanded;
    }

    private static void WriteU32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
}
