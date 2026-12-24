using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

public enum StartupBeeperStatus
{
    NotFound,
    Enabled,
    Disabled,
    Unsupported,
    LegacyPatch
}

public sealed record StartupBeeperInfo(
    StartupBeeperStatus Status,
    Guid FileGuid,
    long VolumeOffset,
    long FileOffset,
    string FfsSha256)
{
    public static StartupBeeperInfo Missing(Guid guid) =>
        new(StartupBeeperStatus.NotFound, guid, -1, -1, string.Empty);
}

public sealed record PersonalizationReport(StartupBeeperInfo Beeper, StartupLogoInfo Logo)
{
    public SmartFanStatus SmartFan { get; init; }

    public static PersonalizationReport Empty { get; } =
        new(StartupBeeperInfo.Missing(PersonalizationInspector.BdsFileGuid), StartupLogoInfo.Missing);
}

public static class PersonalizationInspector
{
    public static readonly Guid BdsFileGuid = new("8f4b8f82-9b91-4028-86e6-f4db7d4c1dff");

    private static readonly Guid ConsoleInDevicesStartedProtocolGuid =
        new("2df1e051-906d-4eff-869d-24e65378fb9e");
    private static readonly byte[] BeeperFunctionName = Encoding.ASCII.GetBytes("ConInAvailabilityBeep\0");
    private static readonly byte[] ConInDevName = Encoding.Unicode.GetBytes("ConInDev\0");
    private static readonly byte[] ReportPrefix =
    [
        0x48, 0x83, 0xEC, 0x38,                   // sub rsp,38h
        0x48, 0x83, 0x64, 0x24, 0x20, 0x00,       // clear the fifth argument
        0x45, 0x33, 0xC9, 0x45, 0x33, 0xC0,       // xor r9d,r9d / xor r8d,r8d
        0x41, 0x8D, 0x49, 0x01, 0xBA              // lea ecx,[r9+1] / mov edx,imm32
    ];
    private static readonly byte[][] InlineReturns =
    [
        [0x31, 0xC0, 0xC3], // xor eax,eax; ret
        [0x33, 0xC0, 0xC3], // xor eax,eax; ret (alternate encoding)
        [0x29, 0xC0, 0xC3], // sub eax,eax; ret
        [0x2B, 0xC0, 0xC3]  // sub eax,eax; ret (alternate encoding)
    ];
    // The dispatch loop ignores RAX. A local jump to this function's own RET is another
    // reversible encoding if the inline return does not fit the original compressed slot.
    private static readonly byte[] SkipReport = [0xE9, 0x1D, 0x00, 0x00, 0x00];
    private sealed record BeeperSite(int Offset, StartupBeeperStatus Status, int RestoreOffset, byte[] RestoreBytes);

    public static PersonalizationReport Inspect(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new(InspectBeeper(source, image, token), StartupLogoImageUpdater.Inspect(source, image, token))
        {
            SmartFan = SmartFanImageUpdater.Inspect(source, image, token)
        };
    }

    internal static bool TryLocateBeeperFunction(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token,
        out AmiLzmaFfsEditor.LocatedFile located,
        out AmiLzmaFfsEditor.SectionInfo peSection,
        out byte[] expanded,
        out int functionFileOffset,
        out StartupBeeperStatus status)
    {
        located = default;
        peSection = default;
        expanded = [];
        functionFileOffset = 0;
        status = StartupBeeperStatus.Unsupported;
        if (!AmiLzmaFfsEditor.TryLocateUniqueFile(source, image, BdsFileGuid, token, out located))
        {
            status = StartupBeeperStatus.NotFound;
            return false;
        }

        ReadOnlySpan<byte> ffs = source.Slice(located.File.Offset, located.File.Size);
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                ffs,
                token,
                out expanded,
                out _,
                out _,
                out _) ||
            !AmiLzmaFfsEditor.TryReadSections(expanded, out IReadOnlyList<AmiLzmaFfsEditor.SectionInfo> sections, token))
        {
            return false;
        }

        AmiLzmaFfsEditor.SectionInfo[] peSections = sections
            .Where(item => item.Type == UefiPiCode.SectionPe32 && item.Size > item.HeaderSize + 0x100)
            .ToArray();
        if (peSections.Length != 1)
        {
            return false;
        }
        peSection = peSections[0];
        if (!TryFindBeeperSite(expanded, peSection, out BeeperSite site))
        {
            status = StartupBeeperStatus.Unsupported;
            return false;
        }
        functionFileOffset = site.Offset;
        status = site.Status;
        return true;
    }

    private static StartupBeeperInfo InspectBeeper(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token)
    {
        _ = TryLocateBeeperFunction(
            source,
            image,
            token,
            out AmiLzmaFfsEditor.LocatedFile located,
            out _,
            out _,
            out _,
            out StartupBeeperStatus status);
        if (status == StartupBeeperStatus.NotFound)
        {
            return StartupBeeperInfo.Missing(BdsFileGuid);
        }
        return new(status, BdsFileGuid, located.Volume.Offset, located.File.Offset, located.Sha256);
    }

    private static bool TryFindBeeperSite(
        ReadOnlySpan<byte> expanded,
        AmiLzmaFfsEditor.SectionInfo peSection,
        out BeeperSite site)
    {
        site = null!;
        if (peSection.Type != UefiPiCode.SectionPe32 ||
            peSection.HeaderSize <= 0 ||
            peSection.Size <= peSection.HeaderSize ||
            peSection.Offset < 0 ||
            peSection.Offset > expanded.Length - peSection.Size)
        {
            return false;
        }

        ReadOnlySpan<byte> pe = expanded.Slice(
            peSection.Offset + peSection.HeaderSize, peSection.Size - peSection.HeaderSize);
        if (!PeLayout.TryParse(pe, out PeLayout layout) ||
            !TryFindDispatchEntries(pe, layout, out int beep, out int protocol, out int progress) ||
            !TryReadReport(pe, layout, progress, 0x01010000, out int progressTarget, out int progressSkip) ||
            progressSkip != 0 ||
            !TryReadReport(pe, layout, beep, 0x8101, out int beepTarget, out int beepSkip) ||
            progressTarget != beepTarget ||
            !TryReadConsoleProtocol(pe, layout, protocol, out byte[] repair))
        {
            return false;
        }

        if (repair.Length != 0)
        {
            // The previous editor disabled InstallConInStartedProtocol one slot before the beep.
            // Only offer a separate restoration of that known edit on an otherwise intact path.
            if (beepSkip != 0)
            {
                return false;
            }
            site = new(beep, StartupBeeperStatus.LegacyPatch, protocol, repair);
            return true;
        }

        var status = beepSkip == 0 ? StartupBeeperStatus.Enabled : StartupBeeperStatus.Disabled;
        site = new(beep, status, beep, ReportPrefix[..SkipReport.Length]);
        return true;
    }

    private static bool TryFindDispatchEntries(
        ReadOnlySpan<byte> pe,
        PeLayout layout,
        out int beep,
        out int protocol,
        out int progress)
    {
        beep = protocol = progress = -1;
        if (!TryFindUniqueRva(pe, layout, BeeperFunctionName, out uint nameRva))
        {
            return false;
        }

        Span<byte> pointer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(pointer, nameRva);
        int nameEntry = pe.IndexOf(pointer);
        if (nameEntry < 0 || nameEntry % sizeof(ulong) != 0 || pe[(nameEntry + 1)..].IndexOf(pointer) >= 0)
        {
            return false;
        }

        int names = nameEntry;
        while (IsAsciiIdentifierPointer(pe, layout, names - sizeof(ulong)))
        {
            names -= sizeof(ulong);
        }
        int namesEnd = nameEntry + sizeof(ulong);
        while (IsAsciiIdentifierPointer(pe, layout, namesEnd))
        {
            namesEnd += sizeof(ulong);
        }

        // AMI terminates the function array with NULL. Some builds store an extra
        // QWORD (3) between that terminator and the parallel list of names.
        if (names < 2 * sizeof(ulong) || nameEntry == names)
        {
            return false;
        }
        int terminator = names - sizeof(ulong);
        if (BinaryPrimitives.ReadUInt64LittleEndian(pe[terminator..]) == 3)
        {
            terminator -= sizeof(ulong);
        }
        int table = terminator - (namesEnd - names);
        if (table < 0 || BinaryPrimitives.ReadUInt64LittleEndian(pe[terminator..]) != 0 ||
            !HasDispatchLoop(pe, layout, table))
        {
            return false;
        }

        for (int entry = names; entry < namesEnd; entry += sizeof(ulong))
        {
            int slot = table + (entry - names);
            ulong rva = BinaryPrimitives.ReadUInt64LittleEndian(pe[slot..]);
            if (rva > uint.MaxValue || !layout.IsExecutableRva((uint)rva) ||
                !layout.TryRvaToFileOffset((uint)rva, out int function))
            {
                return false;
            }
            if (entry == nameEntry)
            {
                beep = function;
                continue;
            }
            ulong name = BinaryPrimitives.ReadUInt64LittleEndian(pe[entry..]);
            if (name > uint.MaxValue || !layout.TryRvaToFileOffset((uint)name, out int offset))
            {
                return false;
            }
            if (entry == nameEntry - sizeof(ulong) && pe[offset..].StartsWith("InstallConInStartedProtocol\0"u8))
            {
                protocol = function;
            }
            if (pe[offset..].StartsWith("ReportConnectConInProgressCode\0"u8))
            {
                progress = function;
            }
        }
        // Do not alter any other dispatch slot which happens to share the same code.
        ReadOnlySpan<byte> pointers = pe[table..terminator];
        int beepSlot = nameEntry - names;
        return protocol >= 0 && progress >= 0 &&
            pointers.IndexOf(pointers.Slice(beepSlot, sizeof(ulong))) == beepSlot &&
            pointers.LastIndexOf(pointers.Slice(beepSlot, sizeof(ulong))) == beepSlot;
    }

    private static bool HasDispatchLoop(ReadOnlySpan<byte> pe, PeLayout layout, int table)
    {
        // mov rax,[rip+table]; xor ebx,ebx; jmp test; call rax; lea rax,[rip+table]
        // inc rbx; mov rax,[rax+rbx*8]; test rax,rax; jne call
        ReadOnlySpan<byte> middle = [0x33, 0xDB, 0xEB, 0x10, 0xFF, 0xD0, 0x48, 0x8D, 0x05];
        ReadOnlySpan<byte> tail = [0x48, 0xFF, 0xC3, 0x48, 0x8B, 0x04, 0xD8, 0x48, 0x85, 0xC0, 0x75, 0xEB];
        for (int scan = 7; scan <= pe.Length - 25;)
        {
            int match = pe[scan..].IndexOf(middle);
            if (match < 0)
            {
                break;
            }
            int loop = scan + match - 7;
            if (loop <= pe.Length - 32 && pe[loop..].StartsWith<byte>([0x48, 0x8B, 0x05]) &&
                pe[(loop + 20)..].StartsWith(tail) &&
                layout.TryFileOffsetToRva(loop, out uint loopRva) && layout.IsExecutableRva(loopRva) &&
                TryRelativeOffset(pe, layout, loop, 7, out int first) && first == table &&
                TryRelativeOffset(pe, layout, loop, 20, out int next) && next == table)
            {
                return true;
            }
            scan += match + 1;
        }
        return false;
    }

    private static bool TryReadReport(
        ReadOnlySpan<byte> pe,
        PeLayout layout,
        int offset,
        uint code,
        out int target,
        out int skip)
    {
        target = skip = 0;
        const int ReportSize = 35;
        if (offset < 0 || offset > pe.Length - ReportSize)
        {
            return false;
        }
        ReadOnlySpan<byte> body = pe.Slice(offset, ReportSize);
        skip = body.StartsWith(SkipReport) ? SkipReport.Length : MatchesInlineDisabledPrefix(body) ? 3 : 0;
        return body[skip..].StartsWith(ReportPrefix.AsSpan(skip)) &&
            BinaryPrimitives.ReadUInt32LittleEndian(body[21..]) == code &&
            body[25] == 0xE8 && body[30..].SequenceEqual<byte>([0x48, 0x83, 0xC4, 0x38, 0xC3]) &&
            TryRelativeOffset(pe, layout, offset, 30, out target) &&
            layout.TryFileOffsetToRva(target, out uint targetRva) && layout.IsExecutableRva(targetRva);
    }

    private static bool TryRelativeOffset(
        ReadOnlySpan<byte> pe,
        PeLayout layout,
        int start,
        int end,
        out int target)
    {
        target = 0;
        return layout.TryFileOffsetToRva(start, out uint rva) &&
            TryAddRelative(rva, end, BinaryPrimitives.ReadInt32LittleEndian(pe[(start + end - 4)..]), out uint value) &&
            layout.TryRvaToFileOffset(value, out target);
    }

    private static bool TryReadConsoleProtocol(
        ReadOnlySpan<byte> pe,
        PeLayout layout,
        int offset,
        out byte[] repair)
    {
        repair = [];
        if (offset < 0 || offset > pe.Length - 19 ||
            !layout.TryFileOffsetToRva(offset, out uint rva) ||
            !TryFindUniqueRva(pe, layout, ConsoleInDevicesStartedProtocolGuid.ToByteArray(), out uint guid) ||
            !TryFindUniqueRva(pe, layout, ConInDevName, out uint name))
        {
            return false;
        }

        ReadOnlySpan<byte> body = pe.Slice(offset, 19);
        ReadOnlySpan<byte> leaGuid = [0x48, 0x8D, 0x15];
        ReadOnlySpan<byte> leaName = [0x48, 0x8D, 0x0D];
        bool swapped = body[7..].StartsWith(leaGuid);
        if (body[14] != 0xE9 ||
            !TryRelativeOffset(pe, layout, offset, 19, out int jump) ||
            !layout.TryFileOffsetToRva(jump, out uint jumpRva) || !layout.IsExecutableRva(jumpRva) ||
            !TryBuildLea(rva, 0, swapped ? leaName : leaGuid, swapped ? name : guid, out byte[] first) ||
            !TryBuildLea(rva, 7, swapped ? leaGuid : leaName, swapped ? guid : name, out byte[] second) ||
            !body[7..].StartsWith(second))
        {
            return false;
        }
        if (body.StartsWith(first))
        {
            return true;
        }

        int changed;
        if (MatchesInlineDisabledPrefix(body))
        {
            changed = 3;
        }
        else if (!swapped && body[0] == 0xE9 &&
                 TryRelativeOffset(pe, layout, offset, 5, out int stub) &&
                 layout.TryFileOffsetToRva(stub, out uint stubRva) && layout.IsExecutableRva(stubRva) &&
                 MatchesInlineDisabledPrefix(pe[stub..]))
        {
            changed = 5;
        }
        else
        {
            return false;
        }
        if (!body[changed..].StartsWith(first.AsSpan(changed)))
        {
            return false;
        }
        repair = first[..changed];
        return true;
    }

    internal static bool TryBuildBeeperDisablePatches(
        ReadOnlySpan<byte> expanded,
        AmiLzmaFfsEditor.SectionInfo peSection,
        int functionFileOffset,
        out IReadOnlyList<byte[]> patches)
    {
        patches = [];
        if (!TryFindBeeperSite(expanded, peSection, out BeeperSite site) ||
            site.Offset != functionFileOffset || site.Status != StartupBeeperStatus.Enabled)
        {
            return false;
        }
        patches = [.. InlineReturns.Select(prefix => prefix.ToArray()), SkipReport.ToArray()];
        return true;
    }

    internal static bool TryBuildBeeperEnablePatch(
        ReadOnlySpan<byte> expanded,
        AmiLzmaFfsEditor.SectionInfo peSection,
        int functionFileOffset,
        out int restoreFileOffset,
        out byte[] patch)
    {
        restoreFileOffset = 0;
        patch = [];
        if (!TryFindBeeperSite(expanded, peSection, out BeeperSite site) || site.Offset != functionFileOffset)
        {
            return false;
        }
        restoreFileOffset = site.RestoreOffset;
        patch = site.RestoreBytes;
        return true;
    }

    private static bool TryBuildLea(
        uint functionRva,
        int instructionOffset,
        ReadOnlySpan<byte> prefix,
        uint targetRva,
        out byte[] instruction)
    {
        instruction = [];
        const int InstructionBytes = 7;
        long displacement = (long)targetRva - ((long)functionRva + instructionOffset + InstructionBytes);
        if (prefix.Length != 3 || displacement is < int.MinValue or > int.MaxValue)
        {
            return false;
        }
        instruction = new byte[InstructionBytes];
        prefix.CopyTo(instruction);
        BinaryPrimitives.WriteInt32LittleEndian(instruction.AsSpan(prefix.Length), (int)displacement);
        return true;
    }

    private static bool MatchesInlineDisabledPrefix(ReadOnlySpan<byte> body)
    {
        foreach (byte[] prefix in InlineReturns)
        {
            if (body.Length >= prefix.Length && body[..prefix.Length].SequenceEqual(prefix))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryFindUniqueRva(
        ReadOnlySpan<byte> pe,
        PeLayout layout,
        ReadOnlySpan<byte> needle,
        out uint rva)
    {
        rva = 0;
        if (needle.IsEmpty)
        {
            return false;
        }
        int offset = pe.IndexOf(needle);
        if (offset < 0 ||
            pe[(offset + 1)..].IndexOf(needle) >= 0 ||
            !layout.TryFileOffsetToRva(offset, out rva))
        {
            rva = 0;
            return false;
        }
        return true;
    }

    private static bool IsAsciiIdentifierPointer(ReadOnlySpan<byte> pe, PeLayout layout, int pointerFileOffset)
    {
        if (pointerFileOffset < 0 || pointerFileOffset > pe.Length - sizeof(ulong))
        {
            return false;
        }
        ulong rva64 = BinaryPrimitives.ReadUInt64LittleEndian(pe[pointerFileOffset..]);
        if (rva64 == 0 || rva64 > uint.MaxValue || !layout.TryRvaToFileOffset((uint)rva64, out int offset))
        {
            return false;
        }
        int length = 0;
        while (offset + length < pe.Length && length <= 96)
        {
            byte value = pe[offset + length];
            if (value == 0)
            {
                return length is > 0 and <= 96;
            }
            bool valid = (value >= (byte)'A' && value <= (byte)'Z') ||
                (value >= (byte)'a' && value <= (byte)'z') ||
                (value >= (byte)'0' && value <= (byte)'9') ||
                value == (byte)'_';
            if (!valid)
            {
                return false;
            }
            length++;
        }
        return false;
    }

    private static bool TryAddRelative(uint baseRva, int instructionLength, int displacement, out uint result)
    {
        long value = (long)baseRva + instructionLength + displacement;
        if (value < 0 || value > uint.MaxValue)
        {
            result = 0;
            return false;
        }
        result = (uint)value;
        return true;
    }

    private readonly record struct PeSection(
        uint VirtualAddress,
        uint VirtualSize,
        uint RawAddress,
        uint RawSize,
        uint Characteristics);

    private sealed class PeLayout
    {
        private const uint SectionMemExecute = 0x20000000;
        private readonly int headerSize;
        private readonly IReadOnlyList<PeSection> sections;

        private PeLayout(int headerSize, IReadOnlyList<PeSection> sections)
        {
            this.headerSize = headerSize;
            this.sections = sections;
        }

        internal static bool TryParse(ReadOnlySpan<byte> pe, out PeLayout layout)
        {
            layout = null!;
            if (pe.Length < 0x100 || BinaryPrimitives.ReadUInt16LittleEndian(pe) != 0x5A4D)
            {
                return false;
            }
            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(pe[0x3C..]);
            if (peOffset < 0x40 || peOffset > pe.Length - 24 ||
                BinaryPrimitives.ReadUInt32LittleEndian(pe[peOffset..]) != 0x00004550)
            {
                return false;
            }
            ushort sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(pe[(peOffset + 6)..]);
            ushort optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(pe[(peOffset + 20)..]);
            int optionalOffset = peOffset + 24;
            if (sectionCount is 0 or > 96 || optionalSize < 64 || optionalOffset > pe.Length - optionalSize)
            {
                return false;
            }
            ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(pe[optionalOffset..]);
            if (magic != 0x20B || BinaryPrimitives.ReadUInt16LittleEndian(pe[(peOffset + 4)..]) != 0x8664 ||
                BinaryPrimitives.ReadUInt64LittleEndian(pe[(optionalOffset + 24)..]) != 0)
            {
                return false;
            }
            uint sizeOfHeaders = BinaryPrimitives.ReadUInt32LittleEndian(pe[(optionalOffset + 60)..]);
            if (sizeOfHeaders == 0 || sizeOfHeaders > pe.Length)
            {
                return false;
            }
            int sectionTable = optionalOffset + optionalSize;
            if (sectionTable > pe.Length - sectionCount * 40)
            {
                return false;
            }

            var sections = new List<PeSection>(sectionCount);
            for (int index = 0; index < sectionCount; index++)
            {
                int offset = sectionTable + index * 40;
                uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(pe[(offset + 8)..]);
                uint virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(pe[(offset + 12)..]);
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(pe[(offset + 16)..]);
                uint rawAddress = BinaryPrimitives.ReadUInt32LittleEndian(pe[(offset + 20)..]);
                uint characteristics = BinaryPrimitives.ReadUInt32LittleEndian(pe[(offset + 36)..]);
                if ((ulong)virtualAddress + Math.Max(rawSize, virtualSize) > uint.MaxValue ||
                    rawSize != 0 && (rawAddress > pe.Length || rawSize > pe.Length - rawAddress))
                {
                    return false;
                }
                sections.Add(new(virtualAddress, virtualSize, rawAddress, rawSize, characteristics));
            }
            layout = new(checked((int)sizeOfHeaders), sections);
            return true;
        }

        internal bool TryRvaToFileOffset(uint rva, out int offset)
        {
            if (rva < headerSize)
            {
                offset = checked((int)rva);
                return true;
            }
            foreach (PeSection section in sections)
            {
                uint mappedSize = Math.Max(section.VirtualSize, section.RawSize);
                if (rva < section.VirtualAddress || (ulong)rva >= (ulong)section.VirtualAddress + mappedSize)
                {
                    continue;
                }
                uint delta = rva - section.VirtualAddress;
                if (delta >= section.RawSize)
                {
                    break;
                }
                offset = checked((int)(section.RawAddress + delta));
                return true;
            }
            offset = 0;
            return false;
        }

        internal bool TryFileOffsetToRva(int fileOffset, out uint rva)
        {
            if (fileOffset < 0)
            {
                rva = 0;
                return false;
            }
            if (fileOffset < headerSize)
            {
                rva = checked((uint)fileOffset);
                return true;
            }
            foreach (PeSection section in sections)
            {
                if ((uint)fileOffset < section.RawAddress ||
                    (ulong)(uint)fileOffset >= (ulong)section.RawAddress + section.RawSize)
                {
                    continue;
                }
                rva = checked(section.VirtualAddress + ((uint)fileOffset - section.RawAddress));
                return true;
            }
            rva = 0;
            return false;
        }

        internal bool IsExecutableRva(uint rva)
        {
            foreach (PeSection section in sections)
            {
                uint mappedSize = Math.Max(section.VirtualSize, section.RawSize);
                if (rva >= section.VirtualAddress &&
                    (ulong)rva < (ulong)section.VirtualAddress + mappedSize)
                {
                    return (section.Characteristics & SectionMemExecute) != 0;
                }
            }
            return false;
        }
    }
}

