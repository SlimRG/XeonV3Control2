using System.Buffers.Binary;
using System.Formats.Asn1;

namespace XeonV3Control.Core;

/// <summary>The pinned Microsoft revocation update and its validated signature lists.</summary>
internal sealed class SecureBootDbxUpdate
{
    // microsoft/secureboot_objects, commit 02bed0f7e6f94645a52336e70972fc17276a25ad.
    internal const int ExpectedSize = 24629;
    internal const string ExpectedSha256 = "2089E3125E611376CB44326B5765674255443B2484F88DE97251939D18055F68";

    private readonly byte[] lists;

    private SecureBootDbxUpdate(byte[] lists) => this.lists = lists;

    internal static SecureBootDbxUpdate Load(ReadOnlySpan<byte> data) => Load(data, ExpectedSize, ExpectedSha256);

    // Allows deterministic tests of the same validation path with a synthetic pinned update.
    internal static SecureBootDbxUpdate Load(ReadOnlySpan<byte> data, int expectedSize, string expectedSha256)
    {
        if (data.Length != expectedSize)
        {
            throw new InvalidDataException(OperationError.CertificateHash);
        }

        byte[] snapshot = data.ToArray();
        string normalized = Sha256Identity.Normalize(expectedSha256, OperationError.CertificateHash);
        if (!Sha256Identity.Matches(snapshot, normalized))
        {
            throw new InvalidDataException(OperationError.CertificateHash);
        }

        byte[] payload = snapshot[AuthenticationPayloadOffset(snapshot)..];
        if (ParseLists(payload).All(list => list.Count == 0))
        {
            throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
        }
        return new SecureBootDbxUpdate(payload);
    }

    internal IReadOnlyDictionary<Guid, int> EntryCounts => CountEntries(lists);

    internal static int AuthenticationPayloadOffset(ReadOnlySpan<byte> data)
    {
        const int timeBytes = EfiSignatureDatabaseSpecification.AuthenticationTimeBytes;
        if (data.Length < EfiSignatureDatabaseSpecification.AuthenticationHeaderBytes ||
            new Guid(data.Slice(EfiSignatureDatabaseSpecification.AuthenticationCertificateTypeOffset, 16)) !=
                EfiSignatureDatabaseSpecification.Pkcs7CertificateType ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[EfiSignatureDatabaseSpecification.AuthenticationCertificateRevisionOffset..]) !=
                EfiSignatureDatabaseSpecification.AuthenticationCertificateRevision ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[EfiSignatureDatabaseSpecification.AuthenticationCertificateKindOffset..]) !=
                EfiSignatureDatabaseSpecification.AuthenticationCertificateKind)
        {
            throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[timeBytes..]);
        if (length <= EfiSignatureDatabaseSpecification.AuthenticationCertificateHeaderBytes || length > data.Length - timeBytes)
        {
            throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
        }

        // The pinned digest authenticates the update bytes. Check that CertData is one
        // complete DER SEQUENCE, without interpreting it as authorization to write a UEFI variable.
        ReadOnlySpan<byte> certificate = data.Slice(EfiSignatureDatabaseSpecification.AuthenticationHeaderBytes,
            (int)length - EfiSignatureDatabaseSpecification.AuthenticationCertificateHeaderBytes);
        try
        {
            AsnDecoder.ReadSequence(certificate, AsnEncodingRules.DER, out _, out int contentLength, out int consumed);
            if (consumed != certificate.Length || contentLength == 0)
            {
                throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
            }
        }
        catch (AsnContentException error)
        {
            throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout, error);
        }

        return timeBytes + (int)length;
    }

    internal static IReadOnlyDictionary<Guid, int> CountEntries(ReadOnlySpan<byte> data) => ParseLists(data)
        .GroupBy(list => list.Type)
        .ToDictionary(group => group.Key, group => group.Sum(list => list.Count));

    internal byte[] Merge(ReadOnlySpan<byte> existing, CancellationToken token)
    {
        var present = new HashSet<(Guid Type, string Hash)>();
        foreach (SignatureList list in ParseLists(existing))
        {
            for (int entry = 0; entry < list.Count; entry++)
            {
                token.ThrowIfCancellationRequested();
                present.Add(Identity(existing, list, entry));
            }
        }

        using var merged = new MemoryStream(existing.Length + lists.Length);
        merged.Write(existing);
        foreach (SignatureList list in ParseLists(lists))
        {
            long start = merged.Position;
            merged.Write(lists.AsSpan(list.Offset, list.PrefixSize));
            int added = 0;
            for (int entry = 0; entry < list.Count; entry++)
            {
                token.ThrowIfCancellationRequested();
                if (present.Add(Identity(lists, list, entry)))
                {
                    merged.Write(lists.AsSpan(list.Offset + list.PrefixSize + entry * list.EntrySize, list.EntrySize));
                    added++;
                }
            }

            if (added == 0)
            {
                merged.SetLength(start);
                merged.Position = start;
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(merged.GetBuffer().AsSpan(
                    (int)start + EfiSignatureDatabaseSpecification.SignatureListSizeOffset),
                    (uint)(list.PrefixSize + added * list.EntrySize));
            }
        }

        byte[] result = merged.ToArray();
        ParseLists(result);
        return result;
    }

    private static (Guid Type, string Hash) Identity(ReadOnlySpan<byte> data, SignatureList list, int entry)
    {
        int ownerBytes = EfiSignatureDatabaseSpecification.SignatureOwnerBytes;
        int offset = list.Offset + list.PrefixSize + entry * list.EntrySize + ownerBytes;
        return (list.Type, Convert.ToHexString(data.Slice(offset, list.EntrySize - ownerBytes)));
    }

    private static List<SignatureList> ParseLists(ReadOnlySpan<byte> data)
    {
        var lists = new List<SignatureList>();
        int offset = 0;
        int entries = 0;
        while (offset < data.Length)
        {
            ReadOnlySpan<byte> remaining = data[offset..];
            if (remaining.Length < EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes ||
                lists.Count >= SecureBootInspectionPolicy.MaximumSignatureLists)
            {
                throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
            }

            var type = new Guid(remaining[..16]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(remaining[EfiSignatureDatabaseSpecification.SignatureListSizeOffset..]);
            uint header = BinaryPrimitives.ReadUInt32LittleEndian(remaining[EfiSignatureDatabaseSpecification.SignatureHeaderSizeOffset..]);
            uint entry = BinaryPrimitives.ReadUInt32LittleEndian(remaining[EfiSignatureDatabaseSpecification.SignatureSizeOffset..]);
            if (!EfiSignatureListValidation.IsValidTypedList(type, remaining.Length, size, header, entry))
            {
                throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
            }

            int prefix = EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes + (int)header;
            int count = ((int)size - prefix) / (int)entry;
            if (count > SecureBootInspectionPolicy.MaximumCertificateEntries - entries)
            {
                throw new InvalidDataException(OperationError.UnsupportedSecureBootLayout);
            }

            lists.Add(new SignatureList(type, offset, prefix, (int)entry, count));
            entries += count;
            offset += (int)size;
        }

        return lists;
    }

    private readonly record struct SignatureList(Guid Type, int Offset, int PrefixSize, int EntrySize, int Count);
}
