namespace XeonV3Control.Core;

public static class TurboBoostUnlockImageUpdater
{
    // Stable FFS identity across releases. Keep in sync with UNLOCK_GUID in build_driver.py.
    public static readonly Guid FileGuid = new("11a1ef73-78b8-45db-828b-fd01667e7e46");
    internal const string Family = "SlimRG TurboBoost Unlock";
    public const string PreparationRequired = "TurboBoostUnlockPreparationRequired";
    public const string ModuleConflict = "TurboBoostUnlockModuleConflict";

    // Boot-only v.09 found as an added FFS in X9F8P012. See UnlockHistory.md.
    private const string LegacyV09BootOnlyFfsSha256 = "951FAC53BA9D1A7B4351CF5728405083D70C5EC46C6F060FBB0BC7EB6A987705";

    internal static readonly EmbeddedTurboDriver Driver = new(
        FileGuid, "Firmware.TurboUnlock", "XeonV3TurboUnlock.ffs", TurboCheckDriverImageUpdater.FileGuid);

    private static readonly Guid CpuMpDxe = new("40beab40-cece-4909-b133-20a413ae19e9");
    private static readonly Guid PiSmmCpuDxeSmm = new("a3ff0ef5-0c28-42f5-b544-8c7de1e80014");
    private static readonly Guid PcdDxe = new("80cf7257-87ab-47f9-a3fe-d50b76d89541");

    // v.24 and v.25 are recognized by fingerprint. These older templates cover the former S3 variants.
    private static readonly EmbeddedTurboDriver[][] PreviousProfileTemplates =
    [
        [new EmbeddedTurboDriver(FileGuid, "Firmware.TurboUnlock", "XeonV3TurboUnlock.v16.ffs")],
        [new EmbeddedTurboDriver(FileGuid, "Firmware.TurboUnlock", "XeonV3TurboUnlock.v15.ffs")],
        [new EmbeddedTurboDriver(FileGuid, "Firmware.TurboUnlock", "XeonV3TurboUnlock.v14.ffs")],
        .. new[] { "v13", "v12", "v11", "v10", "v09" }.Select(version =>
            new[] { "XeonV3TurboUnlock", "XeonV3TurboUnlockS3_1C", "XeonV3TurboUnlockS3_1B", "XeonV3TurboUnlockS3_11" }
                .Select(name => new EmbeddedTurboDriver(FileGuid, "Firmware.TurboUnlock", $"{name}.{version}.ffs"))
                .ToArray())
    ];

    private readonly record struct InstalledProfile(bool SupportsS3, bool IsCurrent, UndervoltProfile Profile,
        bool PowerCut = false, uint Vccin = 0, TurboBootAppearance? Appearance = null,
        byte TStates = 0, byte PowerTechnology = 0, TurboPowerLimits PowerLimits = default);

    private static string ProfileMarker(InstalledProfile profile) =>
        $"UVCFG:{(profile.SupportsS3 ? "1" : "0")}:{(profile.IsCurrent ? "1" : "0")}:{Convert.ToHexString(profile.Profile.ToBytes())}" +
        $":{(profile.PowerCut ? "1" : "0")}:{profile.Vccin:X}" +
        (profile.Appearance is { } mode
            ? $":{(mode.Compact ? "1" : "0")}:{mode.Seconds:X}:{profile.TStates:X}:{profile.PowerTechnology:X}" +
              (profile.PowerLimits == default ? string.Empty : $":{profile.PowerLimits.Pl1Watts:X}:{profile.PowerLimits.Pl2Watts:X}")
            : string.Empty);

    internal static string? RecognizeProfile(ReadOnlySpan<byte> ffs, CancellationToken token)
    {
        if (UndervoltFfsProfile.TryRecognize(ffs, Driver.TemplateBytes, token, out UndervoltProfile current,
                out bool currentCut, out uint currentVccin, out TurboBootAppearance display, out var policy,
                out var powerLimits))
            return ProfileMarker(new(true, true, current, currentCut, currentVccin, display,
                policy.TStates, policy.PowerTechnology, powerLimits));
        if (UndervoltFfsProfile.TryRecognizePreviousFingerprint(ffs, token, out UndervoltProfile previous,
                out bool cut, out uint setpoint, out TurboBootAppearance previousDisplay, out var previousPolicy,
                out TurboPowerLimits previousPowerLimits))
            return ProfileMarker(new(true, false, previous, cut, setpoint, previousDisplay,
                previousPolicy.TStates, previousPolicy.PowerTechnology, previousPowerLimits));

        for (int generation = 0; generation < PreviousProfileTemplates.Length; generation++)
        {
            // v.11 already reserved the former System Agent field.
            bool legacy = generation >= 6;
            EmbeddedTurboDriver[] templates = PreviousProfileTemplates[generation];
            for (int index = 0; index < templates.Length; index++)
            {
                if (UndervoltFfsProfile.TryRecognize(ffs, templates[index].TemplateBytes, token, out UndervoltProfile profile,
                        allowLegacyOptions: true, legacySystemAgent: legacy))
                {
                    if (legacy && Enumerable.Range(0, profile.Count).All(package =>
                        profile.Entry(package) is { CoreMv: 0, CacheMv: 0 }))
                        profile = UndervoltProfile.Disabled;
                    return ProfileMarker(new(templates.Length == 1 || index > 0, false, profile));
                }
            }
        }
        return null;
    }

    private static bool TryGetProfile(BiosImage image, string hash, out InstalledProfile profile)
    {
        profile = default;
        foreach (var finding in image.TurboBoostUnlock.Findings.Concat(image.NestedTurboDxe?.Unlock.Findings ?? []))
        {
            if (finding.FileGuid != FileGuid || finding.Sha256 != hash || finding.Family != Family ||
                finding.Evidence != TurboBoostUnlockEvidenceKind.ExactFfsIdentity) continue;
            foreach (string marker in finding.MarkerHits)
            {
                string[] parts = marker.Split(':');
                if (parts.Length is not (4 or 6 or 8 or 10 or 12) || parts[0] != "UVCFG" || parts[1] is not ("0" or "1") ||
                    parts[2] is not ("0" or "1") || parts[3].Length != UndervoltProfile.ByteSize * 2)
                    continue;
                UndervoltProfile value;
                try { if (!UndervoltProfile.TryParse(Convert.FromHexString(parts[3]), out value)) continue; }
                catch (FormatException) { continue; }
                const System.Globalization.NumberStyles hex = System.Globalization.NumberStyles.AllowHexSpecifier;
                uint setpoint = 0;
                bool cut = parts.Length >= 6 && parts[4] == "1";
                if (parts.Length >= 6 && (parts[4] is not ("0" or "1") ||
                    !uint.TryParse(parts[5], hex, null, out setpoint) ||
                    (cut ? setpoint is < UndervoltVccin.Minimum or > UndervoltVccin.Maximum : setpoint != 0)))
                    continue;
                TurboBootAppearance appearance = TurboBootAppearance.Default;
                if (parts.Length >= 8 && (parts[6] is not ("0" or "1") ||
                    !byte.TryParse(parts[7], hex, null, out byte seconds) ||
                    !TurboBootAppearance.TryRead((byte)(parts[6][0] - '0'), seconds, out appearance)))
                    continue;
                byte tStates = 0, powerTechnology = 0;
                if (parts.Length >= 10 &&
                    (!byte.TryParse(parts[8], hex, null, out tStates) || tStates > 2 ||
                     !byte.TryParse(parts[9], hex, null, out powerTechnology) || powerTechnology > 3))
                    continue;
                TurboPowerLimits limits = default;
                if (parts.Length == 12 &&
                    (!ushort.TryParse(parts[10], hex, null, out ushort pl1) ||
                     !ushort.TryParse(parts[11], hex, null, out ushort pl2) ||
                     !(limits = new(pl1, pl2)).IsCompletePair)) continue;
                profile = new(parts[1] == "1", parts[2] == "1", value, cut, setpoint, appearance,
                    tStates, powerTechnology, limits);
                return true;
            }
        }
        return false;
    }

    public static UndervoltProfile? InstalledUndervolt(BiosImage image)
    {
        if (Driver.InstalledCopies(image) != 1) return null;
        string hash = EmbeddedTurboDriver.AllDrivers(image).Single(d => d.FileGuid == FileGuid).Sha256;
        if (TryGetProfile(image, hash, out InstalledProfile profile)) return profile.Profile;
        return MatchesTemplate(FileGuid, hash) ? UndervoltProfile.Disabled : null;
    }

    public static bool IsInstalled(BiosImage image)
    {
        if (Driver.AnalysisHasCurrentInstallation(image)) return true;
        if (Driver.InstalledCopies(image) != 1) return false;
        UefiDriverInfo installed = EmbeddedTurboDriver.AllDrivers(image).Single(d => d.FileGuid == FileGuid);
        return Driver.IsAtSupportedLocation(image, installed) &&
            TryGetProfile(image, installed.Sha256, out InstalledProfile profile) && profile.IsCurrent;
    }

    public static bool? InstalledDriverSupportsS3(BiosImage image)
    {
        if (Driver.InstalledCopies(image) != 1) return null;
        string hash = EmbeddedTurboDriver.AllDrivers(image).Single(d => d.FileGuid == FileGuid).Sha256;
        return TryGetInstallSettings(image, hash, out InstalledProfile profile) ? profile.SupportsS3 : null;
    }

    private static InstalledProfile? SingleProfile(BiosImage image)
    {
        if (Driver.InstalledCopies(image) != 1) return null;
        string hash = EmbeddedTurboDriver.AllDrivers(image).Single(d => d.FileGuid == FileGuid).Sha256;
        return TryGetInstallSettings(image, hash, out InstalledProfile profile) ? profile : null;
    }

    public static bool? InstalledBugFivrConfigured(BiosImage image) =>
        SingleProfile(image) is { } settings && (settings.IsCurrent || settings.Appearance.HasValue)
            ? settings.PowerCut : null;

    public static uint? InstalledVccin(BiosImage image) =>
        SingleProfile(image) is { PowerCut: true } settings ? settings.Vccin : null;

    public static TurboBootAppearance? InstalledBootAppearance(BiosImage image) =>
        SingleProfile(image)?.Appearance;

    internal static TurboPowerLimits InstalledPowerLimits(BiosImage image) =>
        SingleProfile(image)?.PowerLimits ?? default;

    public static string? InstalledDriverVersion(BiosImage image)
    {
        if (Driver.InstalledCopies(image) != 1) return null;
        UefiDriverInfo driver = EmbeddedTurboDriver.AllDrivers(image).Single(d => d.FileGuid == FileGuid);
        return TryGetInstallSettings(image, driver.Sha256, out _) ? driver.Version : null;
    }

    private static bool TryGetInstallSettings(BiosImage image, string hash, out InstalledProfile profile)
    {
        if (TryGetProfile(image, hash, out profile)) return true;
        if (Driver.MatchesTemplate(FileGuid, hash))
        {
            profile = new(true, true, UndervoltProfile.Disabled, Appearance: TurboBootAppearance.Default);
            return true;
        }
        if (hash == LegacyV09BootOnlyFfsSha256)
        {
            profile = new(false, false, UndervoltProfile.Disabled);
            return true;
        }

        foreach (EmbeddedTurboDriver[] generation in PreviousProfileTemplates)
        {
            for (int index = 0; index < generation.Length; index++)
            {
                if (!generation[index].MatchesTemplate(FileGuid, hash)) continue;
                profile = new(generation.Length == 1 || index > 0, false, UndervoltProfile.Disabled);
                return true;
            }
        }

        return false;
    }

    public static bool CanUpdate(BiosImage image) => InstalledUnlockCopies(image) > 0 &&
        !HasModuleConflict(image) && !IsInstalled(image);

    internal static bool MatchesTemplate(Guid guid, string hash) => guid == FileGuid &&
        (Driver.MatchesTemplate(guid, hash) ||
            PreviousProfileTemplates.Any(generation => generation.Any(template => template.MatchesTemplate(guid, hash))) ||
            hash is 
                LegacyV09BootOnlyFfsSha256 or
                // v.08, both erase polarities.
                "CD091E6E0210EBF4CFBF6307386F846A9AFCDFBB62C180C491D479356C9113A0" or
                "03683DADC3606A3D2A14D0D07481FCC0013F6C2EFA2B283E2202611869204CAC" or
                "B213E4157418D2AD30EB471986CCA53FF977BD8B7D3882EFDE9B9E59ED8C4A61" or
                "C3695126130DA5C74C9AAC514E8F3B74797B871EC6D4619942B9DB0CE28FF867" or
                "CFE91117C93BC02AB75B04E26A52D48F55BF8D1B23735316B4C37A9F9F9882E4" or
                "45BF8064BE1C650EE75EB772255F273C03CF9CBAEEBF7F723E52FCC7AE9E4CCC" or
                "E2B73B689A7389DCE355C3022A07DFF79E6EDB437C90BE0A86905B24BBEFCF40" or
                "A7AAD2D5C7F4D3CF48A1691E8D1FF69D032EF83B29953D0EC6CFAFA95F7386A9" or
                // v000005 XeonV3TurboUnlock.ffs, both erase polarities.
                "B448D3BD7C045F427E67B94E39A094DC3B449FDF7B97877DEA5DF393C13EF35D" or
                "5165A7A4122479A9765036A8C1045D894519F3B7F426B05FCF1A56C418190EAC" or
                // v000005 XeonV3TurboUnlockS3_11.ffs, both erase polarities.
                "3218B2B7DC34A2AE12E91B8F2BAEBB553AFA00161E2B0BB0D6BB2889349E2F19" or
                "4D70F8FEBD824235B82F1B7DC12088D0D12AF0D259A3E2A5F7281204640A40C9" or
                // v000005 XeonV3TurboUnlockS3_1B.ffs, both erase polarities.
                "565D8AC393E0A58F0AA69188D7A1AA455F063E17AABA3916AACBB493B3DC853F" or
                "7AC6FA84192F3451D5AF2F547574D65859C7CA6398A83EC7546CF07187FE5F8C" or
                // v000005 XeonV3TurboUnlockS3_1C.ffs, both erase polarities.
                "90CD56C8B6D8C9694D8ADF46E641A4F8EFD1AD48D6F6BDC5EE358572105FE9F1" or
                "2C77AD19DF807982E805198F28C8CBE89B87ED3C2BA32933D4D618A0E4A151E7" or
               "2004962DC28EA542A42077B01256B81B6FA8346137AC1AB0F7C04322707811BD" or
                "9431C7698028B77BDC817E068A8E1164FA9B64BC6757563F439111AFDE276747" or
                // v000004 XeonV3TurboUnlock.ffs, both erase polarities.
                "6C02082D01C4215D2721E7848B161AC5C14462DDBE1C8B918261A2C00F9CC506" or
                "F18AF90CF787D14747015BFEFC443FB77015015A6C97D85056123109A0E0A3F5" or
                // v000004 XeonV3TurboUnlockS3_11.ffs, both erase polarities.
                "422424842CD531C676179985D37AF6139F6D1FF899606FB66167C78F01442B91" or
                "408D63C340D367A529280B01D367EAF63C6E26E53F26C24ADB62ACB226D1E3BA" or
                // v000004 XeonV3TurboUnlockS3_1B.ffs, both erase polarities.
                "B612F306462A2E90729667528B0425ACEDEB9DBCC81D21F905105F577C50B3A8" or
                "A4650EB36D65F62D76124FBD65337D50DF2F6228D0CFA8EDF695180071B946C1" or
                // v000004 XeonV3TurboUnlockS3_1C.ffs, both erase polarities.
                "20FFD222F0A5F91CF5107FD46C1CE2F3DFE95B5C8184227DF43ED05841DA903B" or
                "6C75171EDDF7254E54305E8A799C512895016330EC15D7BC1FA596FE6DA001C9" or
                // Previous generic build, in both erase polarities.
                "AC3BAE418DCB938C35A45F68D6E337E8BBEC2772F8EC915996A5887F75684C39" or
                "DF2B3A639FDF48F83FB5DE28A6EC2CB0AC1780866DBC52A5D1D91F7105191DFA" or
                // v.05 S3 builds, in both firmware volume erase polarities.
                "B012A62C8D047B9E329DBECC443424B2A93BAE601D69A42C9CDDBC5325B3AE49" or
                "75A0FCB05235DEB7278E4E3B0EB9FDB68229F22C7D97DC0CA90316F65A795E28" or
                "3D5CA127043F3CB67C2516406D29FFEBA5C9FA3F052E263BBA3E453EDA07EB36" or
                "069CEF38481CBD28AF87012CA114A87703C6BBAD55A8B6FBB168A6C309281E7B" or
                "AE03D022B7041651E0CC3ED69E9C848C14E41B1757624F4D406D30039398439C" or
                "61020972CCE975E21C65C2ECEFFB57EDD66F0673C44B335DED69E5B34A18CA69" or
                // Previous S3 builds, in both firmware volume erase polarities.
                "8BF83D0E378D761C361C4B513BF3F240066BBEDC68309F9142B0B8B6F08AB5B4" or
                "1E9DF9D6101EB992EA7F7D26FB71E9F1A5BD0A8E7C8DDEB25094CB842B8E51DB" or
                "64FA21868376DE082767182BEEEC811D502A258C3AE6B969064B13BE3C1CC8E7" or
                "6A46A4085F207BDE7DE2CFDB7FFE57D787E4A12702D86F4F8122778220A0477B" or
                "10C873F685FDFC834C61074B6557A0BCD9F2ACA4C6B8D413CEC4D057D25ECD64" or
                "CACCE627D326872E900BACBE9ACCEDBF6F42D6B3B442117287F61AD79E3E53B6" or
                "ABCB68DE5B6D59FB47DBF706FC10F495F70FB8D88E8793403BB71BBB8C9A0C49" or
                "F299F8719D14BC7B169A7D8E8DC459E074930DC6AC68045F14514DFA4930D2EA" or
                "1E9B391CDE968F04CDA7F5C38FD3D1BDF49E3F56E8D5ACF9308A111B32A31442" or
                "4CA0810488E002F045D18A5FC457DDB04D47FA3027B200A62AB72A448D12A161" or
                "11A9B3E904F4B684652ECBAF54E5F2B913C899301B40B8CAA24C265D5D548B00" or
                "32BEF0A38684EC7496694FBB0158F99BFB9157D04C9FF539F152CCCDA422EFB5" or
                // v.03, including the generic driver.
                "1091EC9C1D250493C43DCEF53052C0E05757921E00765FD3EB3E29BA7DC421ED" or
                "37735C98107BF94F54315ABE315E2E0E1DFD33CA33B5A96533518AAB1FAF3174" or
                "4D6822375999BFF9698FB398AE5ADE29E58F84B7F2EE22F6208584FD91EA1E36" or
                "A135FD933B5605B131ED94F9A36CED593D224D879D05CA27C8465550B5AD596C" or
                "556A18B91609B3879958AD42D4B18EFA168AE2366DEC7480DEAADAFCE728BE58" or
                "F70453403DEDF895597D9C2066D582281CD53C723F08030B6D15E9AAA974FA7D" or
                "852CEBA1EE8408EC40A96475E0363189553D43BFD0404B0CEC10110268D6BED6" or
                "64FC52AC8A69EEC6C14BAA2804CDF6E098120BA18E18D80D31AA84E6B6EAA692");

    // Static evidence for the UI. The driver verifies the actual S3 tables at boot.
    public static bool HasS3ResumeProfile(BiosImage image)
    {
        if (image.UefiDrivers.Incomplete || image.NestedTurboDxe is { Incomplete: true }) return false;

        IReadOnlyList<UefiDriverInfo> drivers = image.NestedTurboDxe?.Drivers.Drivers ?? image.UefiDrivers.Drivers;
        return GetUniqueDriverHash(drivers, CpuMpDxe) is not null &&
            GetUniqueDriverHash(drivers, PiSmmCpuDxeSmm) is not null &&
            GetUniqueDriverHash(drivers, PcdDxe) is not null;
    }

    private static string? GetUniqueDriverHash(IReadOnlyList<UefiDriverInfo> drivers, Guid guid)
    {
        string? found = null;
        foreach (UefiDriverInfo item in drivers)
        {
            if (item.FileGuid != guid)
            {
                continue;
            }
            if (found is not null)
            {
                return null;
            }
            found = item.Sha256;
        }
        return found;
    }

    public static int InstalledUnlockCopies(BiosImage image) => Driver.InstalledCopies(image);

    public static bool HasModuleConflict(BiosImage image) =>
        image.TurboS3Resume == TurboS3ResumeState.Conflict || HasForeignUnlockModule(image) ||
        InstalledUnlockCopies(image) > 1 && !CanConsolidateCopies(image);

    private static bool CanConsolidateCopies(BiosImage image)
    {
        if (image.NestedTurboDxe is not null || !CanRemove(image)) return false;
        string[] hashes = image.UefiDrivers.Drivers.Where(driver => driver.FileGuid == FileGuid)
            .Select(driver => driver.Sha256).Distinct(StringComparer.Ordinal).ToArray();
        if (hashes.Length < 2) return hashes.Length == 1;
        // CanRemove already verified ownership. A recognized template without a profile uses defaults.
        TryGetProfile(image, hashes[0], out InstalledProfile first);
        // Appearance describes the boot display, not the executable identity.
        InstalledProfile expected = first with { SupportsS3 = false, IsCurrent = false, Appearance = default };
        foreach (string hash in hashes.AsSpan(1))
        {
            TryGetProfile(image, hash, out InstalledProfile other);
            if ((other with { SupportsS3 = false, IsCurrent = false, Appearance = default }) != expected) return false;
        }
        return true;
    }

    public static bool HasForeignUnlockModule(BiosImage image) =>
        image.TurboBoostUnlock.Modules.Concat(image.NestedTurboDxe?.Unlock.Modules ?? [])
            .Any(module => !IsOwned(image, module.FileGuid, module.FfsSha256)) ||
        EmbeddedTurboDriver.AllDrivers(image)
            .Any(driver => driver.FileGuid == FileGuid && !IsOwned(image, FileGuid, driver.Sha256));

    // Each foreign FFS is deleted only through the reauthorizing executor, which supports an
    // in-place PI state transition of a top-level file. Anything else remains and still blocks.
    private static (byte[] Source, BiosImage Image) RemoveForeignUnlockModules(
        byte[] source, BiosImage image, CancellationToken token)
    {
        for (int round = 0; round < 16; round++)
        {
            TurboBoostUnlockModule? next = image.TurboBoostUnlock.ForeignUnlockModules
                .FirstOrDefault(item => item.RemovalPlan.CanExecute);
            if (next is null)
            {
                break;
            }
            byte[] removed = TurboBoostForeignUnlockImageUpdater.RemoveInjectedFfs(source, next.RemovalPlan, token);
            if (removed.AsSpan().SequenceEqual(source))
            {
                break;
            }
            source = removed;
            image = BiosImageLoader.Analyze(source, cancellationToken: token);
            BiosImageLoader.EnsureValidBiosImage(image);
        }
        return (source, image);
    }

    private static bool IsOwned(BiosImage image, Guid guid, string hash) => guid == FileGuid &&
        (MatchesTemplate(guid, hash) || TryGetProfile(image, hash, out _));

    public static bool CanRemove(BiosImage image) =>
        image.TurboS3Resume != TurboS3ResumeState.Conflict &&
        !image.UefiDrivers.Incomplete && !image.TurboBoostUnlock.Incomplete &&
        image.NestedTurboDxe is not { Incomplete: true } &&
        InstalledUnlockCopies(image) > 0 &&
        (image.NestedTurboDxe is null ||
            InstalledUnlockCopies(image) == 1 && TurboCheckDriverImageUpdater.InstalledCopies(image) == 1 &&
            image.NestedTurboDxe.Drivers.Drivers.Any(driver => driver.FileGuid == FileGuid) &&
            image.NestedTurboDxe.Drivers.Drivers.Any(driver => driver.FileGuid == TurboCheckDriverImageUpdater.FileGuid)) &&
        EmbeddedTurboDriver.AllDrivers(image).Where(driver => driver.FileGuid == FileGuid)
            .All(driver => IsOwned(image, FileGuid, driver.Sha256));

    public static Task<BiosImage> InstallFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256, CancellationToken token = default,
        byte tStates = 0, byte powerTechnology = 0) =>
        EnsureCurrentFileAsync(sourcePath, destinationPath, expectedSourceSha256, null, false, token,
            tStates, powerTechnology);

    public static Task<BiosImage> InstallFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256, UndervoltProfile profile,
        CancellationToken token = default) =>
        InstallFileAsync(sourcePath, destinationPath, expectedSourceSha256, profile, false, 0, token);

    public static Task<BiosImage> InstallFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256, UndervoltProfile profile,
        bool powerCut, uint vccin, CancellationToken token = default, TurboBootAppearance? appearance = null)
    {
        if (appearance is { IsValid: false }) throw new ArgumentOutOfRangeException(nameof(appearance));
        if (!profile.IsValid) throw new ArgumentOutOfRangeException(nameof(profile));
        if (!powerCut && vccin != 0) throw new ArgumentOutOfRangeException(nameof(vccin));
        if (powerCut && vccin is < UndervoltVccin.Minimum or > UndervoltVccin.Maximum)
            throw new ArgumentOutOfRangeException(nameof(vccin));
        return EnsureCurrentFileAsync(sourcePath, destinationPath, expectedSourceSha256,
            new InstalledProfile(true, true, profile, powerCut, vccin, appearance), false, token);
    }

    /// <summary>
    /// Installs or updates the driver after deleting verified foreign unlock FFS modules.
    /// Each deletion is reauthorized from the exact bytes by the foreign-removal executor.
    /// </summary>
    public static Task<BiosImage> InstallReplacingForeignFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256,
        UndervoltProfile profile, CancellationToken token = default)
    {
        if (!profile.IsValid) throw new ArgumentOutOfRangeException(nameof(profile));
        return EnsureCurrentFileAsync(sourcePath, destinationPath, expectedSourceSha256,
            new InstalledProfile(true, true, profile, false, 0, null), true, token);
    }

    private static async Task<BiosImage> EnsureCurrentFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256,
        InstalledProfile? requestedSettings, bool removeForeignUnlock, CancellationToken token,
        byte tStates = 0, byte powerTechnology = 0)
    {
        if (tStates > 2) throw new ArgumentOutOfRangeException(nameof(tStates));
        if (powerTechnology > 3) throw new ArgumentOutOfRangeException(nameof(powerTechnology));
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, TurboCheckDriverReason.SourceChanged);
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        if (!TurboBoostSetupImageUpdater.IsPrepared(image))
        {
            throw new InvalidDataException(PreparationRequired);
        }
        if (removeForeignUnlock)
        {
            (source, image) = RemoveForeignUnlockModules(source, image, token);
        }
        (byte[] output, _) = EnsureCurrentImage(source, image, requestedSettings, token, tStates, powerTechnology);
        return await EmbeddedTurboDriver.CommitAsync(destinationPath, output, token);
    }

    internal static (byte[] Bytes, BiosImage Image) SynchronizePowerLimits(byte[] source, BiosImage image,
        CancellationToken token) => InstalledUnlockCopies(image) == 0
            ? (source, image)
            : EnsureCurrentImage(source, image, null, token, synchronizePower: true);

    private static (byte[] Bytes, BiosImage Image) EnsureCurrentImage(byte[] source, BiosImage image,
        InstalledProfile? requestedSettings, CancellationToken token, byte tStates = 0, byte powerTechnology = 0,
        bool synchronizePower = false)
    {
        if (HasModuleConflict(image))
        {
            throw new InvalidDataException(ModuleConflict);
        }

        EmbeddedTurboDriver driver = Driver;
        bool overrideCpuPolicy = tStates != 0 || powerTechnology != 0;
        if (requestedSettings is null && !overrideCpuPolicy && !synchronizePower && IsInstalled(image))
            throw new InvalidDataException(TurboCheckDriverReason.AlreadyCurrent);
        // Multiple copies reach this path only if their bytes or supported settings agree.
        UefiDriverInfo? installed = EmbeddedTurboDriver.AllDrivers(image).FirstOrDefault(item => item.FileGuid == FileGuid);
        if (installed is not null && TryGetInstallSettings(image, installed.Sha256, out InstalledProfile previous))
        {
            requestedSettings = requestedSettings is { } requested
                ? requested with
                {
                    Appearance = requested.Appearance ?? previous.Appearance,
                    TStates = previous.TStates,
                    PowerTechnology = previous.PowerTechnology,
                    PowerLimits = previous.PowerLimits
                }
                : previous;
        }
        if (overrideCpuPolicy)
        {
            InstalledProfile settings = requestedSettings ?? new(true, true, UndervoltProfile.Disabled);
            requestedSettings = settings with
            {
                TStates = tStates,
                PowerTechnology = powerTechnology
            };
        }
        if (image.SetupPowerLimits is { IsCompletePair: true } defaults && defaults != default &&
            (synchronizePower || defaults != TurboPowerLimits.UnlockDefaults ||
             (requestedSettings?.PowerLimits ?? default) != default))
        {
            InstalledProfile settings = requestedSettings ?? new(true, true, UndervoltProfile.Disabled);
            requestedSettings = settings with { PowerLimits = defaults };
        }
        if (requestedSettings is { } settingsToApply)
        {
            byte[] customized = UndervoltFfsProfile.Customize(driver.TemplateBytes, settingsToApply.Profile,
                settingsToApply.PowerCut, settingsToApply.Vccin, token, settingsToApply.Appearance,
                settingsToApply.TStates, settingsToApply.PowerTechnology, settingsToApply.PowerLimits);
            if (!ReferenceEquals(customized, driver.TemplateBytes))
                driver = new EmbeddedTurboDriver(FileGuid, customized, TurboCheckDriverImageUpdater.FileGuid);
        }

        if (InstalledUnlockCopies(image) > 1)
        {
            source = Driver.RemoveOwnedCopies(source, image, token);
            image = BiosImageLoader.Analyze(source, cancellationToken: token);
        }
        TurboCheckDriverPlan plan = driver.Plan(source, image, TurboCheckDriverRequest.EnsureCurrent, token);
        byte[] output;
        if (plan.CanExecute && plan.Mutation is (TurboCheckDriverMutation.Install or TurboCheckDriverMutation.Update))
        {
            output = driver.Apply(source, plan, token);
        }
        else if (synchronizePower && plan.Reason == TurboCheckDriverReason.AlreadyCurrent)
        {
            output = source.ToArray();
        }
        else
        {
            throw new InvalidDataException(plan.Reason);
        }
        TurboPowerLimits powerLimits = requestedSettings?.PowerLimits ?? default;
        UndervoltProfile offsets = requestedSettings?.Profile ?? default;
        TurboS3ResumeImageUpdater.Synchronize(image, output, offsets, allowInstall: true, powerLimits: powerLimits);
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        if (powerLimits != default && InstalledPowerLimits(result) != powerLimits)
            throw new InvalidDataException(TurboCheckDriverReason.OutputInvalid);
        TurboBoostSetupImageUpdater.ValidatePreparationStage(source, image, output, result);
        return (output, result);
    }

    public static async Task<BiosImage> RemoveFileAsync(
        string sourcePath, string destinationPath, string expectedSourceSha256, CancellationToken token = default)
    {
        byte[] source = await FirmwareMutationFileIo.ReadImageAsync(sourcePath, token);
        FirmwareMutationFileIo.VerifySha256(source, expectedSourceSha256, TurboCheckDriverReason.SourceChanged);
        BiosImage image = BiosImageLoader.Analyze(source, cancellationToken: token);
        BiosImageLoader.EnsureValidBiosImage(image);
        if (Driver.InstalledCopies(image) == 0)
        {
            throw new InvalidDataException(TurboCheckDriverReason.NotInstalled);
        }
        if (!CanRemove(image))
        {
            throw new InvalidDataException(ModuleConflict);
        }
        byte[] output = Driver.RemoveOwnedCopies(source, image, token);
        TurboS3ResumeImageUpdater.Synchronize(image, output, default);
        BiosImage result = BiosImageLoader.Analyze(output, cancellationToken: token);
        TurboBoostSetupImageUpdater.ValidatePreparationStage(source, image, output, result);
        return await EmbeddedTurboDriver.CommitAsync(destinationPath, output, token);
    }
}
