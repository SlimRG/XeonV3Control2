namespace XeonV3Control.Core;

/// <summary>An Engine update package embedded in the application.</summary>
public sealed record EngineUpdatePackage(string Family, string Version, string OprResource, string RecResource);

/// <summary>An ME 9.x update package made of the donor code partitions.</summary>
public sealed record MeUpdatePackage(string Family, string Version, string FtprResource,
    string NftpResource, string MdmvResource);

/// <summary>The update packages that apply to one Engine family.</summary>
public sealed record EngineUpdateChoices(IReadOnlyList<EngineUpdatePackage> Sps,
    IReadOnlyList<MeUpdatePackage> Me);

/// <summary>
/// Firmware images shipped with the application for Engine updates. Only Intel
/// code partitions are embedded: the board configuration partitions (MFS, MFSB,
/// SCA, ASAP for SPS; MFS, NV*, GLUT, EFFS, FCRS for ME) always stay with the board.
/// </summary>
public static class EngineUpdateLibrary
{
    public static IReadOnlyList<EngineUpdatePackage> SpsPackages { get; } = Array.AsReadOnly<EngineUpdatePackage>(
    [
        new("SPS", "3.1.3.121",
            "XeonV3Control.Core.Firmware.Engine.SPS.03.01.03.121_GR_PRD_OPR.bin",
            "XeonV3Control.Core.Firmware.Engine.SPS.03.01.03.121_GR_PRD_REC.bin")
    ]);

    public static IReadOnlyList<MeUpdatePackage> MePackages { get; } = Array.AsReadOnly<MeUpdatePackage>(
    [
        new("ME", "9.1.40.1000",
            "XeonV3Control.Core.Firmware.Engine.ME.9.1.40.1000_FTPR.bin",
            "XeonV3Control.Core.Firmware.Engine.ME.9.1.40.1000_NFTP.bin",
            "XeonV3Control.Core.Firmware.Engine.ME.9.1.40.1000_MDMV.bin")
    ]);

    /// <summary>Branches never share update images: ME and SPS have different partition layouts.</summary>
    public static EngineUpdateChoices PackagesFor(IntelEngineFirmwareFamily family) => family switch
    {
        IntelEngineFirmwareFamily.ServerPlatformServices => new(SpsPackages, []),
        IntelEngineFirmwareFamily.ManagementEngine => new([], MePackages),
        _ => new([], [])
    };

    public static byte[] Load(string resourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        using Stream stream = typeof(EngineUpdateLibrary).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded Engine image {resourceName}.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>Builds a verified SPS region from the current one and an embedded package.</summary>
    public static byte[] BuildSpsUpdate(ReadOnlySpan<byte> current, EngineUpdatePackage package,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Family != "SPS")
        {
            throw new ArgumentException("The package is not an SPS update.", nameof(package));
        }
        return SpsUpdateBuilder.Build(current, Load(package.OprResource), Load(package.RecResource), token);
    }

    /// <summary>Builds a verified ME region from the current one and an embedded package.</summary>
    public static byte[] BuildMeUpdate(ReadOnlySpan<byte> current, MeUpdatePackage package,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Family != "ME")
        {
            throw new ArgumentException("The package is not an ME update.", nameof(package));
        }
        var code = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
        {
            ["FTPR"] = Load(package.FtprResource),
            ["NFTP"] = Load(package.NftpResource),
            ["MDMV"] = Load(package.MdmvResource)
        };
        return MeUpdateBuilder.Build(current, code, token);
    }
}
