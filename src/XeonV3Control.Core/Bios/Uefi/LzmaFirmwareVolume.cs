using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace XeonV3Control.Core;

/// <summary>A single PI firmware volume in an editable LZMA-guided FV image file.</summary>
internal sealed class LzmaFirmwareVolume
{
    // FV image file containing the DXE volume in Dell Precision A34 images.
    private static readonly Guid DxeVolumeFile = new("9e21fd93-9c72-4c15-8c4b-e77f1db2d792");

    private readonly UefiFfsFileLocation container;
    private readonly UefiFfsVolumeLayout outerLayout;

    private LzmaFirmwareVolume(
        UefiFfsFileLocation container, UefiFfsVolumeLayout outerLayout, byte[] expanded, FirmwareVolume volume)
    {
        this.container = container;
        this.outerLayout = outerLayout;
        Expanded = expanded;
        Volume = volume;
    }

    internal byte[] Expanded { get; }
    internal FirmwareVolume Volume { get; }
    internal UefiFfsFileLocation Container => container;

    internal static bool TryOpen(
        ReadOnlySpan<byte> source, BiosImage image, CancellationToken token,
        [NotNullWhen(true)] out LzmaFirmwareVolume? nested)
    {
        nested = null;
        if (!AmiLzmaFfsEditor.TryLocateUniqueFile(source, image, DxeVolumeFile, token, out var located) ||
            located.File.Type != UefiPiCode.FfsFirmwareVolumeImage ||
            located.File.HeaderSize != AmiSecureBootSpecification.FfsFileHeaderBytes ||
            !located.Volume.HeaderChecksumValid ||
            !UefiFfsVolumeScanner.TryGetLayout(source, located.Volume, out var layout) ||
            source[located.File.NextOffset..layout.End].IndexOfAnyExcept(layout.EraseByte) >= 0)
        {
            return false;
        }

        var ffs = source.Slice(located.File.Offset, located.File.Size);
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(
                ffs, token, out byte[] expanded, out int guidedOffset, out int guidedSize, out int dataOffset) ||
            guidedOffset + guidedSize != ffs.Length || dataOffset != AmiSecureBootSpecification.GuidedSectionHeaderBytes ||
            BinaryPrimitives.ReadUInt16LittleEndian(
                ffs[(guidedOffset + dataOffset - UefiPiCode.GuidedAttributesBytes)..]) != UefiPiCode.GuidedProcessingRequired ||
            !AmiLzmaFfsEditor.TryReadSections(expanded, out var sections, token))
        {
            return false;
        }

        FirmwareVolume? volume = null;
        foreach (var section in sections)
        {
            if (section.Type != UefiPiCode.SectionFirmwareVolumeImage)
            {
                continue;
            }
            if (volume is not null)
            {
                return false;
            }
            int start = section.Offset + section.HeaderSize;
            int length = section.Size - section.HeaderSize;
            volume = BiosImageLoader.ReadFirmwareVolumeHeader(expanded.AsSpan(start, length), start, out _, out _);
            if (volume is not { HeaderChecksumValid: true } || volume.Length != length ||
                !UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(expanded, volume, token, out _, out _))
            {
                return false;
            }
        }
        if (volume is null)
        {
            return false;
        }

        nested = new(located.File, layout, expanded, volume);
        return true;
    }

    internal void Rewrite(ReadOnlySpan<byte> source, Span<byte> output, byte[] expanded, CancellationToken token)
    {
        if (expanded.Length != Expanded.Length || !ValidateExpandedVolume(expanded, token))
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }
        byte[] replacement = AmiLzmaFfsEditor.RepackFinalGuidedSection(
            source.Slice(container.Offset, container.Size), expanded, token);
        if (replacement.Length > outerLayout.End - container.Offset ||
            UefiFfsVolumeScanner.Align(outerLayout.Start, container.Offset + replacement.Length,
                AmiSecureBootSpecification.FfsAlignmentBytes) > outerLayout.End ||
            !UefiFfsFileParser.TryRead(replacement, 0, replacement.Length, outerLayout.EraseByte, out var header) ||
            header.Size != replacement.Length || header.Guid != container.Guid || header.Type != container.Type ||
            header.Attributes != container.Attributes || header.State != FfsFileState.DataValid ||
            !AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(replacement, token, out byte[] verified, out _, out _, out _) ||
            !verified.AsSpan().SequenceEqual(expanded))
        {
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        }

        output[container.Offset..container.NextOffset].Fill(outerLayout.EraseByte);
        replacement.CopyTo(output[container.Offset..]);
    }

    private bool ValidateExpandedVolume(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (Volume.Offset < 0 || Volume.Length <= 0 ||
            Volume.Offset > int.MaxValue || Volume.Length > int.MaxValue)
        {
            return false;
        }
        int offset = (int)Volume.Offset;
        int length = (int)Volume.Length;
        if (offset > data.Length || length > data.Length - offset)
        {
            return false;
        }
        if (!AmiLzmaFfsEditor.TryReadSections(data, out var sections, token))
        {
            return false;
        }
        bool foundImageSection = false;
        foreach (var section in sections)
        {
            if (section.Type != UefiPiCode.SectionFirmwareVolumeImage)
            {
                continue;
            }
            if (foundImageSection ||
                section.Offset + section.HeaderSize != offset ||
                section.Size - section.HeaderSize != length)
            {
                return false;
            }
            foundImageSection = true;
        }
        if (!foundImageSection)
        {
            return false;
        }
        FirmwareVolume? current = BiosImageLoader.ReadFirmwareVolumeHeader(
            data.Slice(offset, length),
            offset,
            out bool invalidHeader,
            out bool badChecksum);
        return !invalidHeader && !badChecksum &&
            current is { HeaderChecksumValid: true } &&
            current.Offset == Volume.Offset &&
            current.Length == Volume.Length &&
            current.FileSystem == Volume.FileSystem &&
            UefiFfsVolumeScanner.TryReadFiles(data, current, token, out _, out _);
    }
}
