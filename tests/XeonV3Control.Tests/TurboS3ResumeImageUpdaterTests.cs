using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TurboS3ResumeImageUpdaterTests
{
    [TestMethod]
    public void ApplyFailureAfterWritesLeavesCallerBufferUnchanged()
    {
        byte[] source = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] original = (byte[])source.Clone();
        // The stock image cannot re-identify as this layout, so validation fails after the writes.
        var layout = new TurboS3ResumeImageUpdater.Layout(0xEB1140, new string('0', 64));
        UndervoltProfile profile = UndervoltProfile.Create([new UndervoltPackage(0, -40, -30)]);

        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() =>
            TurboS3ResumeImageUpdater.Apply(source, layout, profile));

        Assert.AreEqual(TurboCheckDriverReason.OutputInvalid, error.Message);
        CollectionAssert.AreEqual(original, source);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(16)]
    [DataRow(23)]
    [DataRow(0xFFFFFF)]
    [DataRow(0x1000000)]
    [DataRow(0x1000008)]
    public void PadHeaderRejectsLengthOutsideTheAlignedU24Range(int length)
    {
        InvalidDataException error = Assert.ThrowsExactly<InvalidDataException>(() =>
            TurboS3ResumeImageUpdater.PadHeader(length));

        Assert.AreEqual(TurboCheckDriverReason.OutputInvalid, error.Message);
    }

    [TestMethod]
    public void PadHeaderSerializesSizeAsLittleEndianU24BeforeTheStateByte()
    {
        byte[] header = TurboS3ResumeImageUpdater.PadHeader(0x14CD78);

        Assert.AreEqual(AmiSecureBootSpecification.FfsFileHeaderBytes, header.Length);
        Assert.AreEqual(UefiPiCode.FfsPad, header[AmiSecureBootSpecification.FfsTypeOffset]);
        Assert.AreEqual(0x78, header[AmiSecureBootSpecification.FfsSizeOffset]);
        Assert.AreEqual(0xCD, header[AmiSecureBootSpecification.FfsSizeOffset + 1]);
        Assert.AreEqual(0x14, header[AmiSecureBootSpecification.FfsSizeOffset + 2]);
        Assert.AreEqual(0xF8, header[AmiSecureBootSpecification.FfsStateOffset]);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(header, AmiSecureBootSpecification.FfsFileHeaderBytes));
    }

    [TestMethod]
    public void PadHeaderAcceptsLargestAlignedU24Length()
    {
        byte[] header = TurboS3ResumeImageUpdater.PadHeader(0xFFFFF8);

        Assert.AreEqual(0xF8, header[AmiSecureBootSpecification.FfsSizeOffset]);
        Assert.AreEqual(0xFF, header[AmiSecureBootSpecification.FfsSizeOffset + 1]);
        Assert.AreEqual(0xFF, header[AmiSecureBootSpecification.FfsSizeOffset + 2]);
        Assert.AreEqual(0xF8, header[AmiSecureBootSpecification.FfsStateOffset]);
    }
}
