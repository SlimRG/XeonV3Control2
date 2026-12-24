using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum TpmBiosRepairEngineProfile
{
    X10Sps31323,
    HuananzhiF8dMe91401000
}

public sealed record TpmBiosRepairEngineDonor(
    TpmBiosRepairEngineProfile Profile,
    string Name,
    IntelEngineFirmwareFamily Family,
    string Version,
    int Offset,
    int Length,
    string Sha256,
    ReadOnlyMemory<byte> Payload,
    string? SourceImageSha256 = null,
    string? SourceImagePath = null);

/// <summary>
/// Resolves the two bounded Engine donor profiles supported by TPM BIOS Repair.
/// The X10 SPS donor is embedded. The ME 9.1 profile deliberately requires the
/// exact previously analysed Huananzhi F8D Plus configured full image; a generic
/// Intel 5MB RGN from a firmware repository is not a board-configured SPI payload.
/// </summary>
public static class TpmBiosRepairEngineProfiles
{
    public const string F8dMe9ConfiguredSourceSha256 =
        "EBF1D04E62BC95F697332D9C920177DDA7DCD49DBE90B4AEEF31D01A3AA836C5";
    public const string F8dMe9Version = "9.1.40.1000";
    public const int F8dEngineOffset = 0x1000;
    public const int F8dEngineLength = 0x7FF000;

    // The repository-pack reference named 9.1.40.1000_5MB_PRD_RGN.bin is 0x8D2000 bytes.
    // It is intentionally not accepted as a flash donor because F8D FREG2 is 0x7FF000.
    public const int IntelMe91401000FiveMbRgnLength = 0x8D2000;

    private static readonly Lazy<TpmBiosRepairEngineDonor> X10 =
        new(CreateX10, LazyThreadSafetyMode.ExecutionAndPublication);

    public static TpmBiosRepairEngineDonor GetX10() => X10.Value;

    public static async Task<TpmBiosRepairEngineDonor> LoadConfiguredMe9FullImageAsync(
        string path,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        token.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(path);
        byte[] imageBytes;
        try
        {
            imageBytes = await FirmwareMutationFileIo.ReadImageAsync(fullPath, token).ConfigureAwait(false);
        }
        catch (InvalidDataException error) when (error.Message == FirmwareValidationError.ImageSize)
        {
            throw new InvalidDataException(TpmBiosRepairReason.Me9DonorImageMismatch, error);
        }
        token.ThrowIfCancellationRequested();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(imageBytes)),
                F8dMe9ConfiguredSourceSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.Me9DonorImageMismatch);
        }

        BiosImage image = BiosImageLoader.Analyze(imageBytes, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        FirmwareImageIdentity identity = image.FirmwareIdentity;
        if ((!string.IsNullOrWhiteSpace(identity.BoardManufacturer) &&
                !string.Equals(identity.BoardManufacturer, "Huananzhi", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(identity.BoardName) &&
                !string.Equals(identity.BoardName, "X99-F8D Plus", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(identity.BiosVersion) &&
                !identity.BiosVersion.StartsWith("X9F8P", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(TpmBiosRepairReason.Me9DonorImageMismatch);
        }

        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is null || engine.Offset != F8dEngineOffset || engine.Length != F8dEngineLength ||
            engine.Offset > imageBytes.Length - engine.Length)
        {
            throw new InvalidDataException(TpmBiosRepairReason.EngineRegionGeometry);
        }
        if (image.IntelEngineFirmware.Family != IntelEngineFirmwareFamily.ManagementEngine ||
            !string.Equals(image.IntelEngineFirmware.Version, F8dMe9Version, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.Me9DonorImageMismatch);
        }

        byte[] payload = imageBytes.AsSpan(checked((int)engine.Offset), checked((int)engine.Length)).ToArray();
        string engineSha = Convert.ToHexString(SHA256.HashData(payload));
        if (string.IsNullOrWhiteSpace(image.IntelEngineFirmware.RegionSha256) ||
            !string.Equals(engineSha, image.IntelEngineFirmware.RegionSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.Me9DonorImageMismatch);
        }

        return new(
            TpmBiosRepairEngineProfile.HuananzhiF8dMe91401000,
            "Huananzhi X99-F8D Plus configured ME 9.1.40.1000",
            IntelEngineFirmwareFamily.ManagementEngine,
            F8dMe9Version,
            F8dEngineOffset,
            F8dEngineLength,
            engineSha,
            payload,
            F8dMe9ConfiguredSourceSha256,
            fullPath);
    }

    internal static void EnsureMatchesPlan(TpmBiosRepairEngineDonor donor, TpmBiosRepairPlan plan)
    {
        ArgumentNullException.ThrowIfNull(donor);
        ArgumentNullException.ThrowIfNull(plan);
        if (donor.Profile != plan.EngineProfile || donor.Family != plan.DonorEngineFamily ||
            donor.Length != F8dEngineLength || donor.Payload.Length != donor.Length ||
            !string.Equals(donor.Version, plan.DonorEngineVersion, StringComparison.Ordinal) ||
            !string.Equals(donor.Sha256, plan.DonorEngineSha256, StringComparison.Ordinal) ||
            !string.Equals(donor.Name, plan.DonorName, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        }
        VerifyPayload(donor);
    }

    internal static bool IsExactDonor(ReadOnlySpan<byte> bytes, TpmBiosRepairEngineDonor donor)
    {
        if (bytes.Length != donor.Length)
        {
            return false;
        }
        return string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), donor.Sha256, StringComparison.Ordinal);
    }

    internal static void VerifyPayload(TpmBiosRepairEngineDonor donor)
    {
        if (donor.Offset != F8dEngineOffset || donor.Length != F8dEngineLength ||
            donor.Payload.Length != donor.Length || string.IsNullOrWhiteSpace(donor.Sha256) ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(donor.Payload.Span)), donor.Sha256,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        }
    }

    private static TpmBiosRepairEngineDonor CreateX10()
    {
        byte[] payload = TpmBiosRepairPlanner.LoadEngineDonor();
        return new(
            TpmBiosRepairEngineProfile.X10Sps31323,
            "Huananzhi X10X99-16D",
            IntelEngineFirmwareFamily.ServerPlatformServices,
            "3.1.3.23",
            F8dEngineOffset,
            F8dEngineLength,
            Convert.ToHexString(SHA256.HashData(payload)),
            payload,
            "B7549EEBC6E057F601DF7DD51BA04AA912C9FB942C0F7EB48C5AAF1B469B341C");
    }
}
