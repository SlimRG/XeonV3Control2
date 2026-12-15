using System.Security.Cryptography;

namespace XeonV3Control.Core;

internal static class TpmDebugDriverReason
{
    public const string None = "TpmDebugNone";
    public const string AlreadyInstalled = "TpmDebugAlreadyInstalled";
    public const string NotInstalled = "TpmDebugNotInstalled";
    public const string Duplicate = "TpmDebugDuplicate";
    public const string Incomplete = "TpmDebugIncomplete";
    public const string NoSpace = "TpmDebugNoSpace";
    public const string SourceChanged = "TpmDebugSourceChanged";
    public const string OutputInvalid = "TpmDebugOutputInvalid";
}

public enum TpmRouteFixPackageStatus
{
    NotInstalled,
    Current,
    IncompleteOrForeign
}

/// <summary>Exact component-level state of the TPM UEFI route-fix package in the analyzed bytes.</summary>
public sealed record TpmRouteFixPackageReport(
    TpmRouteFixPackageStatus Status,
    int DxeCopies,
    bool DxeCurrent,
    int PeiObserverCopies,
    bool PeiLayoutCompatible,
    bool PeiInstalled,
    bool PeiCurrent,
    bool PeiAprioriHooked,
    int GetsecCopies,
    bool GetsecCurrent,
    bool IsCurrentInstallation)
{
    public bool AnyComponentPresent =>
        DxeCopies != 0 || PeiObserverCopies != 0 || PeiAprioriHooked || GetsecCopies != 0;

    public static TpmRouteFixPackageReport Empty { get; } = new(
        TpmRouteFixPackageStatus.NotInstalled, 0, false, 0, false, false, false, false, 0, false, false);
}

/// <summary>Audits legacy TPM route-fix components in images before flashing or applying other edits.</summary>
public static class TpmRouteFixPackageInspector
{
    private const string ResourceFolder = "Firmware.TpmDebug";
    private const string ResourceFile = "XeonV3TpmDebug.ffs";
    private const byte PeimFfsType = 0x06;

    private readonly record struct PackageFfsMatch(
        long VolumeOffset,
        int FileOffset,
        int FileSize,
        byte EraseByte);

    public static bool IsCurrentInstallation(ReadOnlySpan<byte> source, BiosImage image) =>
        InspectInstallation(source, image).IsCurrentInstallation;

    public static TpmRouteFixPackageReport InspectInstallation(
        ReadOnlySpan<byte> source,
        BiosImage image,
        CancellationToken token = default)
    {
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        token.ThrowIfCancellationRequested();

        PackageFfsMatch[] dxeMatches = FindPackageFfsMatches(
            source, image, TpmFirmwareInspector.LegacyDiagnosticFileGuid, UefiPiCode.FfsDriver, token);
        bool dxeCurrent = false;
        long? dxeVolumeOffset = null;
        if (dxeMatches.Length == 1)
        {
            PackageFfsMatch match = dxeMatches[0];
            dxeVolumeOffset = match.VolumeOffset;
            byte[] current = AdaptPhysicalState(EmbeddedTemplate(), match.EraseByte);
            dxeCurrent = match.FileSize == current.Length &&
                match.FileOffset <= source.Length - match.FileSize &&
                source.Slice(match.FileOffset, match.FileSize).SequenceEqual(current);
        }

        PackageFfsMatch[] peiObserverMatches = FindPackageFfsMatches(
            source, image, TpmPeiDiagnosticPackage.ObserverFileGuid, PeimFfsType, token);
        int peiObserverCopies = peiObserverMatches.Length;
        bool peiAprioriHooked = TpmPeiDiagnosticPackage.HasObserverAprioriHook(source);
        TpmPeiDiagnosticPackage.State pei = TpmPeiDiagnosticPackage.Inspect(source, image, token);

        PackageFfsMatch[] getsecMatches = FindPackageFfsMatches(
            source, image, TpmTxtGetsecProbePackage.ProbeFileGuid, UefiPiCode.FfsDriver, token);
        bool getsecCurrent = false;
        if (getsecMatches.Length == 1 && dxeVolumeOffset is long ownerVolume)
        {
            PackageFfsMatch match = getsecMatches[0];
            byte[] current = TpmTxtGetsecProbePackage.CurrentTemplateForEraseByte(match.EraseByte);
            getsecCurrent = match.VolumeOffset == ownerVolume &&
                match.FileSize == current.Length &&
                match.FileOffset <= source.Length - match.FileSize &&
                source.Slice(match.FileOffset, match.FileSize).SequenceEqual(current);
        }

        bool peiStateSafe = pei.Compatible
            ? peiObserverCopies == 1 && pei.Installed && pei.Current && peiAprioriHooked
            : peiObserverCopies == 0 && !peiAprioriHooked;
        bool currentInstallation = dxeMatches.Length == 1 && dxeCurrent &&
            getsecMatches.Length == 1 && getsecCurrent && peiStateSafe;
        bool anyComponent = dxeMatches.Length != 0 || peiObserverCopies != 0 ||
            peiAprioriHooked || getsecMatches.Length != 0;
        TpmRouteFixPackageStatus status = !anyComponent
            ? TpmRouteFixPackageStatus.NotInstalled
            : currentInstallation
                ? TpmRouteFixPackageStatus.Current
                : TpmRouteFixPackageStatus.IncompleteOrForeign;

        return new(
            status,
            dxeMatches.Length,
            dxeCurrent,
            peiObserverCopies,
            pei.Compatible,
            pei.Installed,
            pei.Current,
            peiAprioriHooked,
            getsecMatches.Length,
            getsecCurrent,
            currentInstallation);
    }

    /// <summary>
    /// Locate package FFS files from the actual firmware bytes instead of relying only on the
    /// sequential DXE scanner.  An erased owner slot terminates normal PI tail enumeration; a
    /// stranded companion located after that gap must still be detected and block re-install/flash.
    /// </summary>
    private static PackageFfsMatch[] FindPackageFfsMatches(
        ReadOnlySpan<byte> source,
        BiosImage image,
        Guid fileGuid,
        byte fileType,
        CancellationToken token)
    {
        Span<byte> guidBytes = stackalloc byte[AmiSecureBootSpecification.FfsNameBytes];
        if (!fileGuid.TryWriteBytes(guidBytes))
        {
            return [];
        }

        var matches = new List<PackageFfsMatch>();
        var seenOffsets = new HashSet<int>();

        // Scan smaller/nested volumes first so an overlapping parent FV cannot attribute the
        // same physical FFS twice or change its owning volume.
        foreach (FirmwareVolume volume in image.Volumes
                     .OrderBy(volume => volume.Length)
                     .ThenBy(volume => volume.Offset))
        {
            token.ThrowIfCancellationRequested();
            if (!UefiFfsVolumeScanner.TryGetLayout(source, volume, out UefiFfsVolumeLayout layout))
            {
                continue;
            }

            int cursor = layout.FirstFileOffset;
            while (cursor <= layout.End - AmiSecureBootSpecification.FfsNameBytes)
            {
                token.ThrowIfCancellationRequested();
                int relative = source.Slice(cursor, layout.End - cursor).IndexOf(guidBytes);
                if (relative < 0)
                {
                    break;
                }

                int offset = checked(cursor + relative);
                cursor = checked(offset + 1);
                if (((offset - layout.Start) & (AmiSecureBootSpecification.FfsAlignmentBytes - 1)) != 0 ||
                    seenOffsets.Contains(offset) ||
                    !UefiFfsFileParser.TryRead(source, offset, layout.End, layout.EraseByte, out FfsFileHeaderInfo header) ||
                    header.Guid != fileGuid || header.Type != fileType || header.State != FfsFileState.DataValid)
                {
                    continue;
                }

                seenOffsets.Add(offset);
                matches.Add(new(volume.Offset, offset, header.Size, layout.EraseByte));
            }
        }

        return matches.OrderBy(match => match.FileOffset).ToArray();
    }

    internal static byte[] EmbeddedTemplate()
    {
        string resourceName = EmbeddedResourceNames.File(ResourceFolder, ResourceFile);
        using Stream stream = typeof(TpmRouteFixPackageInspector).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    internal static byte[] AdaptPhysicalState(ReadOnlySpan<byte> template, byte eraseByte)
    {
        byte[] candidate = template.ToArray();
        byte logical = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        candidate[AmiSecureBootSpecification.FfsStateOffset] = eraseByte == byte.MaxValue
            ? unchecked((byte)~logical)
            : logical;
        if (!UefiFfsChecksum.TryRecalculate(candidate, AmiSecureBootSpecification.FfsFileHeaderBytes) ||
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, eraseByte, out FfsFileHeaderInfo header) ||
            header.Guid != TpmFirmwareInspector.LegacyDiagnosticFileGuid || header.Type != UefiPiCode.FfsDriver ||
            header.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(TpmDebugDriverReason.OutputInvalid);
        }
        return candidate;
    }
}
