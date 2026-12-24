using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XeonV3Control.Core;

public enum TpmBiosRepairDisposition
{
    Unsupported,
    Current,
    Ready,
    Blocked
}

public enum TpmBiosRepairModuleDisposition
{
    Healthy,
    ReplacementReady,
    Missing,
    Duplicate,
    Invalid,
    ReplacementBlocked
}

public sealed record TpmBiosRepairModulePlan(
    string Name,
    Guid FileGuid,
    TpmBiosRepairModuleDisposition Disposition,
    string Reason,
    string? SourceSha256,
    string DonorSha256,
    long? VolumeOffset,
    long? FileOffset,
    UefiFirmwareVolumeMutationStrategy? Strategy);

public sealed record TpmBiosRepairPlan(
    TpmBiosRepairDisposition Disposition,
    string Reason,
    string SourceImageSha256,
    bool BoardMatched,
    bool EngineReplacementRequired,
    string? SourceEngineVersion,
    TpmBiosRepairEngineProfile EngineProfile,
    string DonorName,
    IntelEngineFirmwareFamily DonorEngineFamily,
    string DonorEngineVersion,
    string DonorEngineSha256,
    IReadOnlyList<TpmBiosRepairModulePlan> Modules)
{
    public bool CanApply => Disposition == TpmBiosRepairDisposition.Ready;
    public int HealthyModuleCount => Modules.Count(module => module.Disposition == TpmBiosRepairModuleDisposition.Healthy);
    public int ReplacementModuleCount => Modules.Count(module => module.Disposition == TpmBiosRepairModuleDisposition.ReplacementReady);
    public int ProblemModuleCount => Modules.Count - HealthyModuleCount - ReplacementModuleCount;
}

public static class TpmBiosRepairReason
{
    public const string None = "TpmBiosRepairNone";
    public const string UnsupportedBoard = "TpmBiosRepairUnsupportedBoard";
    public const string EngineRegionUnavailable = "TpmBiosRepairEngineRegionUnavailable";
    public const string EngineRegionGeometry = "TpmBiosRepairEngineRegionGeometry";
    public const string EngineVersionUnsupported = "TpmBiosRepairEngineVersionUnsupported";
    public const string DonorInvalid = "TpmBiosRepairDonorInvalid";
    public const string ModuleMissing = "TpmBiosRepairModuleMissing";
    public const string ModuleDuplicate = "TpmBiosRepairModuleDuplicate";
    public const string ModuleInvalid = "TpmBiosRepairModuleInvalid";
    public const string ModuleReplacementBlocked = "TpmBiosRepairModuleReplacementBlocked";
    public const string SourceChanged = "TpmBiosRepairSourceChanged";
    public const string OutputInvalid = "TpmBiosRepairOutputInvalid";
    public const string AlreadyCurrent = "TpmBiosRepairAlreadyCurrent";
    public const string Me9DonorRequired = "TpmBiosRepairMe9DonorRequired";
    public const string Me9DonorImageMismatch = "TpmBiosRepairMe9DonorImageMismatch";
}

/// <summary>
/// F8D Plus TPM firmware repair with an explicit Engine donor profile. The embedded X10X99
/// SPS 3.1.3.23 profile remains the control path; the ME 9.1.40.1000 profile accepts only
/// the exact pre-analysed Huananzhi F8D Plus configured full-image donor and extracts FREG2.
/// TPM/TCG FFS replacement remains bounded to an already-present structurally invalid file.
/// Healthy F8D modules are preserved. TXT-only, Startup ACM and AST2400/IPMI/KVM payloads
/// are never transplanted by TPM BIOS Repair.
/// </summary>
public static class TpmBiosRepairPlanner
{
    private const string ResourceFolder = "Firmware.TpmRepair.X10X99";
    private const string ManifestFile = "manifest.json";
    private static readonly Lazy<TpmBiosRepairCatalog> Catalog = new(LoadCatalog, LazyThreadSafetyMode.ExecutionAndPublication);

    public static TpmBiosRepairPlan Plan(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token = default) =>
        Plan(source, image, TpmBiosRepairEngineProfiles.GetX10(), token);

    public static TpmBiosRepairPlan Plan(
        ReadOnlySpan<byte> source,
        BiosImage image,
        TpmBiosRepairEngineDonor donor,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(donor);
        UefiDriverMutationPlanner.EnsureImageMatches(source, image);
        TpmBiosRepairEngineProfiles.VerifyPayload(donor);
        token.ThrowIfCancellationRequested();

        TpmBiosRepairCatalog catalog = Catalog.Value;
        bool boardMatched = BoardMatches(image, catalog.Target);
        if (!boardMatched)
        {
            return Blocked(TpmBiosRepairDisposition.Unsupported, TpmBiosRepairReason.UnsupportedBoard, image, false, catalog, donor, []);
        }

        FlashRegion? engineRegion = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engineRegion is null)
        {
            return Blocked(TpmBiosRepairDisposition.Blocked, TpmBiosRepairReason.EngineRegionUnavailable, image, true, catalog, donor, []);
        }
        if (engineRegion.Length != donor.Length ||
            engineRegion.Offset > source.Length - engineRegion.Length)
        {
            return Blocked(TpmBiosRepairDisposition.Blocked, TpmBiosRepairReason.EngineRegionGeometry, image, true, catalog, donor, []);
        }

        string sourceEngineHash = Convert.ToHexString(SHA256.HashData(
            source.Slice(checked((int)engineRegion.Offset), checked((int)engineRegion.Length))));
        bool engineAlreadyDonor = string.Equals(sourceEngineHash, donor.Sha256, StringComparison.Ordinal);
        bool sourceIsStub = image.IntelEngineFirmware.Family == IntelEngineFirmwareFamily.ServerPlatformServices &&
            string.Equals(image.IntelEngineFirmware.Version, catalog.Target.StubEngineVersion, StringComparison.Ordinal) &&
            string.Equals(sourceEngineHash, catalog.Target.StubEngineSha256, StringComparison.Ordinal);
        bool sourceIsX10Control = donor.Profile == TpmBiosRepairEngineProfile.HuananzhiF8dMe91401000 &&
            image.IntelEngineFirmware.Family == IntelEngineFirmwareFamily.ServerPlatformServices &&
            string.Equals(image.IntelEngineFirmware.Version, catalog.EngineRegion.Version, StringComparison.Ordinal) &&
            string.Equals(sourceEngineHash, catalog.EngineRegion.Sha256, StringComparison.Ordinal);
        bool sourceIsDonor = image.IntelEngineFirmware.Family == donor.Family &&
            string.Equals(image.IntelEngineFirmware.Version, donor.Version, StringComparison.Ordinal) &&
            engineAlreadyDonor;
        if (!sourceIsStub && !sourceIsX10Control && !sourceIsDonor)
        {
            return Blocked(TpmBiosRepairDisposition.Blocked, TpmBiosRepairReason.EngineVersionUnsupported,
                image, true, catalog, donor, []);
        }

        var modulePlans = new List<TpmBiosRepairModulePlan>(catalog.Modules.Count);
        bool moduleBlocked = false;
        foreach (TpmBiosRepairModuleCatalogEntry module in catalog.Modules)
        {
            token.ThrowIfCancellationRequested();
            TpmBiosRepairModulePlan modulePlan = PlanModule(source, image, module, token);
            modulePlans.Add(modulePlan);
            moduleBlocked |= modulePlan.Disposition is
                TpmBiosRepairModuleDisposition.Missing or
                TpmBiosRepairModuleDisposition.Duplicate or
                TpmBiosRepairModuleDisposition.Invalid or
                TpmBiosRepairModuleDisposition.ReplacementBlocked;
        }

        if (moduleBlocked)
        {
            return new(TpmBiosRepairDisposition.Blocked, ModuleBlockingReason(modulePlans), image.Sha256, true,
                !engineAlreadyDonor, image.IntelEngineFirmware.Version, donor.Profile, donor.Name, donor.Family,
                donor.Version, donor.Sha256, modulePlans);
        }

        bool engineReplacement = !engineAlreadyDonor;
        bool moduleReplacement = modulePlans.Any(module => module.Disposition == TpmBiosRepairModuleDisposition.ReplacementReady);
        if (!engineReplacement && !moduleReplacement)
        {
            return new(TpmBiosRepairDisposition.Current, TpmBiosRepairReason.AlreadyCurrent, image.Sha256, true,
                false, image.IntelEngineFirmware.Version, donor.Profile, donor.Name, donor.Family,
                donor.Version, donor.Sha256, modulePlans);
        }

        return new(TpmBiosRepairDisposition.Ready, TpmBiosRepairReason.None, image.Sha256, true,
            engineReplacement, image.IntelEngineFirmware.Version, donor.Profile, donor.Name, donor.Family,
            donor.Version, donor.Sha256, modulePlans);
    }

    internal static byte[] LoadEngineDonor()
    {
        TpmBiosRepairCatalog catalog = Catalog.Value;
        byte[] bytes = LoadResource(catalog.EngineRegion.File);
        VerifyResource(bytes, catalog.EngineRegion.Length, catalog.EngineRegion.Sha256);
        return bytes;
    }

    internal static byte[] LoadEngineDonor(TpmBiosRepairEngineDonor donor)
    {
        ArgumentNullException.ThrowIfNull(donor);
        TpmBiosRepairEngineProfiles.VerifyPayload(donor);
        return donor.Payload.ToArray();
    }

    internal static bool IsExactEngineDonor(ReadOnlySpan<byte> bytes)
    {
        TpmBiosRepairCatalog catalog = Catalog.Value;
        return bytes.Length == catalog.EngineRegion.Length &&
            string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), catalog.EngineRegion.Sha256,
                StringComparison.Ordinal);
    }

    internal static bool IsExactEngineDonor(ReadOnlySpan<byte> bytes, TpmBiosRepairEngineDonor donor) =>
        TpmBiosRepairEngineProfiles.IsExactDonor(bytes, donor);

    internal static bool IsKnownLiveEngineSource(ReadOnlySpan<byte> bytes)
    {
        TpmBiosRepairCatalog catalog = Catalog.Value;
        if (bytes.Length != catalog.EngineRegion.Length)
        {
            return false;
        }

        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        return string.Equals(hash, catalog.Target.StubEngineSha256, StringComparison.Ordinal) ||
            string.Equals(hash, catalog.EngineRegion.Sha256, StringComparison.Ordinal);
    }

    internal static bool IsKnownLiveEngineSource(ReadOnlySpan<byte> bytes, TpmBiosRepairEngineDonor donor)
    {
        TpmBiosRepairCatalog catalog = Catalog.Value;
        if (bytes.Length != donor.Length)
        {
            return false;
        }
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        return string.Equals(hash, catalog.Target.StubEngineSha256, StringComparison.Ordinal) ||
            string.Equals(hash, catalog.EngineRegion.Sha256, StringComparison.Ordinal) ||
            string.Equals(hash, donor.Sha256, StringComparison.Ordinal);
    }

    internal static byte[] LoadModuleDonor(TpmBiosRepairModulePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        TpmBiosRepairModuleCatalogEntry entry = Catalog.Value.Modules.Single(module =>
            Guid.TryParse(module.Guid, out Guid parsed) && parsed == plan.FileGuid);
        byte[] bytes = LoadResource(entry.File);
        VerifyResource(bytes, entry.Size, entry.Sha256);
        return bytes;
    }

    private static TpmBiosRepairModulePlan PlanModule(
        ReadOnlySpan<byte> source,
        BiosImage image,
        TpmBiosRepairModuleCatalogEntry module,
        CancellationToken token)
    {
        if (!Guid.TryParse(module.Guid, out Guid guid))
        {
            return new(module.Name, Guid.Empty, TpmBiosRepairModuleDisposition.Invalid,
                TpmBiosRepairReason.DonorInvalid, null, module.Sha256, null, null, null);
        }

        List<(FirmwareVolume Volume, UefiFfsVolumeLayout Layout, UefiFfsFileLocation File)> matches = [];
        foreach (FirmwareVolume volume in image.Volumes)
        {
            token.ThrowIfCancellationRequested();
            if (!UefiFirmwareSpecification.StandardFirmwareFileSystems.Contains(volume.FileSystem) ||
                !UefiFfsVolumeScanner.TryReadFiles(source, volume, token, out UefiFfsVolumeLayout layout,
                    out IReadOnlyList<UefiFfsFileLocation> files))
            {
                continue;
            }
            foreach (UefiFfsFileLocation file in files)
            {
                if (file.State == FfsFileState.DataValid && file.Guid == guid)
                {
                    matches.Add((volume, layout, file));
                }
            }
        }

        if (matches.Count == 0)
        {
            return new(module.Name, guid, TpmBiosRepairModuleDisposition.Missing,
                TpmBiosRepairReason.ModuleMissing, null, module.Sha256, null, null, null);
        }
        if (matches.Count != 1)
        {
            return new(module.Name, guid, TpmBiosRepairModuleDisposition.Duplicate,
                TpmBiosRepairReason.ModuleDuplicate, null, module.Sha256, null, null, null);
        }

        (FirmwareVolume selectedVolume, UefiFfsVolumeLayout selectedLayout, UefiFfsFileLocation selectedFile) = matches[0];
        string sourceSha = Convert.ToHexString(SHA256.HashData(source.Slice(selectedFile.Offset, selectedFile.Size)));
        bool knownHealthy = module.KnownHealthySourceSha256?.Any(hash =>
            string.Equals(hash, sourceSha, StringComparison.Ordinal)) == true;
        if (knownHealthy || IsStructurallyHealthy(source, image, selectedFile, module.Name))
        {
            return new(module.Name, guid, TpmBiosRepairModuleDisposition.Healthy,
                TpmBiosRepairReason.None, sourceSha, module.Sha256, selectedVolume.Offset, selectedFile.Offset, null);
        }

        byte[] candidate;
        try
        {
            candidate = LoadResource(module.File);
            VerifyResource(candidate, module.Size, module.Sha256);
            AdaptFfsPhysicalState(candidate, selectedLayout.EraseByte);
        }
        catch (InvalidDataException)
        {
            return new(module.Name, guid, TpmBiosRepairModuleDisposition.Invalid,
                TpmBiosRepairReason.DonorInvalid, sourceSha, module.Sha256, selectedVolume.Offset, selectedFile.Offset, null);
        }

        var target = new UefiDriverMutationTarget(guid, selectedVolume.Offset, selectedFile.Offset, sourceSha);
        UefiFirmwareVolumeReplacementPlan replacement = UefiFirmwareVolumeRebuilder.PlanReplacement(
            source, image, target, candidate, token);
        if (!replacement.CanApply)
        {
            return new(module.Name, guid, TpmBiosRepairModuleDisposition.ReplacementBlocked,
                TpmBiosRepairReason.ModuleReplacementBlocked, sourceSha, module.Sha256,
                selectedVolume.Offset, selectedFile.Offset, replacement.Strategy);
        }

        return new(module.Name, guid, TpmBiosRepairModuleDisposition.ReplacementReady,
            TpmBiosRepairReason.None, sourceSha, module.Sha256, selectedVolume.Offset, selectedFile.Offset, replacement.Strategy);
    }

    private static bool IsStructurallyHealthy(
        ReadOnlySpan<byte> source,
        BiosImage image,
        UefiFfsFileLocation file,
        string expectedName)
    {
        UefiDriverInfo[] inspected = image.UefiDrivers.Drivers
            .Where(driver => driver.FileGuid == file.Guid && driver.FileOffset == file.Offset)
            .ToArray();
        if (inspected.Length == 1)
        {
            UefiDriverInfo driver = inspected[0];
            return driver.SecurityStatus != UefiDriverSecurityStatus.Unknown &&
                !driver.Issues.Contains(UefiDriverIssueCode.MalformedExecutable, StringComparer.Ordinal) &&
                !driver.Issues.Contains(UefiDriverIssueCode.MissingExecutable, StringComparer.Ordinal) &&
                !driver.Issues.Contains(UefiDriverIssueCode.InvalidSectionStream, StringComparer.Ordinal) &&
                !driver.Issues.Contains(UefiDriverIssueCode.UnsupportedGuidedSection, StringComparer.Ordinal);
        }

        // Pure PEIMs are not part of UefiDriverReport. The F8D/X10 TPM PEIMs have a direct
        // PE32 section and a top-level UI section, so validate that conservative shape here.
        if (file.Type != 0x06 || file.Offset < 0 || file.Size <= file.HeaderSize ||
            file.Offset > source.Length - file.Size)
        {
            return false;
        }

        ReadOnlySpan<byte> sections = source.Slice(file.Offset + file.HeaderSize, file.Size - file.HeaderSize);
        int offset = 0;
        bool executable = false;
        string? name = null;
        while (offset <= sections.Length - UefiPiCode.CommonSectionHeaderBytes)
        {
            if (!TryReadSection(sections, offset, out int sectionSize, out int headerSize, out byte type))
            {
                return IsPadding(sections[offset..]) && executable && NameCompatible(name, expectedName);
            }

            ReadOnlySpan<byte> payload = sections.Slice(offset + headerSize, sectionSize - headerSize);
            if (type == UefiPiCode.SectionPe32)
            {
                executable |= payload.Length >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(payload) == UefiPiCode.DosMagic;
            }
            else if (type == UefiPiCode.SectionTe)
            {
                executable |= payload.Length >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(payload) == UefiPiCode.TeSignature;
            }
            else if (type == UefiPiCode.SectionUserInterface)
            {
                name ??= DecodeUnicode(payload);
            }

            int next = checked((offset + sectionSize + 3) & ~3);
            if (next <= offset || next > sections.Length)
            {
                return false;
            }
            offset = next;
        }

        return (offset == sections.Length || IsPadding(sections[offset..])) && executable && NameCompatible(name, expectedName);
    }

    private static bool NameCompatible(string? actual, string expected) =>
        !string.IsNullOrWhiteSpace(actual) &&
        (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) ||
         // X10 names this GUID TrEEDxe while newer F8D firmware names the same TPM2 DXE Tcg2Dxe.
         expected.Equals("TrEEDxe", StringComparison.OrdinalIgnoreCase) &&
         actual.Equals("Tcg2Dxe", StringComparison.OrdinalIgnoreCase));

    private static bool TryReadSection(
        ReadOnlySpan<byte> sections,
        int offset,
        out int sectionSize,
        out int headerSize,
        out byte type)
    {
        sectionSize = 0;
        headerSize = UefiPiCode.CommonSectionHeaderBytes;
        type = 0;
        if (offset < 0 || offset > sections.Length - UefiPiCode.CommonSectionHeaderBytes)
        {
            return false;
        }

        int rawSize = sections[offset] | sections[offset + 1] << 8 | sections[offset + 2] << 16;
        type = sections[offset + 3];
        if (rawSize == 0x00FF_FFFF)
        {
            if (offset > sections.Length - UefiPiCode.ExtendedSectionHeaderBytes)
            {
                return false;
            }
            uint extended = BinaryPrimitives.ReadUInt32LittleEndian(
                sections[(offset + UefiPiCode.ExtendedSectionSizeOffset)..]);
            if (extended > int.MaxValue)
            {
                return false;
            }
            sectionSize = (int)extended;
            headerSize = UefiPiCode.ExtendedSectionHeaderBytes;
        }
        else
        {
            sectionSize = rawSize;
        }

        return sectionSize >= headerSize && sectionSize <= sections.Length - offset;
    }

    private static string? DecodeUnicode(ReadOnlySpan<byte> payload)
    {
        int even = payload.Length & ~1;
        if (even == 0)
        {
            return null;
        }
        string value = Encoding.Unicode.GetString(payload[..even]);
        int zero = value.IndexOf('\0');
        if (zero >= 0)
        {
            value = value[..zero];
        }
        value = value.Trim();
        return value.Length == 0 ? null : value;
    }

    private static bool IsPadding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return true;
        }
        byte first = bytes[0];
        if (first is not (byte.MinValue or byte.MaxValue))
        {
            return false;
        }
        return bytes.IndexOfAnyExcept(first) < 0;
    }

    private static bool BoardMatches(BiosImage image, TpmBiosRepairTargetCatalog target)
    {
        FirmwareImageIdentity identity = image.FirmwareIdentity;
        return string.Equals(identity.BoardManufacturer, target.BoardManufacturer, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(identity.BoardName, target.BoardName, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(identity.BiosVersion) &&
            identity.BiosVersion.StartsWith(target.BiosIdPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string ModuleBlockingReason(IReadOnlyList<TpmBiosRepairModulePlan> modules)
    {
        if (modules.Any(module => module.Disposition == TpmBiosRepairModuleDisposition.Missing))
        {
            return TpmBiosRepairReason.ModuleMissing;
        }
        if (modules.Any(module => module.Disposition == TpmBiosRepairModuleDisposition.Duplicate))
        {
            return TpmBiosRepairReason.ModuleDuplicate;
        }
        if (modules.Any(module => module.Disposition == TpmBiosRepairModuleDisposition.Invalid))
        {
            return TpmBiosRepairReason.ModuleInvalid;
        }
        return TpmBiosRepairReason.ModuleReplacementBlocked;
    }

    private static TpmBiosRepairPlan Blocked(
        TpmBiosRepairDisposition disposition,
        string reason,
        BiosImage image,
        bool boardMatched,
        TpmBiosRepairCatalog catalog,
        TpmBiosRepairEngineDonor donor,
        IReadOnlyList<TpmBiosRepairModulePlan> modules) =>
        new(disposition, reason, image.Sha256, boardMatched, false, image.IntelEngineFirmware.Version,
            donor.Profile, donor.Name, donor.Family, donor.Version, donor.Sha256, modules);

    private static TpmBiosRepairCatalog LoadCatalog()
    {
        try
        {
            byte[] bytes = LoadResource(ManifestFile);
            TpmBiosRepairCatalog? catalog = JsonSerializer.Deserialize<TpmBiosRepairCatalog>(bytes);
            if (catalog is null || catalog.SchemaVersion != 1 || catalog.Modules.Count == 0 ||
                catalog.EngineRegion.Length <= 0 || string.IsNullOrWhiteSpace(catalog.EngineRegion.File) ||
                string.IsNullOrWhiteSpace(catalog.EngineRegion.Sha256) || string.IsNullOrWhiteSpace(catalog.EngineRegion.Version) ||
                string.IsNullOrWhiteSpace(catalog.Target.BiosIdPrefix) || string.IsNullOrWhiteSpace(catalog.Target.StubEngineVersion) ||
                string.IsNullOrWhiteSpace(catalog.Target.StubEngineSha256))
            {
                throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
            }
            _ = Sha256Identity.Normalize(catalog.SourceImageSha256, TpmBiosRepairReason.DonorInvalid);
            _ = Sha256Identity.Normalize(catalog.EngineRegion.Sha256, TpmBiosRepairReason.DonorInvalid);
            _ = Sha256Identity.Normalize(catalog.Target.StubEngineSha256, TpmBiosRepairReason.DonorInvalid);
            foreach (TpmBiosRepairModuleCatalogEntry module in catalog.Modules)
            {
                if (!Guid.TryParse(module.Guid, out _) || module.Size <= 0 || string.IsNullOrWhiteSpace(module.Name) ||
                    string.IsNullOrWhiteSpace(module.File))
                {
                    throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
                }
                _ = Sha256Identity.Normalize(module.Sha256, TpmBiosRepairReason.DonorInvalid);
                if (module.KnownHealthySourceSha256 is not null)
                {
                    foreach (string healthyHash in module.KnownHealthySourceSha256)
                    {
                        _ = Sha256Identity.Normalize(healthyHash, TpmBiosRepairReason.DonorInvalid);
                    }
                }
            }
            return catalog;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid, error);
        }
    }

    private static byte[] LoadResource(string file)
    {
        string resourceName = EmbeddedResourceNames.File(ResourceFolder, file);
        using Stream stream = typeof(TpmBiosRepairPlanner).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void VerifyResource(ReadOnlySpan<byte> bytes, int expectedLength, string expectedSha256)
    {
        if (bytes.Length != expectedLength)
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        }
        FirmwareMutationFileIo.VerifySha256(bytes, expectedSha256, TpmBiosRepairReason.DonorInvalid);
    }

    internal static byte[] AdaptFfsPhysicalState(byte[] candidate, byte eraseByte)
    {
        if (!UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, byte.MaxValue, out FfsFileHeaderInfo donorHeader) &&
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, byte.MinValue, out donorHeader))
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        }

        byte logical = AmiSecureBootSpecification.FfsDataValidPrerequisiteMask;
        candidate[AmiSecureBootSpecification.FfsStateOffset] = eraseByte == byte.MaxValue
            ? unchecked((byte)~logical)
            : logical;
        if (!UefiFfsChecksum.TryRecalculate(candidate, donorHeader.HeaderSize) ||
            !UefiFfsFileParser.TryRead(candidate, 0, candidate.Length, eraseByte, out FfsFileHeaderInfo adapted) ||
            adapted.Guid != donorHeader.Guid || adapted.Type != donorHeader.Type || adapted.State != FfsFileState.DataValid)
        {
            throw new InvalidDataException(TpmBiosRepairReason.DonorInvalid);
        }
        return candidate;
    }
}

public static class TpmBiosRepairImageUpdater
{
    public static byte[] Apply(ReadOnlySpan<byte> source, TpmBiosRepairPlan requestedPlan, CancellationToken token = default) =>
        Apply(source, requestedPlan, TpmBiosRepairEngineProfiles.GetX10(), token);

    public static byte[] Apply(
        ReadOnlySpan<byte> source,
        TpmBiosRepairPlan requestedPlan,
        TpmBiosRepairEngineDonor donor,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(requestedPlan);
        ArgumentNullException.ThrowIfNull(donor);
        TpmBiosRepairEngineProfiles.EnsureMatchesPlan(donor, requestedPlan);
        token.ThrowIfCancellationRequested();
        FirmwareMutationFileIo.VerifySha256(source, requestedPlan.SourceImageSha256, TpmBiosRepairReason.SourceChanged);

        BiosImage sourceImage = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(sourceImage);
        TpmBiosRepairPlan fresh = TpmBiosRepairPlanner.Plan(source, sourceImage, donor, token);
        if (!fresh.CanApply || !PlanIdentityMatches(fresh, requestedPlan))
        {
            throw new InvalidDataException(TpmBiosRepairReason.SourceChanged);
        }

        byte[] output = source.ToArray();
        foreach (TpmBiosRepairModulePlan requestedModule in requestedPlan.Modules.Where(module =>
                     module.Disposition == TpmBiosRepairModuleDisposition.ReplacementReady))
        {
            token.ThrowIfCancellationRequested();
            BiosImage currentImage = BiosImageLoader.Analyze(output, cancellationToken: token);
            TpmBiosRepairPlan currentPlan = TpmBiosRepairPlanner.Plan(output, currentImage, donor, token);
            TpmBiosRepairModulePlan currentModule = currentPlan.Modules.Single(module => module.FileGuid == requestedModule.FileGuid);
            if (currentModule.Disposition != TpmBiosRepairModuleDisposition.ReplacementReady ||
                currentModule.Strategy is null || currentModule.FileOffset is null || currentModule.VolumeOffset is null ||
                string.IsNullOrWhiteSpace(currentModule.SourceSha256))
            {
                throw new InvalidDataException(TpmBiosRepairReason.SourceChanged);
            }

            byte[] moduleDonor = TpmBiosRepairPlanner.LoadModuleDonor(currentModule);
            FirmwareVolume volume = currentImage.Volumes.Single(item => item.Offset == currentModule.VolumeOffset.Value);
            if (!UefiFfsVolumeScanner.TryGetLayout(output, volume, out UefiFfsVolumeLayout layout))
            {
                throw new InvalidDataException(TpmBiosRepairReason.SourceChanged);
            }
            TpmBiosRepairPlanner.AdaptFfsPhysicalState(moduleDonor, layout.EraseByte);
            var target = new UefiDriverMutationTarget(currentModule.FileGuid, currentModule.VolumeOffset.Value,
                currentModule.FileOffset.Value, currentModule.SourceSha256);
            output = UefiFirmwareVolumeRebuilder.ApplyReplacement(
                output, currentImage, target, moduleDonor, currentModule.Strategy.Value, token);
        }

        if (requestedPlan.EngineReplacementRequired)
        {
            BiosImage beforeEngine = BiosImageLoader.Analyze(output, cancellationToken: token);
            FlashRegion? engine = beforeEngine.Regions.SingleOrDefault(region =>
                region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
            byte[] donorEngine = TpmBiosRepairPlanner.LoadEngineDonor(donor);
            if (engine is null || engine.Length != donorEngine.LongLength || engine.Offset > output.Length - engine.Length)
            {
                throw new InvalidDataException(TpmBiosRepairReason.SourceChanged);
            }
            donorEngine.CopyTo(output, checked((int)engine.Offset));
        }

        ValidateOutput(source, output, sourceImage, requestedPlan, donor, token);
        return output;
    }

    public static Task<BiosImage> ApplyFileAsync(
        string sourcePath,
        string destinationPath,
        TpmBiosRepairPlan plan,
        CancellationToken token = default) =>
        ApplyFileAsync(sourcePath, destinationPath, plan, TpmBiosRepairEngineProfiles.GetX10(), token);

    public static async Task<BiosImage> ApplyFileAsync(
        string sourcePath,
        string destinationPath,
        TpmBiosRepairPlan plan,
        TpmBiosRepairEngineDonor donor,
        CancellationToken token = default)
    {
        TpmBiosRepairEngineProfiles.EnsureMatchesPlan(donor, plan);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        byte[] updated = Apply(source, plan, donor, token);
        string expected = Convert.ToHexString(SHA256.HashData(updated));
        bool committed = false;
        try
        {
            await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, updated, token);
            committed = true;
            BiosImage result = await BiosImageLoader.LoadValidatedAsync(destinationPath, token);
            if (!string.Equals(result.Sha256, expected, StringComparison.Ordinal))
            {
                throw new InvalidDataException(TpmBiosRepairReason.OutputInvalid);
            }
            return result;
        }
        catch
        {
            if (committed)
            {
                _ = FileSystemCleanup.TryDeleteFile(destinationPath, out _);
            }
            throw;
        }
    }

    private static void ValidateOutput(
        ReadOnlySpan<byte> source,
        ReadOnlySpan<byte> output,
        BiosImage sourceImage,
        TpmBiosRepairPlan plan,
        TpmBiosRepairEngineDonor donor,
        CancellationToken token)
    {
        if (output.Length != source.Length)
        {
            throw new InvalidDataException(TpmBiosRepairReason.OutputInvalid);
        }

        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(result);
        if (!string.Equals(result.FirmwareIdentity.BoardManufacturer, sourceImage.FirmwareIdentity.BoardManufacturer, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(result.FirmwareIdentity.BoardName, sourceImage.FirmwareIdentity.BoardName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(result.FirmwareIdentity.BiosVersion, sourceImage.FirmwareIdentity.BiosVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.OutputInvalid);
        }
        if (result.IntelEngineFirmware.Family != plan.DonorEngineFamily ||
            !string.Equals(result.IntelEngineFirmware.Version, plan.DonorEngineVersion, StringComparison.Ordinal) ||
            !string.Equals(result.IntelEngineFirmware.RegionSha256, plan.DonorEngineSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(TpmBiosRepairReason.OutputInvalid);
        }

        TpmBiosRepairPlan after = TpmBiosRepairPlanner.Plan(output, result, donor, token);
        if (after.Disposition != TpmBiosRepairDisposition.Current ||
            after.Modules.Any(module => module.Disposition != TpmBiosRepairModuleDisposition.Healthy))
        {
            throw new InvalidDataException(TpmBiosRepairReason.OutputInvalid);
        }

        // Descriptor must remain byte-for-byte unchanged. This repair never imports X10 soft straps,
        // VSCC, KVM/IPMI or other board-specific descriptor content.
        FlashRegion? sourceDescriptor = sourceImage.Regions.SingleOrDefault(region => region.Kind == FlashRegionKind.Descriptor && region.WithinImage);
        if (sourceDescriptor is not null &&
            !source.Slice(checked((int)sourceDescriptor.Offset), checked((int)sourceDescriptor.Length))
                .SequenceEqual(output.Slice(checked((int)sourceDescriptor.Offset), checked((int)sourceDescriptor.Length))))
        {
            throw new InvalidDataException(TpmBiosRepairReason.OutputInvalid);
        }
    }

    private static bool PlanIdentityMatches(TpmBiosRepairPlan left, TpmBiosRepairPlan right)
    {
        if (left.Disposition != right.Disposition || left.EngineReplacementRequired != right.EngineReplacementRequired ||
            left.EngineProfile != right.EngineProfile || left.DonorEngineFamily != right.DonorEngineFamily ||
            !string.Equals(left.DonorName, right.DonorName, StringComparison.Ordinal) ||
            !string.Equals(left.DonorEngineVersion, right.DonorEngineVersion, StringComparison.Ordinal) ||
            !string.Equals(left.DonorEngineSha256, right.DonorEngineSha256, StringComparison.Ordinal) ||
            !string.Equals(left.SourceImageSha256, right.SourceImageSha256, StringComparison.Ordinal) ||
            left.Modules.Count != right.Modules.Count)
        {
            return false;
        }

        for (int index = 0; index < left.Modules.Count; index++)
        {
            TpmBiosRepairModulePlan a = left.Modules[index];
            TpmBiosRepairModulePlan b = right.Modules[index];
            if (a.FileGuid != b.FileGuid || a.Disposition != b.Disposition || a.VolumeOffset != b.VolumeOffset ||
                a.FileOffset != b.FileOffset || a.Strategy != b.Strategy ||
                !string.Equals(a.SourceSha256, b.SourceSha256, StringComparison.Ordinal) ||
                !string.Equals(a.DonorSha256, b.DonorSha256, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}

internal sealed record TpmBiosRepairCatalog(
    int SchemaVersion,
    string Donor,
    string SourceImageSha256,
    TpmBiosRepairEngineCatalog EngineRegion,
    TpmBiosRepairTargetCatalog Target,
    IReadOnlyList<TpmBiosRepairModuleCatalogEntry> Modules);

internal sealed record TpmBiosRepairEngineCatalog(
    string File,
    int Offset,
    int Length,
    string Sha256,
    string Family,
    string Version);

internal sealed record TpmBiosRepairTargetCatalog(
    string BoardManufacturer,
    string BoardName,
    string BiosIdPrefix,
    string StubEngineVersion,
    string StubEngineSha256);

internal sealed record TpmBiosRepairModuleCatalogEntry(
    string Name,
    string Guid,
    string File,
    int Size,
    string Sha256,
    byte FfsType,
    IReadOnlyList<string>? KnownHealthySourceSha256 = null);
