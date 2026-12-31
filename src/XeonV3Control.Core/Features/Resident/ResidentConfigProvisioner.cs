namespace XeonV3Control.Core;

public sealed record ResidentVariableWrite(string Name, string Guid, byte[] Data, uint Attributes);

public sealed record ResidentProvisionedVolume(
    string RootPath,
    ConfigVolumeIdentity Identity,
    byte[] ConfigBytes,
    string ConfigSha256,
    byte[] ArmPayload);

/// <summary>High-level preparation and authorization steps shared by the UI wizard and tests.</summary>
public static class ResidentConfigProvisioner
{
    public static ResidentProvisionedVolume PrepareVolume(string rootPath, ResidentConfigPayload? payload = null)
    {
        (byte[] config, string digest) = ResidentSystemService.WriteConfiguration(rootPath, payload);
        ConfigVolumeIdentity identity = ResidentSystemService.GetVolumeIdentity(rootPath);
        byte[] arm = ResidentConfigCodec.BuildArmPayload(identity.Bytes, Convert.FromHexString(digest));
        return new(Path.GetFullPath(rootPath), identity, config, digest, arm);
    }

    public static IReadOnlyList<ResidentVariableWrite> BuildAuthorizationWrites(ResidentProvisionedVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        string braced = "{" + ResidentConfigConstants.VariableVendorGuid.ToUpperInvariant() + "}";
        return
        [
            new(ResidentConfigConstants.ArmVariable, braced, volume.ArmPayload, ResidentConfigConstants.VariableAttributes),
            new(ResidentConfigConstants.FailVariable, braced, "0"u8.ToArray(), ResidentConfigConstants.VariableAttributes)
        ];
    }

    public static ResidentConfigStatusReport? ReadStatus(Func<string, string, byte[]?> readVariable)
    {
        ArgumentNullException.ThrowIfNull(readVariable);
        byte[]? bytes = readVariable(ResidentConfigConstants.StatusVariable,
            "{" + ResidentConfigConstants.VariableVendorGuid.ToUpperInvariant() + "}");
        return bytes is not null && ResidentConfigCodec.TryParseStatus(bytes, out ResidentConfigStatusReport report)
            ? report : null;
    }

    public static string? ReadFailureCounter(Func<string, string, byte[]?> readVariable)
    {
        byte[]? bytes = readVariable(ResidentConfigConstants.FailVariable,
            "{" + ResidentConfigConstants.VariableVendorGuid.ToUpperInvariant() + "}");
        return bytes is null ? null : System.Text.Encoding.ASCII.GetString(bytes);
    }
}
