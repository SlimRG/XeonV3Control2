using System.Numerics;
using System.Security.Cryptography;

namespace XeonV3Control.Core;

/// <summary>Result of validating a candidate ME region before it may be written.</summary>
public sealed record IntelEngineVerification(bool Valid, IntelEngineFirmwareReport Report,
    IReadOnlyList<string> Issues);

/// <summary>
/// Generalized pre-write verification of an Intel Engine region: structure, partition
/// bounds and the modules ME 9.x needs to boot. Read-only.
/// </summary>
public static class IntelEngineRegionVerifier
{
    public static IntelEngineVerification Verify(ReadOnlySpan<byte> region, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var issues = new List<string>();
        IntelEngineFirmwareReport report = IntelEngineFirmwareInspector.InspectRegion(region, 0);
        if (!report.RegionPresent)
        {
            issues.Add("The region is empty, erased or not an Intel Engine image.");
            return new IntelEngineVerification(false, report, issues);
        }
        if (report.Family == IntelEngineFirmwareFamily.Unknown)
            issues.Add("The Engine family is unknown.");
        if (report.PartitionTable is null || report.PartitionCount == 0)
            issues.Add("The $FPT partition table is missing.");
        long end = 0;
        foreach (IntelEnginePartition partition in report.Partitions.OrderBy(item => item.Offset))
        {
            if (partition.Offset < end)
                issues.Add($"Partition {partition.Name} overlaps the previous one.");
            if (partition.Offset < 0 || partition.Size <= 0 || partition.Offset + partition.Size > region.Length)
                issues.Add($"Partition {partition.Name} lies outside the Engine region.");
            end = Math.Max(end, partition.Offset + partition.Size);
        }
        if (report.Family == IntelEngineFirmwareFamily.ManagementEngine)
        {
            IntelEnginePartition? ftpr = report.Partitions.FirstOrDefault(partition => partition.Name == "FTPR");
            if (ftpr is null || !VerifyManifestSignature(region, (int)ftpr.Offset))
                issues.Add("The FTPR manifest signature is invalid.");
            if (report.ModuleCount == 0) issues.Add("The FTPR module directory is missing.");
            if (!report.Modules.Any(module => module.Name == "BUP"))
                issues.Add("The BUP module needed to boot ME is missing.");
            if (string.IsNullOrEmpty(report.Version)) issues.Add("The ME version is missing.");
        }
        return new IntelEngineVerification(issues.Count == 0, report, issues);
    }

    // Same check as me_cleaner.py:247-264: the RSA-decrypted signature must end
    // with the SHA-256 of the manifest header and body.
    internal static bool VerifyManifestSignature(ReadOnlySpan<byte> region, int ftpr)
    {
        const int headerBytes = 0x80, keyBytes = 0x100;
        if (ftpr < 0 || ftpr > region.Length - (headerBytes + keyBytes + 4 + keyBytes)) return false;
        ReadOnlySpan<byte> header = region.Slice(ftpr, headerBytes);
        BigInteger modulus = new(region.Slice(ftpr + headerBytes, keyBytes), isUnsigned: true, isBigEndian: false);
        uint exponent = BitConverter.ToUInt32(region[(ftpr + headerBytes + keyBytes)..]);
        BigInteger signature = new(region.Slice(ftpr + headerBytes + keyBytes + 4, keyBytes), isUnsigned: true, isBigEndian: false);
        long headerLength = (long)BitConverter.ToUInt32(header[4..]) * 4;
        long manifestLength = (long)BitConverter.ToUInt32(header[0x18..]) * 4;
        if (modulus.IsZero || exponent == 0 || headerLength < headerBytes ||
            manifestLength > region.Length - ftpr || headerLength > manifestLength) return false;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(region.Slice(ftpr + (int)headerLength, (int)(manifestLength - headerLength)));
        string digest = Convert.ToHexString(hash.GetHashAndReset());
        BigInteger decrypted = BigInteger.ModPow(signature, exponent, modulus);
        string decryptedHex = Convert.ToHexString(
            decrypted.ToByteArray(isUnsigned: true, isBigEndian: true)).TrimStart('0');
        return decryptedHex.EndsWith(digest, StringComparison.OrdinalIgnoreCase);
    }
}
