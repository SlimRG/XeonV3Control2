using System.Buffers.Binary;
using System.Text;

namespace XeonV3Control.Core;

public enum SmartFanStatus
{
    Unsupported,
    Available,
    Installed,
    Conflict
}

public static class SmartFanImageUpdater
{
    public static readonly Guid FileGuid = new("42042da8-755b-4fb6-8f18-1202eb58f9ab");
    private static readonly Guid NalexMonitor = new("f217c2e9-6ffb-4155-80e2-4bd085443a9a");
    private static readonly Guid SioPei = new("9029f23e-e1ee-40d1-9382-36dd61a63eaa");
    private static readonly Guid SioDxe = new("4e82091e-32a1-4689-8a00-cde41ed63cdd");
    private static readonly Guid GenericSio = new("8eef9ad2-463e-425f-a4fe-2f6783d6f97e");
    private static readonly Guid BoardInfo = new("7b9a0a12-42f8-4d4c-82b6-32f0ca1953f4");
    private static readonly Guid BoardInfoSection = new("9bec7109-6d7a-413a-8e4b-019ced0503e1");
    private static readonly byte[] ControllerName = Encoding.Unicode.GetBytes("NCT5532DPeiInit\0");
    private static readonly EmbeddedTurboDriver Driver =
        new(FileGuid, "Firmware.SmartFan", "XeonV3SmartFan.ffs", SioDxe);

    internal static SmartFanStatus Inspect(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<UefiDriverInfo> drivers = image.UefiDrivers.Drivers;
        IEnumerable<UefiDriverInfo> allDrivers = EmbeddedTurboDriver.AllDrivers(image);
        if (allDrivers.Any(IsOtherFix)) return SmartFanStatus.Conflict;
        UefiDriverInfo[] copies = allDrivers.Where(driver => driver.FileGuid == FileGuid).ToArray();
        if (copies.Length != 0)
            return !image.UefiDrivers.Incomplete && image.NestedTurboDxe is not { Incomplete: true } &&
                copies is [var installed] && Driver.IsAtSupportedLocation(image, installed) &&
                (Driver.MatchesTemplate(installed.FileGuid, installed.Sha256) ||
                    IsCustomizedInstallation(source, image, installed, token))
                ? SmartFanStatus.Installed : SmartFanStatus.Conflict;
        if (image.UefiDrivers.Incomplete || image.NestedTurboDxe is not null)
            return SmartFanStatus.Unsupported;

        if (drivers.Where(d => d.FileGuid == SioDxe).ToArray() is not [var init] ||
            drivers.Where(d => d.FileGuid == GenericSio).ToArray() is not [var generic] ||
            generic.VolumeOffset != init.VolumeOffset || !SupportsS3(generic.Sha256) ||
            init.Kind != UefiDriverKind.Dxe ||
            init.Executables is not [{ Machine: UefiMachine.X64, StructurallyValid: true }] ||
            !HasNct5532D(source, image, token) || !HasMonitor(source, image, token))
            return SmartFanStatus.Unsupported;

        return SmartFanStatus.Available;
    }

    private static bool IsCustomizedInstallation(ReadOnlySpan<byte> source, BiosImage image,
        UefiDriverInfo installed, CancellationToken token)
    {
        if (!image.UefiDrivers.Drivers.Contains(installed) ||
            !AmiLzmaFfsEditor.TryLocateUniqueFile(source, image, FileGuid, token, out var located) ||
            located.File.Offset != installed.FileOffset || located.File.Size != installed.FileSize ||
            !UefiFfsVolumeScanner.TryGetLayout(source, located.Volume, out var layout))
            return false;

        ReadOnlySpan<byte> ffs = source.Slice(located.File.Offset, located.File.Size);
        byte[] template = Driver.CreateTemplate(layout.EraseByte);
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(template, token,
                out byte[] expected, out _, out _, out _) ||
            !AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(ffs, token,
                out byte[] expanded, out _, out _, out _) ||
            expected.Length != expanded.Length)
            return false;

        int blockOffset = FanProfileCodec.FindBlockOffset(expected);
        if (blockOffset < 0)
            return false;

        // Reproduce the exact file the curve editor writes, preserving everything outside the profile.
        int payloadOffset = blockOffset + FanProfileCodec.MagicLength;
        expanded.AsSpan(payloadOffset, FanProfileCodec.PayloadSize).CopyTo(expected.AsSpan(payloadOffset));
        return expanded.AsSpan().SequenceEqual(expected) && FanProfileCodec.TryDecode(expanded, out _) &&
            ffs.SequenceEqual(AmiLzmaFfsEditor.RepackFinalGuidedSection(template, expected, token));
    }

    private static bool IsOtherFix(UefiDriverInfo driver) =>
        driver.FileGuid == NalexMonitor || (driver.FileGuid != FileGuid &&
            (driver.Name?.Contains("NalexHardwareMonitor", StringComparison.OrdinalIgnoreCase) == true ||
             driver.Name?.Contains("SmartFan", StringComparison.OrdinalIgnoreCase) == true));

    // These AMI GenericSio builds already record the SIO address and activation
    // registers for S3. Never assume that an arbitrary same-GUID build does so.
    private static bool SupportsS3(string hash) => hash is
        "F69B3898492032BDE5BA52A50084EE5140E603A3FD08B01663388AE8AD258569" or
        "CA039E89801C4C6ADB5684F76ED71F48C185F49AE6F4C54AFC149CA3BCEAADE7" or
        "4B79C8268C3ADF190A37F0CDED015CD72DDA412F9D7E018FDA0B98D3BAF5810F" or
        "ED1DA91B769D8052A4458915F8AC9294411F22B457578745E080795B83DCB614";

    private static bool HasNct5532D(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token)
    {
        const byte peim = 0x06;
        if (!AmiLzmaFfsEditor.TryLocateUniqueFile(source, image, SioPei, token, out var located) ||
            located.File.Type != peim) return false;
        var file = located.File;
        ReadOnlySpan<byte> stream = source.Slice(file.Offset, file.Size)[file.HeaderSize..];
        return AmiLzmaFfsEditor.TryReadSections(stream, out var sections, token) &&
            sections.Where(s => s.Type == UefiPiCode.SectionUserInterface).ToArray() is [var name] &&
            stream.Slice(name.Offset, name.Size)[name.HeaderSize..].SequenceEqual(ControllerName);
    }

    private static bool HasMonitor(ReadOnlySpan<byte> source, BiosImage image, CancellationToken token)
    {
        const byte freeform = 0x02;
        if (!AmiLzmaFfsEditor.TryLocateUniqueFile(source, image, BoardInfo, token, out var located) ||
            located.File.Type != freeform) return false;
        var file = located.File;
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(source.Slice(file.Offset, file.Size), token,
                out byte[] expanded, out _, out _, out _) ||
            !AmiLzmaFfsEditor.TryReadSections(expanded, out var sections, token) ||
            sections is not [{ Type: UefiPiCode.SectionFreeformSubtypeGuid } board]) return false;

        ReadOnlySpan<byte> data = expanded.AsSpan(board.Offset, board.Size)[board.HeaderSize..];
        return data.Length >= 16 && new Guid(data[..16]) == BoardInfoSection && HasMonitorTable(data[16..]);
    }

    internal static bool HasMonitorTable(ReadOnlySpan<byte> data)
    {
        // AMI X99 board information: one SIO at 2Eh, LDN B with a 0A20h
        // monitor and an active OEM handler. Preserve the entire table.
        int start = data.IndexOf("$SIODATA"u8);
        if (start < 0 || data.LastIndexOf("$SIODATA"u8) != start || data.Length - start < 12) return false;
        int size = BinaryPrimitives.ReadInt32LittleEndian(data[(start + 8)..]);
        if (size is not (0x124 or 0x144) || size > data.Length - start - 12) return false;
        ReadOnlySpan<byte> table = data.Slice(start, size + 12);
        ReadOnlySpan<byte> sio = [1, 0, 0, 0, 0x2e, 0, 0x2f, 0, 7, 0x30, 1, 0, 0x60, 0x61, 0x62, 0x63];
        ReadOnlySpan<byte> monitor = [0x0b, 0, 8, 0x0c, 1, 0, 0, 0x48, 0x48, 0x4d, 0x44,
            0, 0x20, 0x0a, 0x30, 0x0a, 0x10, 0x10, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0];
        return table[0x20..].StartsWith(sio) && table[0x10c..].StartsWith(monitor) &&
            table.IndexOf("HHMD"u8) == table.LastIndexOf("HHMD"u8);
    }

    /// <summary>Curve stored in the installed SmartFan module, if one was saved.</summary>
    public static bool TryReadCurve(byte[] source, BiosImage image, out FanCurve curve)
    {
        ArgumentNullException.ThrowIfNull(source);
        curve = null!;
        if (image.Personalization.SmartFan != SmartFanStatus.Installed ||
            image.UefiDrivers.Drivers.SingleOrDefault(d => d.FileGuid == FileGuid) is not { } installed ||
            installed.FileOffset < 0 || installed.FileOffset > source.Length - installed.FileSize)
            return false;
        ReadOnlySpan<byte> ffs = source.AsSpan(checked((int)installed.FileOffset), installed.FileSize);
        return AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(ffs, CancellationToken.None,
                out byte[] expanded, out _, out _, out _) &&
            FanProfileCodec.TryDecode(expanded, out curve);
    }

    public static async Task<BiosImage> SetCurveAsync(string sourcePath, string destinationPath,
        string expectedSha256, FanCurve curve, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(curve);
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSha256, OperationError.PersonalizationSourceChanged);
        BiosImage image = BiosImageLoader.Analyze(source, sourcePath, token);
        BiosImageLoader.EnsureValidBiosImage(image);
        if (image.Personalization.SmartFan != SmartFanStatus.Installed ||
            image.UefiDrivers.Drivers.SingleOrDefault(d => d.FileGuid == FileGuid) is not { } installed)
            throw new InvalidDataException(OperationError.PersonalizationUnsupported);

        ReadOnlySpan<byte> ffs = source.AsSpan(checked((int)installed.FileOffset), installed.FileSize);
        if (!AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(ffs, token, out byte[] expanded, out _, out _, out _) ||
            !FanProfileCodec.TryEncode(curve, expanded) ||
            !FanProfileCodec.TryDecode(expanded, out FanCurve expectedCurve))
            throw new InvalidDataException(OperationError.PersonalizationUnsupported);

        byte[] customized = AmiLzmaFfsEditor.RepackFinalGuidedSection(ffs, expanded, token);
        byte[] output = source;
        if (!customized.AsSpan().SequenceEqual(ffs))
        {
            var driver = new EmbeddedTurboDriver(FileGuid, customized, SioDxe);
            TurboCheckDriverPlan plan = driver.Plan(source, image, TurboCheckDriverRequest.EnsureCurrent, token,
                preferNested: false);
            if (!plan.CanExecute || plan.Mutation != TurboCheckDriverMutation.Update)
                throw new InvalidDataException(OperationError.PersonalizationUnsupported);
            output = driver.Apply(source, plan, token);
        }

        BiosImage updated = BiosImageLoader.Analyze(output, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(updated);
        if (!TryReadCurve(output, updated, out FanCurve actual) ||
            actual.CriticalTemperature != expectedCurve.CriticalTemperature ||
            !actual.Points.SequenceEqual(expectedCurve.Points))
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, output, token);
        return updated;
    }

    public static async Task<BiosImage> SetInstalledAsync(string sourcePath, string destinationPath,
        string expectedSha256, bool install, CancellationToken token = default)
    {
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSha256, OperationError.PersonalizationSourceChanged);
        BiosImage image = BiosImageLoader.Analyze(source, sourcePath, token);
        BiosImageLoader.EnsureValidBiosImage(image);
        SmartFanStatus expected = install ? SmartFanStatus.Available : SmartFanStatus.Installed;
        if (image.Personalization.SmartFan != expected)
            throw new InvalidDataException(OperationError.PersonalizationUnsupported);

        var request = install ? TurboCheckDriverRequest.EnsureCurrent : TurboCheckDriverRequest.Remove;
        bool nested = image.NestedTurboDxe?.Drivers.Drivers.Any(driver => driver.FileGuid == FileGuid) == true;
        TurboCheckDriverPlan plan = Driver.Plan(source, image, request, token, preferNested: nested);
        if (!plan.CanExecute || plan.Mutation != (install ? TurboCheckDriverMutation.Install : TurboCheckDriverMutation.Remove))
            throw new InvalidDataException(install ? OperationError.PersonalizationSpace : OperationError.PersonalizationUnsupported);

        byte[] output = Driver.Apply(source, plan, token);
        BiosImage updated = BiosImageLoader.Analyze(output, Path.GetFullPath(destinationPath), token);
        BiosImageLoader.EnsureValidBiosImage(updated);
        if (install ? updated.Personalization.SmartFan != SmartFanStatus.Installed : Driver.InstalledCopies(updated) != 0)
            throw new InvalidDataException(OperationError.PersonalizationOutputInvalid);
        await FirmwareMutationFileIo.WriteNewVerifiedImageAsync(destinationPath, output, token);
        return updated;
    }
}
