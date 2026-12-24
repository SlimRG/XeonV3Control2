using System.Security.Cryptography;

namespace XeonV3Control.Core;

public enum FirmwareReadScope
{
    BiosRegion,
    PartialSpi,
    FullSpi
}

public sealed record FirmwareCapabilities(bool CanRead, bool CanWrite, FirmwareReadScope Scope);

public sealed record FirmwareRegionReadStatus(
    FlashRegionKind Kind,
    uint Start,
    int Length,
    bool Readable);

public sealed record FirmwareReadSnapshot(
    byte[] Data,
    FirmwareReadScope Scope,
    IReadOnlyList<FirmwareRegionReadStatus> Regions);

public sealed record VerifiedFirmwareDump(
    BiosImage Image,
    FirmwareReadScope Scope,
    IReadOnlyList<FirmwareRegionReadStatus> Regions);

public interface IFirmwareReader
{
    FirmwareCapabilities Capabilities { get; }
    FirmwareReadSnapshot ReadFirmware(IProgress<double>? progress, CancellationToken cancellationToken);
}

public static class VerifiedDump
{
    private const double ReadPassProgressWeight = 0.5d;

    public static async Task<VerifiedFirmwareDump> CreateAsync(
        IFirmwareReader reader,
        string destination,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        FirmwareReadScope? requiredScope = null)
    {
        if (!reader.Capabilities.CanRead)
        {
            throw new NotSupportedException(OperationError.ReadUnavailable);
        }

        (FirmwareReadSnapshot Snapshot, BiosImage Image) prepared = await Task.Run(() =>
        {
            FirmwareReadSnapshot first = CopySnapshot(reader.ReadFirmware(
                new InlineProgress(p => progress?.Report(p * ReadPassProgressWeight)),
                cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSnapshot(first);
            if (requiredScope is not null && first.Scope != requiredScope)
            {
                throw new IOException(OperationError.ReadProtected);
            }

            FirmwareReadSnapshot second = reader.ReadFirmware(
                new InlineProgress(p => progress?.Report(ReadPassProgressWeight + p * ReadPassProgressWeight)),
                cancellationToken);
            if (!SnapshotsMatch(first, second))
            {
                throw new InvalidDataException(OperationError.DumpMismatch);
            }

            var report = BiosImageLoader.Analyze(first.Data, cancellationToken: cancellationToken);
            try
            {
                BiosImageLoader.EnsureValidBiosImage(report);
            }
            catch (InvalidDataException error)
            {
                throw CreateInvalidDumpException(first, report, error);
            }

            return (first, report);
        }, cancellationToken);

        FirmwareReadSnapshot snapshot = prepared.Snapshot;

        string fullPath = Path.GetFullPath(destination);
        string temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        Exception? operationError = null;
        try
        {
            await using (var output = new FileStream(
                temp,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                UefiFirmwareSpecification.FileIoBufferBytes,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(snapshot.Data, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
            }

            await using (var persisted = new FileStream(
                temp,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                UefiFirmwareSpecification.FileIoBufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                byte[] persistedHash = await SHA256.HashDataAsync(persisted, cancellationToken);
                if (persisted.Length != snapshot.Data.LongLength ||
                    !CryptographicOperations.FixedTimeEquals(
                        persistedHash,
                        Convert.FromHexString(prepared.Image.Sha256)))
                {
                    throw new IOException(OperationError.DumpMismatch);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, fullPath, overwrite: false);
            return new VerifiedFirmwareDump(
                prepared.Image with { FilePath = fullPath },
                snapshot.Scope,
                snapshot.Regions.ToArray());
        }
        catch (Exception error)
        {
            operationError = error;
            throw;
        }
        finally
        {
            if (!FileSystemCleanup.TryDeleteFile(temp, out Exception? cleanupError) &&
                operationError is not null && cleanupError is not null)
            {
                FileSystemCleanup.AttachCleanupFailure(operationError, cleanupError);
            }
        }
    }

    private static InvalidDataException CreateInvalidDumpException(
        FirmwareReadSnapshot snapshot,
        BiosImage report,
        InvalidDataException validationError)
    {
        string message = validationError.Message == FirmwareValidationError.NotBiosImage
            ? OperationError.DumpNotBiosImage
            : OperationError.DumpInvalid;
        var error = new InvalidDataException(message, validationError);
        error.Data["Dump.Scope"] = snapshot.Scope;
        error.Data["Dump.Size"] = snapshot.Data.Length;
        error.Data["Dump.SHA256"] = report.Sha256;
        error.Data["Dump.Kind"] = report.Kind;
        error.Data["Dump.Volumes"] = report.Volumes.Count;
        error.Data["Dump.Issues"] = report.Issues.Count == 0
            ? "<none>"
            : string.Join(",", report.Issues);
        error.Data["Dump.Head64"] = Convert.ToHexString(
            snapshot.Data.AsSpan(0, Math.Min(64, snapshot.Data.Length)));
        error.Data["Dump.Regions"] = string.Join(",", snapshot.Regions.Select(region =>
            $"{region.Kind}:0x{region.Start:X8}+0x{region.Length:X}:{(region.Readable ? "read" : "blocked")}"));
        return error;
    }

    private static FirmwareReadSnapshot CopySnapshot(FirmwareReadSnapshot snapshot) =>
        new(snapshot.Data.ToArray(), snapshot.Scope, snapshot.Regions.ToArray());

    private static void ValidateSnapshot(FirmwareReadSnapshot snapshot)
    {
        if (snapshot.Data.Length is < BiosImageLoader.MinBiosImageBytes or > BiosImageLoader.MaxImageBytes)
        {
            throw new InvalidDataException(FirmwareValidationError.ImageSize);
        }

        if (snapshot.Regions.Count == 0)
        {
            throw new InvalidDataException(FirmwareValidationError.InvalidBiosRegion);
        }
        if (snapshot.Scope == FirmwareReadScope.FullSpi &&
            snapshot.Regions.Any(region => !region.Readable))
        {
            throw new InvalidDataException(OperationError.DumpInvalid);
        }
        if (snapshot.Scope == FirmwareReadScope.BiosRegion &&
            !snapshot.Regions.Any(region => region.Kind == FlashRegionKind.BIOS && region.Readable))
        {
            throw new InvalidDataException(OperationError.DumpInvalid);
        }
    }

    private static bool SnapshotsMatch(FirmwareReadSnapshot first, FirmwareReadSnapshot second)
    {
        if (first.Scope != second.Scope ||
            first.Data.Length != second.Data.Length ||
            !first.Regions.SequenceEqual(second.Regions))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(first.Data),
            SHA256.HashData(second.Data));
    }

    private sealed class InlineProgress(Action<double> callback) : IProgress<double>
    {
        public void Report(double value) => callback(value);
    }
}
