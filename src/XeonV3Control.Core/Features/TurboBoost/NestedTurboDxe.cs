using System.Security.Cryptography;

namespace XeonV3Control.Core;

/// <summary>Inventory and position-preserving edits within a recognized LZMA DXE volume.</summary>
internal sealed record NestedTurboDxe(UefiDriverReport Drivers, TurboBoostUnlockReport Unlock)
{
    internal bool Incomplete => Drivers.Incomplete || Unlock.Incomplete;

    internal static NestedTurboDxe Inspect(LzmaFirmwareVolume nested, CancellationToken token)
    {
        FirmwareVolume[] volumes = [nested.Volume];
        TurboBoostExecutableObserver observer = TurboBoostUnlockInspector.CreateExecutableObserver();
        UefiDriverReport drivers = UefiDriverInspector.Inspect(nested.Expanded, volumes, observer, token);
        TurboBoostUnlockReport unlock = TurboBoostUnlockInspector.Inspect(nested.Expanded,
            Convert.ToHexString(SHA256.HashData(nested.Expanded)), volumes, drivers, observer, token);
        return new(drivers, unlock);
    }

    internal readonly record struct Slot(int Start, int PadStart, UefiFfsFileLocation Pad, byte EraseByte);

    internal static bool TryFindSlot(
        LzmaFirmwareVolume nested, Guid fileGuid, Guid? anchorGuid, UefiDriverInfo? existing,
        int newLength, byte attributes, CancellationToken token, out Slot slot, out bool pendingUpdate)
    {
        slot = default;
        pendingUpdate = false;
        byte[] expanded = nested.Expanded;
        if (!UefiFfsVolumeScanner.TryReadFiles(expanded, nested.Volume, token, out var layout, out var files))
        {
            return false;
        }

        int fileIndex = -1;
        int anchorIndex = -1;
        for (int index = 0; index < files.Count; index++)
        {
            UefiFfsFileLocation file = files[index];
            if (file.State == FfsFileState.MarkedForUpdate && (file.Guid == fileGuid || file.Guid == anchorGuid))
            {
                pendingUpdate = true;
                return false;
            }
            if (file.State != FfsFileState.DataValid)
            {
                continue;
            }
            if (file.Guid == fileGuid)
            {
                if (fileIndex >= 0 || file.Type != UefiPiCode.FfsDriver || existing is null ||
                    file.Offset != existing.FileOffset || file.Size != existing.FileSize)
                {
                    return false;
                }
                fileIndex = index;
            }
            if (file.Guid == anchorGuid)
            {
                if (anchorIndex >= 0 || file.Type != UefiPiCode.FfsDriver)
                {
                    return false;
                }
                anchorIndex = index;
            }
        }
        if ((existing is not null) != (fileIndex >= 0) ||
            anchorGuid is not null && (anchorIndex < 0 || fileIndex >= 0 && fileIndex != anchorIndex + 1))
        {
            return false;
        }

        // After insertion our files sit immediately before the remainder of the PAD.
        // The PAD header retains its GUID and state, allowing exact restoration on removal.
        int requiredPadIndex = fileIndex >= 0 ? fileIndex + 1 : anchorIndex >= 0 ? anchorIndex + 1 : -1;
        for (int index = 0; index < files.Count; index++)
        {
            if (requiredPadIndex >= 0 && index != requiredPadIndex)
            {
                continue;
            }
            UefiFfsFileLocation pad = files[index];
            int start = fileIndex < 0 ? pad.Offset : files[fileIndex].Offset;
            if (pad.Type != UefiPiCode.FfsPad || pad.State != FfsFileState.DataValid ||
                pad.Attributes != 0 || pad.HeaderSize != AmiSecureBootSpecification.FfsFileHeaderBytes ||
                pad.Offset + pad.Size - start > AmiSecureBootSpecification.MaximumNormalFfsFileBytes ||
                start > pad.Offset + pad.Size - newLength ||
                expanded.AsSpan(pad.Offset + pad.HeaderSize, pad.NextOffset - pad.Offset - pad.HeaderSize)
                    .IndexOfAnyExcept(layout.EraseByte) >= 0)
            {
                continue;
            }
            int padStart = UefiFfsVolumeScanner.Align(layout.Start, start + newLength,
                AmiSecureBootSpecification.FfsAlignmentBytes);
            if (padStart > pad.Offset + pad.Size - pad.HeaderSize ||
                newLength != 0 && (start - layout.Start + pad.HeaderSize) %
                    AmiSecureBootSpecification.RequiredDataAlignment(attributes) != 0)
            {
                continue;
            }
            if (fileIndex >= 0)
            {
                int previousEnd = start + files[fileIndex].Size;
                if (expanded.AsSpan(previousEnd, pad.Offset - previousEnd).IndexOfAnyExcept(layout.EraseByte) >= 0)
                {
                    return false;
                }
            }
            // Ambiguous free space is not a firmware placement contract.
            if (slot != default)
            {
                return false;
            }
            slot = new(start, padStart, pad, layout.EraseByte);
        }
        return slot != default;
    }

    internal static byte[] Rewrite(
        ReadOnlySpan<byte> source, LzmaFirmwareVolume nested, Slot slot, ReadOnlySpan<byte> candidate,
        CancellationToken token)
    {
        byte[] expanded = nested.Expanded.ToArray();
        expanded.AsSpan(slot.Start, slot.Pad.NextOffset - slot.Start).Fill(slot.EraseByte);
        candidate.CopyTo(expanded.AsSpan(slot.Start));

        int size = slot.Pad.Offset + slot.Pad.Size - slot.PadStart;
        Span<byte> pad = expanded.AsSpan(slot.PadStart, size);
        nested.Expanded.AsSpan(slot.Pad.Offset, slot.Pad.HeaderSize).CopyTo(pad);
        int sizeOffset = AmiSecureBootSpecification.FfsSizeOffset;
        pad[sizeOffset] = (byte)size;
        pad[sizeOffset + 1] = (byte)(size >> 8);
        pad[sizeOffset + 2] = (byte)(size >> 16);
        if (!UefiFfsChecksum.TryRecalculate(pad, slot.Pad.HeaderSize))
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }
        byte[] output = source.ToArray();
        nested.Rewrite(source, output, expanded, token);
        return output;
    }
}
