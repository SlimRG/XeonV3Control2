using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XeonV3Control.Core;

public sealed record ConfigVolumeInfo(
    string RootPath,
    string DriveLetter,
    string Label,
    long TotalBytes,
    long FreeBytes,
    bool Removable);

public sealed record ConfigVolumeIdentity(string Kind, byte[] Bytes, string? PartitionGuid, uint MbrSignature, ulong StartLba);

public sealed record StoragePartitionInfo(long OffsetBytes, long SizeBytes, string? DriveLetter);

public sealed record StorageDiskInfo(
    int Number,
    string Model,
    long SizeBytes,
    string PartitionStyle,
    bool IsSystem,
    bool IsBoot,
    int LogicalSectorSize,
    IReadOnlyList<StoragePartitionInfo> Partitions);

public sealed record StorageFreeExtent(
    StorageDiskInfo Disk,
    long OffsetBytes,
    long SizeBytes)
{
    public bool IsSystemDisk => Disk.IsSystem || Disk.IsBoot;
}

/// <summary>Windows-side provisioning of the FAT32 configuration partition for the resident DXE agent.</summary>
public static class ResidentSystemService
{
    public const long MinimumConfigPartitionBytes = 64L * 1024 * 1024;
    public const long PreferredConfigPartitionBytes = 128L * 1024 * 1024;
    private const long AlignmentBytes = 1024L * 1024;

    public static IReadOnlyList<ConfigVolumeInfo> EnumerateFat32Volumes()
    {
        var result = new List<ConfigVolumeInfo>();
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty;
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || !string.Equals(drive.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                string root = Path.GetPathRoot(drive.Name) ?? drive.Name;
                if (string.Equals(root.TrimEnd('\\'), systemRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(new ConfigVolumeInfo(
                    root,
                    drive.Name.TrimEnd('\\'),
                    drive.VolumeLabel ?? string.Empty,
                    drive.TotalSize,
                    drive.AvailableFreeSpace,
                    drive.DriveType == DriveType.Removable));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return result;
    }

    public static (byte[] ConfigBytes, string ConfigSha256) WriteConfiguration(
        string rootPath, ResidentConfigPayload? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        byte[] config = ResidentConfigCodec.Build(payload ?? ResidentConfigPayload.Default);
        if (config.Length > ResidentConfigConstants.MaxConfigBytes)
            throw new InvalidDataException("ResidentConfigTooLarge");
        string directory = Path.Combine(rootPath, ResidentConfigConstants.ConfigDirectory);
        Directory.CreateDirectory(directory);
        string configPath = Path.Combine(directory, ResidentConfigConstants.ConfigFileName);
        string manifestPath = Path.Combine(directory, ResidentConfigConstants.ManifestFileName);
        string readmePath = Path.Combine(directory, ResidentConfigConstants.ReadmeFileName);
        WriteAtomic(configPath, config);
        string digest = Convert.ToHexString(SHA256.HashData(config));
        WriteAtomic(manifestPath, Encoding.UTF8.GetBytes(ResidentConfigCodec.BuildManifest(digest)));
        WriteAtomic(readmePath, Encoding.UTF8.GetBytes(ResidentConfigCodec.BuildReadme()));

        byte[] verify = File.ReadAllBytes(configPath);
        if (!verify.AsSpan().SequenceEqual(config) ||
            !ResidentConfigCodec.TryParse(verify, out _))
        {
            throw new IOException("ResidentConfigVerifyFailed");
        }
        return (config, digest);
    }

    public static ConfigVolumeIdentity GetVolumeIdentity(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        string letter = rootPath.TrimEnd('\\', '/');
        if (letter.Length < 2 || letter[1] != ':')
            throw new InvalidDataException("ResidentConfigVolumePath");
        string driveLetter = letter[..1].Replace("'", "''", StringComparison.Ordinal);
        string script =
            "$ErrorActionPreference='Stop';" +
            $"$p = Get-Partition -DriveLetter '{driveLetter}' | Select-Object -First 1;" +
            "if (-not $p) { throw 'partition-not-found' };" +
            "$d = Get-Disk -Number $p.DiskNumber;" +
            "$v = Get-Volume -DriveLetter '" + driveLetter + "';" +
            "[pscustomobject]@{ PartitionStyle=$d.PartitionStyle.ToString();" +
            " PartitionGuid=$(if ($p.Guid) { $p.Guid.ToString() } else { $null });" +
            " DiskSignature=$(if ($null -ne $d.Signature) { [uint32]$d.Signature } else { [uint32]0 });" +
            " StartOffset=[int64]$p.Offset; LogicalSectorSize=[int]$d.LogicalSectorSize;" +
            " FileSystem=[string]$v.FileSystem } | ConvertTo-Json -Compress";
        using JsonDocument document = JsonDocument.Parse(RunPowerShell(script));
        JsonElement root = document.RootElement;
        string? fileSystem = GetString(root, "FileSystem");
        if (!string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ResidentConfigNotFat32");
        string style = GetString(root, "PartitionStyle") ?? string.Empty;
        if (string.Equals(style, "GPT", StringComparison.OrdinalIgnoreCase))
        {
            string? guid = GetString(root, "PartitionGuid");
            if (!Guid.TryParse(guid, out Guid parsed))
                throw new InvalidDataException("ResidentConfigPartitionGuid");
            // Guid.ToByteArray() uses the mixed-endian EFI/GPT on-disk layout expected by the DXE driver.
            return new ConfigVolumeIdentity("GPT", parsed.ToByteArray(), parsed.ToString("D"), 0, 0);
        }
        if (string.Equals(style, "MBR", StringComparison.OrdinalIgnoreCase))
        {
            uint signature = root.TryGetProperty("DiskSignature", out JsonElement sig) && sig.TryGetUInt32(out uint s) ? s : 0;
            long offset = root.TryGetProperty("StartOffset", out JsonElement off) && off.TryGetInt64(out long o) ? o : -1;
            int sector = root.TryGetProperty("LogicalSectorSize", out JsonElement sec) && sec.TryGetInt32(out int ss) && ss > 0 ? ss : 512;
            if (offset < 0 || offset % sector != 0)
                throw new InvalidDataException("ResidentConfigMbrIdentity");
            ulong lba = checked((ulong)(offset / sector));
            byte[] identity = new byte[16];
            BitConverter.GetBytes(signature).CopyTo(identity, 0);
            BitConverter.GetBytes(lba).CopyTo(identity, 4);
            identity[12] = 1;
            return new ConfigVolumeIdentity("MBR", identity, null, signature, lba);
        }
        throw new InvalidDataException("ResidentConfigPartitionStyle");
    }

    public static IReadOnlyList<StorageFreeExtent> FindFreeExtents()
    {
        string script =
            "$ErrorActionPreference='SilentlyContinue';" +
            "$out = @();" +
            "foreach ($d in Get-Disk) {" +
            "  $parts = @(Get-Partition -DiskNumber $d.Number | Sort-Object Offset);" +
            "  $out += [pscustomobject]@{ Number=[int]$d.Number; FriendlyName=[string]$d.FriendlyName;" +
            "   Size=[int64]$d.Size; PartitionStyle=$d.PartitionStyle.ToString(); IsSystem=[bool]$d.IsSystem;" +
            "   IsBoot=[bool]$d.IsBoot; LogicalSectorSize=[int]$d.LogicalSectorSize;" +
            "   Partitions=@($parts | ForEach-Object { [pscustomobject]@{ Offset=[int64]$_.Offset; Size=[int64]$_.Size; DriveLetter=$(if ($_.DriveLetter) { [string]$_.DriveLetter } else { $null }) } }) }" +
            "};" +
            "ConvertTo-Json -InputObject @($out) -Depth 6 -Compress";
        var disks = new List<StorageDiskInfo>();
        using JsonDocument document = JsonDocument.Parse(RunPowerShell(script));
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement disk in document.RootElement.EnumerateArray())
            {
                var parts = new List<StoragePartitionInfo>();
                if (disk.TryGetProperty("Partitions", out JsonElement partitions) &&
                    partitions.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement part in partitions.EnumerateArray())
                    {
                        parts.Add(new StoragePartitionInfo(
                            part.TryGetProperty("Offset", out JsonElement po) && po.TryGetInt64(out long poValue) ? poValue : 0,
                            part.TryGetProperty("Size", out JsonElement ps) && ps.TryGetInt64(out long psValue) ? psValue : 0,
                            GetString(part, "DriveLetter")));
                    }
                }
                disks.Add(new StorageDiskInfo(
                    disk.TryGetProperty("Number", out JsonElement n) && n.TryGetInt32(out int num) ? num : -1,
                    GetString(disk, "FriendlyName") ?? string.Empty,
                    disk.TryGetProperty("Size", out JsonElement sz) && sz.TryGetInt64(out long szValue) ? szValue : 0,
                    GetString(disk, "PartitionStyle") ?? string.Empty,
                    disk.TryGetProperty("IsSystem", out JsonElement isSystem) && isSystem.ValueKind == JsonValueKind.True,
                    disk.TryGetProperty("IsBoot", out JsonElement isBoot) && isBoot.ValueKind == JsonValueKind.True,
                    disk.TryGetProperty("LogicalSectorSize", out JsonElement ls) && ls.TryGetInt32(out int lsValue) ? lsValue : 512,
                    parts));
            }
        }
        return ComputeFreeExtents(disks);
    }

    internal static IReadOnlyList<StorageFreeExtent> ComputeFreeExtents(IEnumerable<StorageDiskInfo> disks)
    {
        var result = new List<StorageFreeExtent>();
        foreach (StorageDiskInfo disk in disks)
        {
            if (disk.Number < 0 || disk.SizeBytes <= 0 ||
                !(string.Equals(disk.PartitionStyle, "GPT", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(disk.PartitionStyle, "MBR", StringComparison.OrdinalIgnoreCase)))
                continue;
            long cursor = AlignmentBytes;
            long limit = disk.SizeBytes - AlignmentBytes;
            foreach (StoragePartitionInfo part in disk.Partitions.OrderBy(item => item.OffsetBytes))
            {
                long start = AlignUp(cursor, AlignmentBytes);
                long partitionStart = part.OffsetBytes;
                if (partitionStart - start >= MinimumConfigPartitionBytes)
                    result.Add(new StorageFreeExtent(disk, start, partitionStart - start));
                cursor = Math.Max(cursor, part.OffsetBytes + part.SizeBytes);
                if (cursor > limit) break;
            }
            long tail = AlignDown(limit, AlignmentBytes);
            long tailStart = AlignUp(cursor, AlignmentBytes);
            if (tail - tailStart >= MinimumConfigPartitionBytes)
                result.Add(new StorageFreeExtent(disk, tailStart, tail - tailStart));
        }
        return result;
    }

    public static string CreateFat32ConfigPartition(StorageFreeExtent extent)
    {
        ArgumentNullException.ThrowIfNull(extent);
        if (extent.IsSystemDisk || extent.SizeBytes < MinimumConfigPartitionBytes)
            throw new InvalidDataException("ResidentConfigPartitionNotAllowed");
        long size = Math.Min(PreferredConfigPartitionBytes, AlignDown(extent.SizeBytes, AlignmentBytes));
        if (size < MinimumConfigPartitionBytes)
            size = AlignDown(extent.SizeBytes, AlignmentBytes);
        string script =
            "$ErrorActionPreference='Stop';" +
            $"$d = Get-Disk -Number {extent.Disk.Number};" +
            "if ($d.IsSystem -or $d.IsBoot) { throw 'system-disk' };" +
            $"$offset = [int64]{extent.OffsetBytes}; $size = [int64]{size};" +
            "foreach ($existing in @(Get-Partition -DiskNumber $d.Number -ErrorAction SilentlyContinue)) {" +
            "  if ($existing.Offset -lt ($offset + $size) -and ($existing.Offset + $existing.Size) -gt $offset) { throw 'overlap' }" +
            "};" +
            "$p = New-Partition -DiskNumber $d.Number -Offset $offset -Size $size -AssignDriveLetter;" +
            "Format-Volume -DriveLetter $p.DriveLetter -FileSystem FAT32 -NewFileSystemLabel 'XEONV3CFG' -Confirm:$false -Force | Out-Null;" +
            "$p = Get-Partition -DiskNumber $d.Number -PartitionNumber $p.PartitionNumber;" +
            "[pscustomobject]@{ DriveLetter=[string]$p.DriveLetter; Root=([string]$p.DriveLetter + ':\\') } | ConvertTo-Json -Compress";
        using JsonDocument document = JsonDocument.Parse(RunPowerShell(script));
        string? root = GetString(document.RootElement, "Root");
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidDataException("ResidentConfigPartitionCreateFailed");
        return root;
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string partial = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(partial, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(partial))
            {
                try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static long AlignUp(long value, long alignment) =>
        value <= 0 ? 0 : checked(((value + alignment - 1) / alignment) * alignment);

    private static long AlignDown(long value, long alignment) =>
        value <= 0 ? 0 : (value / alignment) * alignment;

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string RunPowerShell(string script)
    {
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                "\"" + script.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException("ResidentConfigStorageUnavailable");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(60_000))
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            throw new TimeoutException("ResidentConfigStorageTimeout");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("ResidentConfigStorageFailed: " + stderr.Trim());
        return stdout.Trim();
    }
}
