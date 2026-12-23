namespace XeonV3Control.Core;

/// <summary>An Engine update package embedded in the application.</summary>
public sealed record EngineUpdatePackage(string Family, string Version, string OprResource, string RecResource);

/// <summary>
/// Firmware images shipped with the application for Engine updates. Only Intel
/// code partitions are embedded: the board configuration partitions (MFS, MFSB,
/// SCA, ASAP for SPS) always stay with the board.
/// </summary>
public static class EngineUpdateLibrary
{
    public static IReadOnlyList<EngineUpdatePackage> SpsPackages { get; } = Array.AsReadOnly<EngineUpdatePackage>(
    [
        new("SPS", "3.1.3.121",
            "XeonV3Control.Core.Firmware.Engine.SPS.03.01.03.121_GR_PRD_OPR.bin",
            "XeonV3Control.Core.Firmware.Engine.SPS.03.01.03.121_GR_PRD_REC.bin")
    ]);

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
}
