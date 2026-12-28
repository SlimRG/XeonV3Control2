using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class MemoryInventoryTests
{
    [TestMethod]
    public void SmbiosTopologyGroupsKnownChannelsAndPreservesRawLocators()
    {
        SmbiosMemoryDevice[] devices =
        [
            Device("DIMM_A1", "BANK_0"),
            Device("DIMM_A2", "BANK_0"),
            Device("CPU1_DIMM_B1", "BANK_1"),
            Device("P1-DIMMA1", "BANK_0"),
            Device("ChannelA-DIMM0", "BANK_2"),
            Device("DIMM 0", "Slot 0"),
            Device("J5", "BANK_1")
        ];

        IReadOnlyList<SmbiosMemoryChannelGroup> groups = SmbiosMemoryTopology.Group(devices);

        Assert.AreEqual(4, groups.Count);
        SmbiosMemoryChannelGroup first = groups[0];
        Assert.IsFalse(first.SocketKnown);
        Assert.IsTrue(first.ChannelKnown);
        Assert.AreEqual("A", first.Channel);
        Assert.AreEqual(3, first.Slots.Count);
        Assert.AreEqual("DIMM_A1", first.Slots[0].Locator);
        Assert.AreEqual("BANK_0", first.Slots[0].BankLocator);
        Assert.AreEqual("ChannelA-DIMM0", first.Slots[2].Locator);

        SmbiosMemoryChannelGroup second = groups[1];
        Assert.AreEqual(1, second.Socket);
        Assert.AreEqual("B", second.Channel);
        Assert.AreEqual("CPU1_DIMM_B1", second.Slots.Single().Locator);

        SmbiosMemoryChannelGroup third = groups[2];
        Assert.AreEqual(1, third.Socket);
        Assert.AreEqual("A", third.Channel);
        Assert.AreEqual("P1-DIMMA1", third.Slots.Single().Locator);

        SmbiosMemoryChannelGroup unknown = groups[3];
        Assert.IsFalse(unknown.SocketKnown);
        Assert.IsFalse(unknown.ChannelKnown);
        Assert.AreEqual(string.Empty, unknown.Channel);
        Assert.AreEqual(2, unknown.Slots.Count);
        Assert.AreEqual("DIMM 0", unknown.Slots[0].Locator);
        Assert.AreEqual("Slot 0", unknown.Slots[0].BankLocator);
        Assert.AreEqual("J5", unknown.Slots[1].Locator);
        Assert.AreEqual("BANK_1", unknown.Slots[1].BankLocator);
    }

    [TestMethod]
    public void SmbiosTopologyReturnsEmptyForNoDevices()
    {
        Assert.AreEqual(0, SmbiosMemoryTopology.Group([]).Count);
    }

    [TestMethod]
    public void BoardMemoryGateRequiresBothX99EvidenceAndX99Host()
    {
        BiosImage x99 = SyntheticImage(["X99"]);
        BiosImage nonX99 = SyntheticImage(["Other"]);

        Assert.AreEqual(BoardMemoryAvailability.Available,
            MemoryBoardGate.Evaluate(x99, hostIsX99: true));
        Assert.IsTrue(MemoryBoardGate.CanShowBoardMemory(x99, hostIsX99: true));
        Assert.AreEqual(BoardMemoryAvailability.UnsupportedHost,
            MemoryBoardGate.Evaluate(x99, hostIsX99: false));
        Assert.IsFalse(MemoryBoardGate.CanShowBoardMemory(x99, hostIsX99: false));
        Assert.AreEqual(BoardMemoryAvailability.UnsupportedImage,
            MemoryBoardGate.Evaluate(nonX99, hostIsX99: true));
        Assert.AreEqual(BoardMemoryAvailability.UnsupportedImage,
            MemoryBoardGate.Evaluate(nonX99, hostIsX99: false));
        Assert.IsFalse(MemoryBoardGate.CanShowBoardMemory(nonX99, hostIsX99: true));
    }

    [TestMethod]
    public void LoaderReservedResourceMapParsesMemoryRangesAndRejectsTruncation()
    {
        byte[] raw = new byte[4 + 16 + 2 * 20];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, 1); // one segment
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4 + 12), 2); // two descriptors
        int first = 4 + 16;
        raw[first] = 3; // CmResourceTypeMemory
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(first + 4), 0x000A0000);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(first + 12), 0x00020000);
        int second = first + 20;
        raw[second] = 3;
        BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(second + 4), 0xFED1C000);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(second + 12), 0x00028000);

        Assert.IsTrue(MemoryResourceMapParser.TryParse(raw, out IReadOnlyList<MemoryMapRange> ranges));
        Assert.AreEqual(2, ranges.Count);
        Assert.AreEqual(0x000A0000UL, ranges[0].Start);
        Assert.AreEqual(0x00020000UL, ranges[0].Length);
        Assert.AreEqual(0xFED1C000UL, ranges[1].Start);
        Assert.AreEqual(0xFED44000UL, ranges[1].EndExclusive);
        Assert.IsFalse(MemoryResourceMapParser.TryParse(raw.AsSpan(0, raw.Length - 1), out _));
        Assert.IsFalse(MemoryResourceMapParser.TryParse(new byte[] { 1, 0, 0, 0 }, out _));
    }

    private static SmbiosMemoryDevice Device(string locator, string bank) =>
        new(0, locator, bank, 8192, 2133, 1866, "Samsung", "M393A2G40DB0", 64, 72);

    private static BiosImage SyntheticImage(IReadOnlyList<string> markers) =>
        new("memory-test.bin", 0, string.Empty, ImageKind.UefiImage, [], [], markers, []);
}
