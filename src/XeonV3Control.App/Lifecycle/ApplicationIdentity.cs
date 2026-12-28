namespace XeonV3Control.App;

internal static class ApplicationIdentity
{
    internal const string ProductId = "XeonV3Control2";
    internal const string DisplayName = "XeonV3Control2";
    internal const string GitHubUrl = "https://github.com/SlimRG/XeonV3Control2";
    internal const string TelegramContactUrl = "https://t.me/SlimRG";
    internal const string TelegramSupportUrl = "https://t.me/XeonV3Control2";
    internal const string MainInstanceKey = ProductId + ".MainInstance";
    internal const string SettingsRegistryPath = @"Software\" + ProductId;
    internal const string CrashReportFileName = "error.txt";
    internal const string TransientRootDirectoryName = ProductId + ".Transient";
    internal const string TemporarySessionPrefix = "session-";
    internal const string TemporaryLogFileName = "log.txt";
    internal const string TemporaryWindowIconFileName = "window-icon.ico";
    internal const string TemporarySessionLockFileName = ".session.lock";
    internal const string TemporaryBiosExtension = ".bin";
    internal const string SystemDumpArtifactPrefix = "system-bios";
    internal const string SecureBootRepairedArtifactPrefix = "secureboot-repaired";
    internal const string CpuPatchRemovedArtifactPrefix = "cpu-patch-removed";
    internal const string ForeignUnlockRemovedArtifactPrefix = "foreign-unlock-removed";
    internal const string UefiDriverUpdatedArtifactPrefix = "uefi-driver-updated";
    internal const string IntelEngineUpdatedArtifactPrefix = "intel-engine-updated";
    internal const string IntelEngineCleanedArtifactPrefix = "intel-engine-cleaned";
    internal const string PackageImportArtifactPrefix = "package-bios";
    internal const string BeeperDisabledArtifactPrefix = "beeper-disabled";
    internal const string BeeperEnabledArtifactPrefix = "beeper-enabled";
    internal const string StartupLogoArtifactPrefix = "startup-logo";
    internal const string TurboCheckInstalledArtifactPrefix = "turbo-check-installed";
    internal const string TurboCheckUpdatedArtifactPrefix = "turbo-check-updated";
    internal const string TurboBoostPreparedArtifactPrefix = "turbo-boost-prepared";
    internal const string NumaTopologyProfileArtifactPrefix = "numa-topology-profile";
    internal const string RamTimingUnlockArtifactPrefix = "ram-timing-unlock";
    internal const string TurboBoostUnlockArtifactPrefix = "turbo-boost-unlock";
    internal const string TurboCheckRemovedArtifactPrefix = "turbo-check-removed";
    internal const string SpiReadSemaphoreName = @"Global\" + ProductId + ".SpiRead";
    internal const string DriverServicePrefix = "XeonV3Bios_";
}
