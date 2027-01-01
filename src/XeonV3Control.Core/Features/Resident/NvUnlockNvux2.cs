using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace XeonV3Control.Core;

public sealed record NvUnlockProvisionedVolume(
    string RootPath,
    ConfigVolumeIdentity Identity,
    byte[] Fingerprint,
    byte[] ArmPayload,
    IReadOnlyList<string> AssetFiles);

/// <summary>
/// NVUX2 authorization and configuration-volume contract of the real nv-uefi-unlocker DXE driver
/// (branch dxe-driver-ffs, dxe_policy.rs). Supersedes the earlier Xv3CfgArm agent for the shipped driver.
/// </summary>
public static class NvUnlockNvux2
{
    public const string VendorGuid = "2e7f7609-a04c-4593-b88a-651a03812f2a";
    public const string ArmVariable = "NvUnlockDxeArm";
    public const string FailVariable = "NvUnlockDxeFail";
    public const string LatchVariable = "NvUnlockDxeRan";
    public const string ExitVariable = "NvUnlockDxeExit";
    public const string ArmMarker = "tx-dxe-arm.txt";
    public const string NoConfirmMarker = "tx-dxe-noconfirm.txt";
    public const string ManifestFile = "dxe-manifest.txt";
    public const uint VariableAttributes = 0x7;
    public const int ArmPayloadLength = 53;
    public const int AttemptLimit = 2;
    private static readonly byte[] Magic = "NVUX2"u8.ToArray();
    private static readonly byte[] PolicyDomain = Encoding.ASCII.GetBytes("NvUnlockDxe policy v2\0");

    /// <summary>Exact order of loader/src/dxe_policy.rs CONFIG_PATHS including MANIFEST at the end.</summary>
    public static IReadOnlyList<string> ConfigPaths { get; } =
    [
        @"\tx-dxe-arm.txt",
        @"\tx-dxe-noconfirm.txt",
        @"\tx-quiet.txt",
        @"\tx-flush-lines.txt",
        @"\tx-select-bdf.txt",
        @"\tx-accept-warm-wpr2.txt",
        @"\tx-force-continue.txt",
        @"\tx-low-staging.txt",
        @"\tx-no-pm-preflight.txt",
        @"\pre-flr-on.txt",
        @"\tx-require-d0.txt",
        @"\tx-gop-disconnect.txt",
        @"\no-reconnect.txt",
        @"\tu10x-no-reconnect.txt",
        @"\tu10x-no-ss.txt",
        @"\tx-fwsec-high-staging.txt",
        @"\tx-fwsec-vram-staging.txt",
        @"\tx-no-gsp-halt-gate.txt",
        @"\tx-reconnect-nonrecursive.txt",
        @"\tx-sec-base.txt",
        @"\tx-bootvec-sec.txt",
        @"\tx-host-probe.txt",
        @"\tx-ptimer-seed.txt",
        @"\tx-no-bridge-master.txt",
        @"\tx-meta-in-vram.txt",
        @"\tx-sec2-c-load.txt",
        @"\tu10x-fb-gb.txt",
        @"\tx-no-canary.txt",
        @"\tx-reconnect-legacy.txt",
        @"\tx-relock.txt",
        @"\tx-stop-on-failure.txt",
        @"\dxe-manifest.txt"
    ];

    public static byte[] ComputeFingerprint(IReadOnlyList<byte[]?> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Count != ConfigPaths.Count)
            throw new ArgumentException("Snapshot must match CONFIG_PATHS.", nameof(snapshot));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(PolicyDomain);
        Span<byte> length = stackalloc byte[8];
        for (int index = 0; index < ConfigPaths.Count; index++)
        {
            byte[] path = Encoding.ASCII.GetBytes(ConfigPaths[index]);
            BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)path.Length);
            hash.AppendData(length);
            hash.AppendData(path);
            byte[]? value = snapshot[index];
            if (value is null)
            {
                hash.AppendData([0]);
            }
            else
            {
                hash.AppendData([1]);
                BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)value.Length);
                hash.AppendData(length);
                hash.AppendData(value);
            }
        }
        return hash.GetHashAndReset();
    }

    public static List<byte[]?> ReadSnapshot(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var snapshot = new List<byte[]?>(ConfigPaths.Count);
        foreach (string relative in ConfigPaths)
        {
            string path = Path.Combine(rootPath, relative.TrimStart('\\'));
            if (!File.Exists(path))
            {
                snapshot.Add(null);
                continue;
            }
            int cap = relative == @"\dxe-manifest.txt" ? 65536 : 4096;
            long length = new FileInfo(path).Length;
            if (length > cap)
                throw new InvalidDataException("NvUnlockConfigFileTooLarge");
            snapshot.Add(File.ReadAllBytes(path));
        }
        return snapshot;
    }

    public static byte[] BuildArmPayload(ReadOnlySpan<byte> partitionIdentity, ReadOnlySpan<byte> fingerprint)
    {
        if (partitionIdentity.Length != 16)
            throw new ArgumentException("Partition identity must be 16 bytes.", nameof(partitionIdentity));
        if (fingerprint.Length != 32)
            throw new ArgumentException("Fingerprint must be 32 bytes.", nameof(fingerprint));
        byte[] payload = new byte[ArmPayloadLength];
        Magic.CopyTo(payload, 0);
        partitionIdentity.CopyTo(payload.AsSpan(5, 16));
        fingerprint.CopyTo(payload.AsSpan(21, 32));
        return payload;
    }

    public static bool TryParseArmPayload(ReadOnlySpan<byte> payload, out byte[] identity, out byte[] fingerprint)
    {
        identity = [];
        fingerprint = [];
        if (payload.Length != ArmPayloadLength || !payload[..5].SequenceEqual(Magic))
            return false;
        identity = payload.Slice(5, 16).ToArray();
        fingerprint = payload.Slice(21, 32).ToArray();
        return true;
    }

    /// <summary>Copy NVIDIA asset files produced by the nv-uefi-unlocker maker into the volume root.</summary>
    public static IReadOnlyList<string> InstallAssets(string volumeRoot, string assetSourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetSourceDirectory);
        if (!Directory.Exists(assetSourceDirectory))
            throw new DirectoryNotFoundException(assetSourceDirectory);
        var names = new List<string>();
        foreach (string source in Directory.EnumerateFiles(assetSourceDirectory, "*.bin", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(source);
            string target = Path.Combine(volumeRoot, name);
            File.Copy(source, target, overwrite: true);
            names.Add(name);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
            throw new InvalidDataException("NvUnlockAssetsMissing");
        return names;
    }

    public static string BuildManifest(IReadOnlyList<string> assetFileNames, string volumeRoot)
    {
        var builder = new StringBuilder();
        foreach (string name in assetFileNames.OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(volumeRoot, name);
            string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            builder.Append(digest).Append("  \\").Append(name).Append('\n');
        }
        return builder.ToString();
    }

    public static NvUnlockProvisionedVolume PrepareVolume(string volumeRoot, string assetSourceDirectory,
        string countdownSeconds = "5")
    {
        IReadOnlyList<string> assets = InstallAssets(volumeRoot, assetSourceDirectory);
        // The real maker manifest may already exist; always rebuild it from the exact copied bytes.
        File.WriteAllText(Path.Combine(volumeRoot, ManifestFile), BuildManifest(assets, volumeRoot), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(volumeRoot, ArmMarker), countdownSeconds, new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(volumeRoot, NoConfirmMarker), []);
        List<byte[]?> snapshot = ReadSnapshot(volumeRoot);
        byte[] fingerprint = ComputeFingerprint(snapshot);
        ConfigVolumeIdentity identity = ResidentSystemService.GetVolumeIdentity(volumeRoot);
        byte[] arm = BuildArmPayload(identity.Bytes, fingerprint);
        return new(Path.GetFullPath(volumeRoot), identity, fingerprint, arm, assets);
    }

    public static IReadOnlyList<ResidentVariableWrite> BuildAuthorizationWrites(NvUnlockProvisionedVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        string braced = "{" + VendorGuid.ToUpperInvariant() + "}";
        return
        [
            new(FailVariable, braced, "0"u8.ToArray(), VariableAttributes),
            new(ArmVariable, braced, volume.ArmPayload, VariableAttributes)
        ];
    }

    public static void Authorize(NvUnlockProvisionedVolume volume, Func<ResidentVariableWrite, string?> write,
        Func<string, string, string?> delete, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(delete);
        foreach (ResidentVariableWrite variable in BuildAuthorizationWrites(volume))
        {
            token.ThrowIfCancellationRequested();
            if (write(variable) is not { } failure) continue;

            var error = new IOException("NvUnlockNvramUpdateFailed");
            error.Data[variable.Name] = failure;
            // The final firmware write can have succeeded even if its readback failed.
            if (variable.Name == ArmVariable && delete(variable.Name, variable.Guid) is { } cleanupFailure)
                error.Data["NvUnlock disarm"] = cleanupFailure;
            throw error;
        }
    }

    public static string? ReadExitReason(Func<string, string, byte[]?> readVariable)
    {
        ArgumentNullException.ThrowIfNull(readVariable);
        byte[]? bytes = readVariable(ExitVariable, "{" + VendorGuid.ToUpperInvariant() + "}");
        return bytes is null ? null : Encoding.ASCII.GetString(bytes);
    }

    public static string? ReadFailureCounter(Func<string, string, byte[]?> readVariable)
    {
        ArgumentNullException.ThrowIfNull(readVariable);
        byte[]? bytes = readVariable(FailVariable, "{" + VendorGuid.ToUpperInvariant() + "}");
        return bytes is null ? null : Encoding.ASCII.GetString(bytes);
    }
}
