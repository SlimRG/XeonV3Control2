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
        var issues = new List<string>();
        var controls = new List<AmiSetupControlAudit>();
        if (!TryExpand(image, bios, token, out byte[] expanded))
        {
            issues.Add("AMITSESetupData not found or not decodable");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        if (expanded.Length < PageArray + 4 || !expanded.AsSpan(Payload, 4).SequenceEqual("$SPF"u8))
        {
            issues.Add("$SPF signature missing");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        int controlBase = Payload + (int)BitConverter.ToUInt32(expanded, 0x44);
        int varStoreTable = Payload + (int)BitConverter.ToUInt32(expanded, 0x48);
        int formSetTable = Payload + (int)BitConverter.ToUInt32(expanded, 0x54);
        int end = Payload + (int)BitConverter.ToUInt32(expanded, 0x58);
        if (controlBase < PageArray || varStoreTable <= controlBase || formSetTable <= varStoreTable ||
            end > expanded.Length || end <= formSetTable)
        {
            issues.Add($"$SPF header ranges are inconsistent: c=0x{controlBase:X} v=0x{varStoreTable:X} " +
                $"f=0x{formSetTable:X} e=0x{end:X} len=0x{expanded.Length:X}");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        int pageCount = (int)BitConverter.ToUInt32(expanded, PageArray - 0x18 + 0x14);
        if (pageCount <= 0 || PageArray + pageCount * 4 > controlBase)
        {
            issues.Add($"implausible page count {pageCount}");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        // FormSet table: count at the base, u32 entry offsets at +4, entries of 0x14.
        int formSetCount = (int)BitConverter.ToUInt32(expanded, formSetTable);
        if (formSetCount <= 0 || formSetTable + 4 + (formSetCount + 1) * 4 > end)
        {
            issues.Add($"implausible formset count {formSetCount}");
            return new AmiSetupDataReport(0, 0, controls, issues);
        }
        var formSets = new List<Guid>();
        for (int index = 0; index < formSetCount; ++index)
        {
            int entry = formSetTable + (int)BitConverter.ToUInt32(expanded, formSetTable + 4 + index * 4);
            if (entry < formSetTable || entry > end - 0x14)
            {
                issues.Add($"formset {index} entry 0x{entry:X} is out of range");
                formSets.Add(Guid.Empty);
                continue;
            }
            formSets.Add(new Guid(expanded.AsSpan(entry, 16)));
        }

        for (int page = 0; page < pageCount; ++page)
        {
            int pageOffset = Payload + (int)BitConverter.ToUInt32(expanded, PageArray + page * 4);
            if (pageOffset < Payload || pageOffset > controlBase - 0x20)
            {
                issues.Add($"page {page} offset 0x{pageOffset:X} is out of range");
                continue;
            }
            ushort formSetIndex = BitConverter.ToUInt16(expanded, pageOffset + 0x08);
            ushort formId = BitConverter.ToUInt16(expanded, pageOffset + 0x0A);
            ushort pageId = BitConverter.ToUInt16(expanded, pageOffset + 0x10);
            ushort parent = BitConverter.ToUInt16(expanded, pageOffset + 0x12);
            uint controlCount = BitConverter.ToUInt32(expanded, pageOffset + 0x1C);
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
            for (int control = 0; control < (int)controlCount; ++control)
            {
                int controlOffset = controlBase +
                    (int)BitConverter.ToUInt32(expanded, pageOffset + 0x20 + control * 4);
                if (controlOffset < controlBase || controlOffset > varStoreTable - 0x40)
                {
                    issues.Add($"page {page} control {control} offset is out of range");
                    continue;
                }
                controls.Add(new AmiSetupControlAudit(
                    BitConverter.ToUInt32(expanded, controlOffset + 0x08),
                    BitConverter.ToUInt32(expanded, controlOffset + 0x0C),
                    formSet,
                    formId,
                    BitConverter.ToInt64(expanded, controlOffset + 0x28),
                    BitConverter.ToUInt16(expanded, controlOffset + 0x38),
                    BitConverter.ToUInt32(expanded, controlOffset + 0x18),
                    BitConverter.ToUInt16(expanded, controlOffset + 0x14)));
            }
        }
        return new AmiSetupDataReport(pageCount, controls.Count, controls, issues);
    }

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
