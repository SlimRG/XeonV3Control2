using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class NvarWalkerTests
{
    private static readonly Guid FirstGuid = new("11111111-2222-3333-4444-555555555555");
    private static readonly Guid SecondGuid = new("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    [TestMethod]
    public void ReverseGuidIndexFindsBothRecords()
    {
        byte[] store = BuildIndexedStore();
        string firstName = "First";
        string secondName = "Second";
        byte[] firstData = [0x10, 0x11, 0x12, 0x13];
        byte[] secondData = [0x20, 0x21, 0x22];

        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            store, firstName, FirstGuid, out int firstOffset, out int firstSize));
        Assert.AreEqual(17, firstOffset);
        Assert.AreEqual(firstData.Length, firstSize);
        CollectionAssert.AreEqual(firstData, store.AsSpan(firstOffset, firstSize).ToArray());

        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            store, secondName, SecondGuid, out int secondOffset, out int secondSize));
        Assert.AreEqual(39, secondOffset);
        Assert.AreEqual(secondData.Length, secondSize);
        CollectionAssert.AreEqual(secondData, store.AsSpan(secondOffset, secondSize).ToArray());
    }

    [TestMethod]
    public void NestedDefaultsStoreUsesItsOwnReverseIndex()
    {
        byte[] inner = BuildIndexedStore();
        byte[] outer = BuildInlineStore("StdDefaults", SecondGuid, inner, ascii: true);

        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            outer, "StdDefaults", SecondGuid, out int defaultsOffset, out int defaultsSize));
        ReadOnlySpan<byte> defaults = outer.AsSpan(defaultsOffset, defaultsSize);
        CollectionAssert.AreEqual(inner, defaults.ToArray());

        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            defaults, "First", FirstGuid, out int variableOffset, out int variableSize));
        Assert.AreEqual(17, variableOffset);
        Assert.AreEqual(4, variableSize);
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            defaults, "Second", SecondGuid, out _, out _));
    }

    [TestMethod]
    public void MalformedReverseGuidIndexFailsClosedWithoutThrowing()
    {
        // Large reverse index on a short store must not escape the buffer.
        byte[] tiny = BuildIndexedStore()[..16];
        Assert.IsFalse(AmiCStateDefaultsEditor.TryFindNvar(
            tiny, "First", FirstGuid, out _, out _));

        byte[] store = BuildIndexedStore();
        store[10] = 0xFF; // GuidIndex far beyond the store end.
        Assert.IsFalse(AmiCStateDefaultsEditor.TryFindNvar(
            store, "First", FirstGuid, out _, out _));

        // Trailing padding before the reverse GUID table must be erased.
        byte[] indexed = BuildIndexedStore();
        byte[] withPadding = InsertTrailingPadding(indexed, 4);
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(
            withPadding, "Second", SecondGuid, out _, out _));
        withPadding[indexed.Length - 32] = 0x00; // first byte of the erased padding area
        Assert.IsFalse(AmiCStateDefaultsEditor.TryFindNvar(
            withPadding, "Second", SecondGuid, out _, out _));
    }

    [TestMethod]
    public void EveryTruncationPrefixFailsClosedWithoutThrowing()
    {
        byte[] store = BuildIndexedStore();
        for (int length = 0; length < store.Length; length++)
        {
            try
            {
                bool found = AmiCStateDefaultsEditor.TryFindNvar(
                    store.AsSpan(0, length), "First", FirstGuid, out int offset, out int size);
                Assert.IsFalse(found, $"truncated length {length} unexpectedly found the record");
                _ = offset;
                _ = size;
            }
            catch (Exception error) when (error is not AssertFailedException)
            {
                Assert.Fail($"truncated length {length} threw {error.GetType().Name}: {error.Message}");
            }
        }
    }

    [TestMethod]
    public void FindNvarDistinguishesMissingFromMalformed()
    {
        byte[] valid = BuildIndexedStore();
        Assert.AreEqual(AmiCStateDefaultsEditor.NvarLookupStatus.NotFound,
            AmiCStateDefaultsEditor.FindNvar(valid, "Missing", Guid.NewGuid(), out _, out _));
        Assert.AreEqual(AmiCStateDefaultsEditor.NvarLookupStatus.Found,
            AmiCStateDefaultsEditor.FindNvar(valid, "First", FirstGuid, out _, out _));

        byte[] malformed = [.. valid, 0x00];
        Assert.AreEqual(AmiCStateDefaultsEditor.NvarLookupStatus.Invalid,
            AmiCStateDefaultsEditor.FindNvar(malformed, "First", FirstGuid, out _, out _));
    }

    [TestMethod]
    public void InvalidLinksAndNonErasedTrailingBytesAreRejected()
    {
        byte[] data = [1, 2, 3];
        byte[] valid = BuildInlineStore("IntelSetup", FirstGuid, data, ascii: true);
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(valid, "IntelSetup", FirstGuid, out _, out _));

        foreach (int relative in new[] { 1, 0x100 })
        {
            byte[] invalidLink = (byte[])valid.Clone();
            invalidLink[6] = (byte)relative;
            invalidLink[7] = (byte)(relative >> 8);
            invalidLink[8] = (byte)(relative >> 16);
            Assert.IsFalse(AmiCStateDefaultsEditor.TryFindNvar(
                invalidLink, "IntelSetup", FirstGuid, out _, out _, followDataLinks: true));
        }

        byte[] trailing = [.. valid, 0x00];
        Assert.IsFalse(AmiCStateDefaultsEditor.TryFindNvar(
            trailing, "IntelSetup", FirstGuid, out _, out _));
    }

    private static byte[] BuildInlineStore(string name, Guid guid, byte[] data, bool ascii)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name);
        int nameOffset = 26;
        int payloadSize = nameBytes.Length + 1 + data.Length;
        int size = nameOffset + payloadSize;
        byte[] store = new byte[size];
        Array.Fill(store, byte.MaxValue);
        "NVAR"u8.CopyTo(store);
        BinaryPrimitives.WriteUInt16LittleEndian(store.AsSpan(4), checked((ushort)size));
        store[6] = 0xFF;
        store[7] = 0xFF;
        store[8] = 0xFF;
        store[9] = (byte)(0x80 | 0x04 | (ascii ? 0x02 : 0x00));
        guid.TryWriteBytes(store.AsSpan(10, 16));
        if (ascii)
        {
            nameBytes.CopyTo(store, nameOffset);
            store[nameOffset + nameBytes.Length] = 0;
            data.CopyTo(store, nameOffset + nameBytes.Length + 1);
        }
        else
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(name);
            utf16.CopyTo(store, nameOffset);
            data.CopyTo(store, nameOffset + utf16.Length + 2);
        }
        return store;
    }

    private static byte[] BuildIndexedStore()
    {
        byte[] first = BuildIndexedRecord(0, 0, "First", [0x10, 0x11, 0x12, 0x13]);
        byte[] second = BuildIndexedRecord(first.Length, 1, "Second", [0x20, 0x21, 0x22]);
        byte[] store = new byte[first.Length + second.Length + 32];
        Array.Fill(store, byte.MaxValue);
        first.CopyTo(store, 0);
        second.CopyTo(store, first.Length);
        FirstGuid.TryWriteBytes(store.AsSpan(store.Length - 16, 16));
        SecondGuid.TryWriteBytes(store.AsSpan(store.Length - 32, 16));
        return store;
    }

    private static byte[] BuildIndexedRecord(int offset, byte guidIndex, string name, byte[] data)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name);
        int size = 11 + nameBytes.Length + 1 + data.Length;
        byte[] record = new byte[size];
        Array.Fill(record, byte.MaxValue);
        "NVAR"u8.CopyTo(record);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), checked((ushort)size));
        record[9] = 0x82; // Valid | AsciiName, non-inline GUID.
        record[10] = guidIndex;
        nameBytes.CopyTo(record, 11);
        record[11 + nameBytes.Length] = 0;
        data.CopyTo(record, 12 + nameBytes.Length);
        _ = offset;
        return record;
    }

    private static byte[] InsertTrailingPadding(byte[] store, int padding)
    {
        // The GUID table starts after the records at store.Length - 32.
        int recordEnd = store.Length - 32;
        byte[] padded = new byte[store.Length + padding];
        store.AsSpan(0, recordEnd).CopyTo(padded);
        padded.AsSpan(recordEnd, padding).Fill(0xFF);
        store.AsSpan(recordEnd).CopyTo(padded.AsSpan(recordEnd + padding));
        return padded;
    }
}
