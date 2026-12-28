using System.Buffers.Binary;

namespace XeonV3Control.Core;

/// <summary>One AMITSE setup-page control.</summary>
public sealed record AmiSetupControlAudit(uint StoreIndex, uint QuestionId, Guid FormSet, ushort FormId,
    long IfrOffset, int Width, uint TargetPageId, ushort ControlType = 0);

/// <summary>Read-only summary of the AMI TSE setup data ($SPF).</summary>
public sealed record AmiSetupDataReport(int PageCount, int ControlCount,
    IReadOnlyList<AmiSetupControlAudit> Controls, IReadOnlyList<string> Issues);

/// <summary>
/// Parses the AMITSE setup data in AMITSESetupData ($SPF): page table, page
/// controls and the FormSet table, with bounds checks only. Read-only.
/// All table pointers are relative to the $SPF base at expanded+0x14.
/// </summary>
public static class AmiSetupDataReader
{
    private static readonly Guid SetupDataFile = new("FE612B72-203C-47B1-8560-A66D946EB371");
    private const int Payload = 0x14;    // $SPF base
    private const int PageArray = 0x78;  // u32 page offsets, relative to Payload

    public static AmiSetupDataReport Read(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!TryExpand(image, bios, token, out byte[] expanded))
        {
            return new AmiSetupDataReport(0, 0, [], ["AMITSESetupData not found or not decodable"]);
        }
        return ReadExpanded(expanded, token);
    }

    internal static AmiSetupDataReport ReadExpanded(ReadOnlySpan<byte> expanded, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var issues = new List<string>();
        var controls = new List<AmiSetupControlAudit>();
        if (expanded.Length < PageArray + 4 || !expanded.Slice(Payload, 4).SequenceEqual("$SPF"u8))
        {
            issues.Add("$SPF signature missing");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        long controlBaseLong = Payload + (long)U32(expanded, 0x44);
        long varStoreTableLong = Payload + (long)U32(expanded, 0x48);
        long formSetTableLong = Payload + (long)U32(expanded, 0x54);
        long endLong = Payload + (long)U32(expanded, 0x58);
        if (controlBaseLong < PageArray || varStoreTableLong <= controlBaseLong ||
            formSetTableLong <= varStoreTableLong || endLong > expanded.Length || endLong <= formSetTableLong ||
            controlBaseLong > expanded.Length || varStoreTableLong > expanded.Length ||
            formSetTableLong > expanded.Length)
        {
            issues.Add($"$SPF header ranges are inconsistent: c=0x{controlBaseLong:X} v=0x{varStoreTableLong:X} " +
                $"f=0x{formSetTableLong:X} e=0x{endLong:X} len=0x{expanded.Length:X}");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        int controlBase = (int)controlBaseLong;
        int varStoreTable = (int)varStoreTableLong;
        int formSetTable = (int)formSetTableLong;
        int end = (int)endLong;
        long pageCountLong = U32(expanded, PageArray - 0x18 + 0x14);
        if (pageCountLong <= 0 || (long)PageArray + pageCountLong * 4 > controlBase)
        {
            issues.Add($"implausible page count {pageCountLong}");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        int pageCount = (int)pageCountLong;
        // FormSet table: count at the base, u32 entry offsets at +4, entries of 0x14.
        if (formSetTable > end - 4)
        {
            issues.Add("implausible formset count: table header is truncated");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        long formSetCountLong = U32(expanded, formSetTable);
        if (formSetCountLong <= 0 ||
            (long)formSetTable + 4 + (formSetCountLong + 1) * 4 > end)
        {
            issues.Add($"implausible formset count {formSetCountLong}");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        int formSetCount = (int)formSetCountLong;
        var formSets = new List<Guid>();
        for (int index = 0; index < formSetCount; ++index)
        {
            token.ThrowIfCancellationRequested();
            long entryLong = formSetTable + (long)U32(
                expanded, formSetTable + 4 + index * 4);
            if (entryLong < formSetTable || entryLong > end - 0x14)
            {
                issues.Add($"formset {index} entry 0x{entryLong:X} is out of range");
                formSets.Add(Guid.Empty);
                continue;
            }
            formSets.Add(new Guid(expanded.Slice((int)entryLong, 16)));
        }

        var visitedPages = new HashSet<int>();
        int maximumControls = Math.Max(1, expanded.Length / 4);
        for (int page = 0; page < pageCount; ++page)
        {
            token.ThrowIfCancellationRequested();
            long pageOffsetLong = Payload + (long)U32(expanded, PageArray + page * 4);
            if (pageOffsetLong < Payload || pageOffsetLong > controlBase - 0x20)
            {
                issues.Add($"page {page} offset 0x{pageOffsetLong:X} is out of range");
                continue;
            }
            int pageOffset = (int)pageOffsetLong;
            if (!visitedPages.Add(pageOffset))
            {
                issues.Add($"page {page} reuses page offset 0x{pageOffset:X}");
                continue;
            }
            ushort formSetIndex = U16(expanded, pageOffset + 0x08);
            ushort formId = U16(expanded, pageOffset + 0x0A);
            ushort pageId = U16(expanded, pageOffset + 0x10);
            ushort parent = U16(expanded, pageOffset + 0x12);
            uint controlCount = U32(expanded, pageOffset + 0x1C);
            if (formSetIndex >= formSets.Count)
            {
                issues.Add($"page {page} uses formset index {formSetIndex}");
                continue;
            }
            if (parent >= pageCount) issues.Add($"page {page} has parent {parent}");
            if (pageId > pageCount) issues.Add($"page {page} reports page id {pageId}");
            if (controlCount > (uint)(controlBase - pageOffset - 0x20) / 4)
            {
                issues.Add($"page {page} has an implausible control count {controlCount}");
                continue;
            }
            Guid formSet = formSets[formSetIndex];
            int pageControlCount = (int)controlCount;
            for (int control = 0; control < pageControlCount; ++control)
            {
                token.ThrowIfCancellationRequested();
                long controlOffsetLong = controlBase + (long)U32(
                    expanded, pageOffset + 0x20 + control * 4);
                if (controlOffsetLong < controlBase || controlOffsetLong > varStoreTable - 0x40)
                {
                    issues.Add($"page {page} control {control} offset is out of range");
                    continue;
                }
                if (controls.Count >= maximumControls)
                {
                    issues.Add($"control budget exceeded at page {page} control {control}");
                    return new AmiSetupDataReport(pageCount, controls.Count, controls, issues);
                }
                int controlOffset = (int)controlOffsetLong;
                controls.Add(new AmiSetupControlAudit(
                    U32(expanded, controlOffset + 0x08),
                    U32(expanded, controlOffset + 0x0C),
                    formSet,
                    formId,
                    I64(expanded, controlOffset + 0x28),
                    U16(expanded, controlOffset + 0x38),
                    U32(expanded, controlOffset + 0x18),
                    U16(expanded, controlOffset + 0x14)));
            }
        }
        return new AmiSetupDataReport(pageCount, controls.Count, controls, issues);
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static ushort U16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static long I64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadInt64LittleEndian(data[offset..]);

    private static bool TryExpand(ReadOnlySpan<byte> image, BiosImage bios, CancellationToken token, out byte[] expanded)
    {
        expanded = [];
        foreach (FirmwareVolume volume in bios.Volumes)
        {
            if (!volume.HeaderChecksumValid ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(image, volume, token, out _, out IReadOnlyList<UefiFfsFileLocation> files))
            {
                continue;
            }
            foreach (UefiFfsFileLocation file in files)
            {
                if (file.Guid != SetupDataFile || file.State != FfsFileState.DataValid) continue;
                return AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                    image.Slice(file.Offset, file.Size), token, out expanded, out _, out _, out _);
            }
        }
        return false;
    }
}
