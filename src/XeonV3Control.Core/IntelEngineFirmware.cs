using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum IntelEngineFirmwareFamily
{
    Unknown,
    ManagementEngine,
    ServerPlatformServices
}

public sealed record IntelEngineManifest(
    long Offset,
    ushort Major,
    ushort Minor,
    ushort Hotfix,
    ushort Build)
{
    public string Version => $"{Major}.{Minor}.{Hotfix}.{Build}";
}

public sealed record IntelEngineFirmwareReport(
    bool RegionPresent,
    long RegionOffset,
    long RegionLength,
    string? RegionSha256,
    IntelEngineFirmwareFamily Family,
    string? Version,
    IReadOnlyList<IntelEngineManifest> Manifests,
    IReadOnlyList<string> Evidence)
{
    public static IntelEngineFirmwareReport Empty { get; } = new(
        false, 0, 0, null, IntelEngineFirmwareFamily.Unknown, null, [], []);
}

/// <summary>
/// Read-only Intel Engine region fingerprinting. This intentionally does not attempt to
/// reconfigure, clean, patch, or otherwise mutate ME/SPS firmware.
/// </summary>
public static class IntelEngineFirmwareInspector
{
    private const int ManifestTagOffset = 0x1C;
    private const int ManifestVendorIdOffset = 0x10;
    private const int ManifestVersionOffset = 0x24;
    private const int ManifestMinimumBytes = 0x2C;
    private const uint IntelVendorId = 0x8086;

    private static ReadOnlySpan<byte> ManifestTag => "$MN2"u8;

    public static IntelEngineFirmwareReport Inspect(
        ReadOnlySpan<byte> image,
        IReadOnlyList<FlashRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);

        int imageLength = image.Length;
        FlashRegion? region = regions.FirstOrDefault(item =>
            item.Kind == FlashRegionKind.ME &&
            item.WithinImage &&
            item.Offset >= 0 &&
            item.Length > 0 &&
            item.Offset <= imageLength - item.Length);
        if (region is null || region.Length > int.MaxValue)
        {
            return IntelEngineFirmwareReport.Empty;
        }

        int regionOffset = checked((int)region.Offset);
        int regionLength = checked((int)region.Length);
        return InspectRegion(image.Slice(regionOffset, regionLength), region.Offset);
    }

    public static IntelEngineFirmwareReport InspectRegion(
        ReadOnlySpan<byte> engine,
        long regionOffset)
    {
        if (regionOffset < 0 || engine.IsEmpty || regionOffset > long.MaxValue - engine.Length ||
            IsErasedPlaceholder(engine))
        {
            return IntelEngineFirmwareReport.Empty;
        }

        string regionHash = Convert.ToHexString(SHA256.HashData(engine));

        var manifests = new List<IntelEngineManifest>();
        int searchOffset = 0;
        while (searchOffset <= engine.Length - ManifestTag.Length)
        {
            int relativeTag = engine[searchOffset..].IndexOf(ManifestTag);
            if (relativeTag < 0)
            {
                break;
            }

            int tagOffset = searchOffset + relativeTag;
            int manifestOffset = tagOffset - ManifestTagOffset;
            if (manifestOffset >= 0 && manifestOffset <= engine.Length - ManifestMinimumBytes &&
                BinaryPrimitives.ReadUInt32LittleEndian(engine.Slice(
                    manifestOffset + ManifestVendorIdOffset, sizeof(uint))) == IntelVendorId)
            {
                ushort major = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset, sizeof(ushort)));
                ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset + 2, sizeof(ushort)));
                ushort hotfix = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset + 4, sizeof(ushort)));
                ushort build = BinaryPrimitives.ReadUInt16LittleEndian(
                    engine.Slice(manifestOffset + ManifestVersionOffset + 6, sizeof(ushort)));

                if (major is > 0 and < 100 && minor < 1000 && hotfix < 1000)
                {
                    manifests.Add(new IntelEngineManifest(
                        regionOffset + manifestOffset,
                        major,
                        minor,
                        hotfix,
                        build));
                }
            }

            searchOffset = tagOffset + ManifestTag.Length;
        }

        var evidence = new List<string>();
        AddAsciiEvidence(engine, "SPS FW Health", evidence);
        AddAsciiEvidence(engine, "NM Health", evidence);
        AddAsciiEvidence(engine, "NM Exception", evidence);

        string[] versions = manifests
            .Select(item => item.Version)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? version = versions.Length == 1 ? versions[0] : null;

        IntelEngineFirmwareFamily family = evidence.Any(item =>
                item.StartsWith("SPS ", StringComparison.Ordinal) ||
                item.StartsWith("NM ", StringComparison.Ordinal))
            ? IntelEngineFirmwareFamily.ServerPlatformServices
            : manifests.Any(item => item.Major == 9)
                ? IntelEngineFirmwareFamily.ManagementEngine
                : IntelEngineFirmwareFamily.Unknown;

        return new IntelEngineFirmwareReport(
            true,
            regionOffset,
            engine.Length,
            regionHash,
            family,
            version,
            manifests,
            evidence);
    }


    private static bool IsErasedPlaceholder(ReadOnlySpan<byte> engine)
    {
        byte value = engine[0];
        if (value is not (0x00 or 0xFF))
        {
            return false;
        }
        for (int index = 1; index < engine.Length; index++)
        {
            if (engine[index] != value)
            {
                return false;
            }
        }
        return true;
    }

    private static void AddAsciiEvidence(
        ReadOnlySpan<byte> source,
        string marker,
        List<string> evidence)
    {
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(marker);
        if (source.IndexOf(bytes) >= 0)
        {
            evidence.Add(marker);
        }
    }
}
