using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class NumaTopologyProfileTests
{
    private static readonly Guid IntelSetup = new("ec87d643-eba4-4bb5-a1e5-3f3e36b20da9");
    private static readonly Guid AmiDefaults = new("4599d26f-1a11-49b8-b91f-858745cff824");
    private const int StoreFileOffset = 0x800048;
    private const int HeaderSize = 24;
    private const int RawOffset = StoreFileOffset + HeaderSize;
    private const int StoreEnd = 0x840000;

    [TestMethod]
    public async Task OnlyMultiSocketProfileEditsTheLatestActiveRecord()
    {
        byte[] image = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage stock = BiosImageLoader.Analyze(image);
        NumaTopologyReport defaults = NumaTopologyProfile.Inspect(image, stock, 2);
        Assert.IsFalse(defaults.StoredSettings);
        Assert.IsFalse(defaults.CanPrepare);
        Assert.AreEqual("Auto", defaults.Cod);

        int[] fields = FindTestOffsets(image, stock);
        int payload = AddLinkedIntelSetup(image, fields);
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string source = Path.Combine(folder, "system.bin");
            string destination = Path.Combine(folder, "profile.bin");
            await File.WriteAllBytesAsync(source, image);
            BiosImage bios = await BiosImageLoader.LoadValidatedAsync(source);
            NumaTopologyReport before = NumaTopologyProfile.Inspect(image, bios, 2);
            Assert.AreEqual("Disable", before.Numa);
            Assert.AreEqual("Enable", before.Cod);
            Assert.AreEqual("Disable", before.EarlySnoop);
            Assert.IsTrue(before.StoredSettings);
            Assert.IsTrue(before.CanPrepare);
            Assert.AreEqual(NumaTopologyProfileKind.MultiSocket, before.Profile);

            foreach (int packages in new[] { 0, 5 })
            {
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                    NumaTopologyProfile.PrepareFileAsync(bios, destination, packages));
                Assert.IsFalse(File.Exists(destination));
            }
            Assert.IsTrue(NumaTopologyProfile.SupportsPackageCount(1));
            Assert.IsTrue(NumaTopologyProfile.SupportsPackageCount(4));
            BiosImage stale = bios with { Sha256 = stock.Sha256 };
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                NumaTopologyProfile.PrepareFileAsync(stale, destination, 2));
            Assert.IsFalse(File.Exists(destination));

            BiosImage updated = await NumaTopologyProfile.PrepareFileAsync(bios, destination, 2);
            byte[] result = await BiosImageLoader.ReadVerifiedBytesAsync(updated);
            NumaTopologyReport after = NumaTopologyProfile.Inspect(result, updated, 2);
            Assert.AreEqual("Enable", after.Numa);
            Assert.AreEqual("Disable", after.Cod);
            Assert.AreEqual("Enable", after.EarlySnoop);
            Assert.AreEqual(before.HomeSnoop, after.HomeSnoop);
            Assert.IsTrue(after.Configured);
            Assert.IsFalse(after.CanPrepare);
            CollectionAssert.AreEquivalent(fields.Select(offset => payload + offset).ToArray(),
                Enumerable.Range(0, image.Length).Where(index => image[index] != result[index]).ToArray());
            CollectionAssert.AreEqual(image, await File.ReadAllBytesAsync(source));
            string repeated = Path.Combine(folder, "repeated.bin");
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                NumaTopologyProfile.PrepareFileAsync(updated, repeated, 4));
            Assert.IsFalse(File.Exists(repeated));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task SingleSocketProfileKeepsEarlySnoopAndChangesOnlyNumaAndCod()
    {
        byte[] image = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage stock = BiosImageLoader.Analyze(image);
        int[] fields = FindTestOffsets(image, stock);
        int payload = AddLinkedIntelSetup(image, fields);
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string source = Path.Combine(folder, "system.bin");
            string destination = Path.Combine(folder, "profile.bin");
            await File.WriteAllBytesAsync(source, image);
            BiosImage bios = await BiosImageLoader.LoadValidatedAsync(source);
            NumaTopologyReport before = NumaTopologyProfile.Inspect(image, bios, 1);
            Assert.AreEqual("Disable", before.Numa);
            Assert.AreEqual("Enable", before.Cod);
            Assert.AreEqual("Disable", before.EarlySnoop);
            Assert.AreEqual(NumaTopologyProfileKind.SingleSocket, before.Profile);
            Assert.IsTrue(before.StoredSettings);
            Assert.IsTrue(before.CanPrepare);

            BiosImage updated = await NumaTopologyProfile.PrepareFileAsync(bios, destination, 1);
            byte[] result = await BiosImageLoader.ReadVerifiedBytesAsync(updated);
            NumaTopologyReport after = NumaTopologyProfile.Inspect(result, updated, 1);
            Assert.AreEqual("Enable", after.Numa);
            Assert.AreEqual("Disable", after.Cod);
            Assert.AreEqual("Disable", after.EarlySnoop);
            Assert.AreEqual(before.HomeSnoop, after.HomeSnoop);
            Assert.IsTrue(after.Configured);
            Assert.IsFalse(after.CanPrepare);
            CollectionAssert.AreEquivalent(
                new[] { payload + fields[0], payload + fields[1] },
                Enumerable.Range(0, image.Length).Where(index => image[index] != result[index]).ToArray());
            CollectionAssert.AreEqual(image, await File.ReadAllBytesAsync(source));
            string repeated = Path.Combine(folder, "repeated.bin");
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                NumaTopologyProfile.PrepareFileAsync(updated, repeated, 1));
            Assert.IsFalse(File.Exists(repeated));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void BrokenDataLinkNeverAuthorizesTheDefaultsAsAnActiveRecord()
    {
        byte[] image = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        BiosImage stock = BiosImageLoader.Analyze(image);
        int[] fields = FindTestOffsets(image, stock);
        int payload = AddLinkedIntelSetup(image, fields);
        image[payload - 1] = 0x80; // The link now points to a named record, not a data-only record.
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(image.AsSpan(StoreFileOffset, StoreEnd - StoreFileOffset), HeaderSize));

        NumaTopologyReport report = NumaTopologyProfile.Inspect(image, stock, 2);
        Assert.IsFalse(report.StoredSettings);
        Assert.IsFalse(report.CanPrepare);
    }

    private static int[] FindTestOffsets(byte[] image, BiosImage bios) =>
        AmiSetupPackageScanner.FindAll(image, bios, default)
            .Where(question => question.Prompt is "Numa" or "COD Enable" or "Early Snoop")
            .OrderBy(question => question.Offset).Select(question => (int)question.Offset).ToArray();

    private static int AddLinkedIntelSetup(byte[] image, int[] fields)
    {
        Assert.HasCount(3, fields);
        Span<byte> file = image.AsSpan(StoreFileOffset, StoreEnd - StoreFileOffset);
        Span<byte> raw = file[HeaderSize..];
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(raw, "StdDefaults", AmiDefaults,
            out int defaultsOffset, out int defaultsSize));
        ReadOnlySpan<byte> defaults = raw.Slice(defaultsOffset, defaultsSize);
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(defaults, "IntelSetup", IntelSetup,
            out int variableOffset, out int variableSize));
        ReadOnlySpan<byte> variable = defaults.Slice(variableOffset, variableSize);

        int start = defaultsOffset + defaultsSize;
        const int NamedHeader = 10 + 16 + 11;
        int length = NamedHeader + variableSize;
        Span<byte> named = raw[start..];
        "NVAR"u8.CopyTo(named);
        BinaryPrimitives.WriteUInt16LittleEndian(named[4..], (ushort)length);
        // Link to the next record, whose payload differs from both this record and StdDefaults.
        named[6] = (byte)length;
        named[7] = (byte)(length >> 8);
        named[8] = 0;
        named[9] = 0x86; // Valid | InlineGuid | AsciiName
        Assert.IsTrue(IntelSetup.TryWriteBytes(named[10..26]));
        "IntelSetup\0"u8.CopyTo(named[26..]);
        variable.CopyTo(named[NamedHeader..]);

        Span<byte> latest = named[length..];
        "NVAR"u8.CopyTo(latest);
        BinaryPrimitives.WriteUInt16LittleEndian(latest[4..], (ushort)(10 + variableSize));
        latest[9] = 0x88; // Valid | DataOnly
        Span<byte> data = latest[10..];
        variable.CopyTo(data);
        data[fields[0]] = 0;
        data[fields[1]] = 1;
        data[fields[2]] = 0;
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(file, HeaderSize));
        return RawOffset + start + length + 10;
    }
}
