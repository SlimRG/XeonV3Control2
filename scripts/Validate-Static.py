#!/usr/bin/env python3
from __future__ import annotations

import json
import hashlib
import re
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def require(condition: bool, message: str) -> None:
    if not condition:
        raise SystemExit(f"STATIC VALIDATION FAILED: {message}")

def read(rel: str) -> str:
    return (ROOT / rel).read_text(encoding="utf-8")

# Localization: exact key-set parity and valid JSON.
loc_dir = ROOT / "src/XeonV3Control.Core/Localization"
locales: dict[str, dict[str, str]] = {}
for path in sorted(loc_dir.glob("*.json")):
    locales[path.stem] = json.loads(path.read_text(encoding="utf-8"))
require(set(locales) == {"en-US", "ru-RU", "uk-UA", "zh-CN"}, "unexpected localization set")
base_keys = set(locales["en-US"])
for name, catalog in locales.items():
    require(set(catalog) == base_keys, f"localization keys differ for {name}")
    require(catalog.get("TpmTitle") == "Trusted Platform Module" and catalog.get("NavTpm") == "TPM",
            f"TPM title or short navigation label changed in {name}")
    require(not any(key.startswith("TpmDiagnosis") for key in catalog), f"obsolete TPM instruction cards in {name}")
    for key in ("TpmCurrentComputerTitle", "TpmCurrentComputerHelp", "TpmChecking", "TpmWindowsStatus",
                "TpmWindowsStatusHelp", "TpmWindowsReady", "TpmWindowsReadyFormat", "TpmWindowsUnsupportedHost",
                "TpmWindowsUnavailable", "TpmWindowsNotFound", "TpmWindowsDisabled", "TpmWindowsNotReady",
                "BitLockerProtectionHelp", "TpmAh52Title", "TpmAh52Prerequisite", "TpmAh52Instructions",
                "TpmAh52HardwareWarningTitle", "TpmAh52HardwareWarning", "TpmAh52CpuViewCaption",
                "TpmAh52PadCloseupCaption", "TpmAh52PadLabel"):
        require(bool(catalog.get(key)), f"missing TPM information in {name}:{key}")
    for key in ("IntelMeUnavailableTitle", "IntelMeUnavailableMissingRegion",
                "IntelMeUnavailableUnreadableRegion", "IntelMeUnavailablePlaceholder", "IntelMeUnavailableNotIntelSpi",
                "IntelMeCatalogProfile", "IntelMeCatalogNoMatch"):
        require(bool(catalog.get(key)), f"missing Intel ME information in {name}:{key}")


# Main XAML must remain structurally valid and expose the integrated page set.
xaml_path = ROOT / "src/XeonV3Control.App/MainWindow.xaml"
ET.parse(xaml_path)
xaml = xaml_path.read_text(encoding="utf-8")
for name in ("PersonalizationPage", "IntelMePage", "TpmPage", "DrivePage", "IntelMeNavigationItem", "TpmNavigationItem",
             "DriveNavigationItem"):
    require(f'x:Name="{name}"' in xaml, f"missing XAML element {name}")

# Every literal localization key used by the app must exist in all catalogs.
app_literal_keys: set[str] = set()
for path in (ROOT / "src/XeonV3Control.App").rglob("*.cs"):
    app_literal_keys.update(re.findall(r'text\["([A-Za-z0-9_]+)"\]', path.read_text(encoding="utf-8")))
missing_text_keys = sorted(app_literal_keys - base_keys)
require(not missing_text_keys, f"app localization keys missing from catalog: {missing_text_keys}")

# Only the Save page may program SPI. Diagnostic SPI sessions remain read-only.
app_path = ROOT / "src/XeonV3Control.App"
project = read("src/XeonV3Control.App/XeonV3Control.App.csproj")
require("DESKTOP_APP" in project, "desktop build must use the restricted firmware programming entry point")
for path in app_path.rglob("*.cs"):
    source = path.read_text(encoding="utf-8")
    require(not re.search(r"\b(?:ThrottleStopDriver\.Open|UndervoltSearch\.(?:Run|Manual|ValidateCurrent))\s*\("
                          r"|\.FlashEngine(?:RegionUnverified)?\s*\(", source),
            f"hardware mutation reachable from the desktop app: {path.relative_to(ROOT)}")
    if path != app_path / "Views/SaveView.cs":
        require('text["BiosImageFilter"]' not in source and "SaveVerifiedAsync(" not in source,
                f"BIOS file export outside the Save image page: {path.relative_to(ROOT)}")
        require(not re.search(r"\.(?:OpenForFirmwareFlash|FlashBios|FlashEngineRegion)\s*\(", source),
                f"SPI programming outside the Save page: {path.relative_to(ROOT)}")

# Dynamic operation labels: every UiOperationKind member must have a catalog entry.
main_window = read("src/XeonV3Control.App/MainWindow.xaml.cs")
operation_enum = re.search(r"private enum UiOperationKind\s*\{([^}]*)\}", main_window)
require(operation_enum is not None, "UiOperationKind enum not found")
operation_names = re.findall(r"\b([A-Z][A-Za-z0-9]*)\b", operation_enum.group(1))
missing_operation_keys = sorted(name for name in operation_names if name not in base_keys)
require(not missing_operation_keys, f"operation labels missing from catalog: {missing_operation_keys}")

# Every OperationError identifier must resolve to a localized message: LocalizedErrorMessage()
# maps the exception message through the catalog and silently falls back to the generic error
# text when the key is absent, which is exactly how a wrong or missing key stays invisible.
operation_error = read("src/XeonV3Control.Core/Infrastructure/OperationError.cs")
declared_error_keys = set(re.findall(r"public const string\s+(\w+)\s*=", operation_error))
missing_error_keys = sorted(key for key in declared_error_keys
                            if any(key not in catalog for catalog in locales.values()))
require(not missing_error_keys, f"OperationError identifiers missing from localization: {missing_error_keys}")

# Programmatic UI resource keys must stay synchronized with the strongly named registry.
ui_design = read("src/XeonV3Control.App/Layout/UiDesign.cs")
declared_ui_keys = set(re.findall(r"internal const string\s+(\w+)\s*=", ui_design))
used_ui_keys: set[str] = set()
for path in (ROOT / "src/XeonV3Control.App").rglob("*.cs"):
    used_ui_keys.update(re.findall(r"UiResourceKeys\.(\w+)", path.read_text(encoding="utf-8")))
missing_ui_keys = sorted(used_ui_keys - declared_ui_keys)
require(not missing_ui_keys, f"UiResourceKeys usages missing from registry: {missing_ui_keys}")
require("LayoutResultsSpacing" in declared_ui_keys, "LayoutResultsSpacing registry key missing")

# PASS 1: boot-logo mutation stays removed from executable sources.
for rel in ("src/XeonV3Control.App", "src/XeonV3Control.Core"):
    for path in (ROOT / rel).rglob("*.cs"):
        content = path.read_text(encoding="utf-8")
        require("BootLogo" not in content and "UpdatingBootLogo" not in content and "ReplaceBootLogo" not in content,
                f"boot-logo mutation returned in {path.relative_to(ROOT)}")

driver = read("src/XeonV3Control.App/Hardware/ThrottleStopDriver.cs")
require("CmosNavigationItem" not in xaml and "ReadCmosNvram" not in driver,
        "removed CMOS feature returned")
probe_project = read("tools/HardwareProbe/HardwareProbe.csproj")
require("../../src/XeonV3Control.App/Hardware/ThrottleStopDriver.cs" in probe_project,
        "HardwareProbe no longer source-links ThrottleStopDriver")

# PASS 6 / compatibility audit: flashing is authorized by boot/platform structure, not
# board branding or BIOS-family allow-lists.  The target must remain a parseable X99/C610
# UEFI image with SEC/PEI/DXE cores and a plausible reset vector.
flasher = read("src/XeonV3Control.Core/Platform/Spi/X99SpiFlasher.cs")
require("FirmwareBootCompatibilityForFlash" in flasher, "boot compatibility gate missing")
require("TryBuildFirmwareBootProfile" in flasher, "boot profile validation missing")
require("FfsSecurityCore = 0x03" in flasher and "FfsPeiCore = 0x04" in flasher and
        "FfsDxeCore = 0x05" in flasher, "SEC/PEI/DXE core validation missing")
require("ResetVectorPlausible" in flasher, "reset-vector validation missing")
platform_evidence = read("src/XeonV3Control.Core/Platform/X99PlatformEvidence.cs")
markers_json = read("src/XeonV3Control.Core/Firmware/markers.json")
require("X99PlatformEvidence.IsPresent(image)" in flasher,
        "flash gate is not using the shared X99 platform evidence model")
require(all(marker in platform_evidence for marker in ("Grantley", "Wellsburg", "C610", "C612", "X99")),
        "shared X99/C610/Grantley platform evidence markers missing")
require(all(marker in markers_json for marker in ("Grantley", "Wellsburg", "C610", "C612", "X99")),
        "firmware marker catalog does not expose platform-family evidence")
require(not any(marker in platform_evidence for marker in ("HUANANZHI", "MACHINIST", "JINGSHA")),
        "marketing/vendor names must not authorize X99 platform compatibility")
require("BoardManufacturer/BoardName/BIOS version therefore remain only" in flasher,
        "board identity is no longer documented as diagnostic-only")
require("KnownBoardIdentityConflicts" not in flasher and "StrongSectorAncestryMatch" not in flasher and
        "KnownCrossFamilyMigrationCompatible" not in flasher,
        "legacy board/family/ancestry authorization still present")
require(not (ROOT / "src/XeonV3Control.Core/FirmwareFlashMigrationCatalog.cs").exists(),
        "obsolete flash migration catalog code still present")
require(not (ROOT / "src/XeonV3Control.Core/Firmware/firmware-flash-migrations.json").exists(),
        "obsolete board/family migration allow-list still present")
require("TryGetSafeLiveOnlyBootFirmwareVolume" in flasher,
        "live-only boot-FV topology exception missing")
require("firstCurrentHeader.AsSpan().SequenceEqual(liveOnlyHeader)" in flasher and
        "firstCurrentHeader.AsSpan().SequenceEqual(firstTargetHeader)" in flasher and
        "targetLiveOnlyGap[index] != 0xFF" in flasher,
        "live-only boot-FV exception is not fail-closed")
require("PreserveSafeLiveOnlyBootFirmwareVolume" in flasher and
        "effectiveTargetBios" in flasher,
        "safe live-only boot FV is not preserved during BIOS flashing")
reader = read("src/XeonV3Control.Core/Platform/Spi/X99SpiReader.cs")
require("region.Kind != FlashRegionKind.BIOS" in reader and "IsRecoverableReadFailure(error)" in reader,
        "non-BIOS SPI fallback missing")
require("fullImage.AsSpan(checked((int)region.Start), region.Length).Fill(byte.MaxValue);" in reader,
        "unreadable-region FF sentinel missing")
firmware_inspector = read("src/XeonV3Control.Core/Features/IntelEngine/IntelEngineFirmware.cs")
require("IsErasedPlaceholder(engine)" in firmware_inspector and
        "value is not (0x00 or 0xFF)" in firmware_inspector,
        "erased Engine placeholder rejection missing")
firmware_tests = read("tests/XeonV3Control.Tests/FirmwareTests.cs")
for test_name in ("ErasedIntelEnginePlaceholderIsNotReportedAsPresent",
                  "ZeroFilledIntelEnginePlaceholderIsNotReportedAsPresent"):
    require(test_name in firmware_tests, f"Intel Engine placeholder regression missing: {test_name}")
spi_tests = read("tests/XeonV3Control.Tests/SpiTests.cs")
for test_name in (
    "PersistentManagementEngineCycleErrorStillProducesVerifiedPartialSpiShape",
    "FlashCompatibilityIgnoresBoardAndBiosFamilyMetadataWhenBootStructureMatches",
    "FlashCompatibilityAcceptsCx99De78ToX9F8PWhenBootStructureMatches",
    "FlashCompatibilityRejectsTargetWithErasedResetVector",
    "FlashCompatibilityRejectsTargetWithoutX99PlatformEvidence",
    "FlashTopologyComparisonAllowsStructurallyMatchingLiveOnlyBootFvInErasedTargetSlot",
    "FlashTopologyComparisonAllowsContentDifferentLiveOnlyBootFvWhenStableHeaderMatches",
    "FlashTopologyComparisonRejectsLiveOnlyExtraFvWhenTargetSlotIsNotErased",
    "FlasherPreservesContentDifferentLiveOnlyBootFvInsteadOfErasingIt",
):
    require(test_name in spi_tests, f"PASS6 regression missing: {test_name}")

# Intel ME summarizes usable Engine data; TPM shows firmware evidence and read-only diagnostics.
main_window = read("src/XeonV3Control.App/MainWindow.xaml.cs")
intel_me_view = read("src/XeonV3Control.App/Views/IntelMeView.cs")
tpm_view = read("src/XeonV3Control.App/Views/TpmView.cs")
drive_view = read("src/XeonV3Control.App/Views/DriveView.cs")
nvme_catalog = read("src/XeonV3Control.Core/Features/Nvme/NvmeCatalog.cs")
nvme_updater = read("src/XeonV3Control.Core/Features/Nvme/NvmeImageUpdater.cs")
require('SetNavigationItemText(DriveNavigationItem, text["NavDrive"])' in main_window and
        "DriveNavigationItem.Visibility = imageNavigationVisibility;" in main_window and
        "DriveNavigationItem.IsEnabled = idle && imageAvailable;" in main_window and
        "DrivePage.Visibility = page == WorkspacePage.Drive ? Visibility.Visible : Visibility.Collapsed;" in main_window and
        "ShowDriveDetails(image);" in main_window,
        "Hard Drive navigation and page integration missing")
require("33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E" in nvme_catalog and
        "5be3bdf4-53cf-46a3-a6a9-73c34a6e5ee3" in nvme_catalog and
        "NvmExpressDxe_Small" in nvme_catalog,
        "NVMe driver pin or provenance missing")
require('NvmeImageUpdater.InstallFileAsync(' in drive_view and
        'NvmeImageUpdater.RemoveFileAsync(' in drive_view and
        'ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Drive)' in drive_view and
        'NvmeCatalog.LicenseText()' in drive_view and
        'SetNotice(DriveNoticeBar, title, message, severity);' in main_window and
        'FlashBios' not in drive_view and 'FlashEngine' not in drive_view and 'SaveVerifiedAsync' not in drive_view,
        "Hard Drive page must modify only the workspace copy and route notices through DriveNoticeBar")
require('bool allowAlongsideNative = false' in nvme_updater and
        'NvmeReason.NativeStackPresent' in nvme_updater and
        'UefiDriverMutationPlanner.PlanAdd(' in nvme_updater and
        'UefiFfsMutationPlanner.PlanRemoveExact(' in nvme_updater and
        'SameUnrelatedDrivers(sourceImage, resultImage)' in nvme_updater,
        "NVMe driver updater safety gates missing")
require('SetNavigationItemText(IntelMeNavigationItem, text["NavIntelMe"])' in main_window,
        "Intel ME navigation localization missing")
require("IntelMeNavigationItem.Visibility = imageNavigationVisibility;" in main_window and
        "IntelMeNavigationItem.IsEnabled = idle && imageAvailable;" in main_window and
        "page == WorkspacePage.IntelMe && !HasUsableIntelEngineRegion()" not in main_window,
        "Intel ME navigation must be available for every loaded image")
require("activeDumpRegions = source == ImageSourceKind.UpdatedImage" in main_window and
        "? previousDumpRegions" in main_window,
        "UpdatedImage no longer preserves hardware dump provenance")
require("GetIntelEngineAvailability() == IntelEngineAvailability.Available" in intel_me_view and
        re.search(r"return image\.IntelEngineFirmware\.RegionPresent\s*\? IntelEngineAvailability\.Available\s*: IntelEngineAvailability\.Placeholder", intel_me_view),
        "Intel ME page does not reject erased/non-present Engine payloads")
require("status is { Readable: false }" in intel_me_view and
        "activeDumpRegions.Count > 0 && status is null" in intel_me_view and
        intel_me_view.index("status is { Readable: false }") < intel_me_view.index("image.IntelEngineFirmware.RegionPresent") and
        "activeSource == ImageSourceKind.PartialSpi" not in intel_me_view,
        "preserved dump-provenance unreadable-ME gate missing")
require("activeDumpRegions.Count == 0 && activeSource is not (ImageSourceKind.File or ImageSourceKind.UpdatedImage)" in intel_me_view,
        "Intel ME direct-file/update fallback gate missing")
intel_me_page = xaml[xaml.index('x:Name="IntelMePage"'):xaml.index('x:Name="TpmPage"')]
require('x:Name="IntelMeNoticeBar" IsOpen="False" IsClosable="False"' in intel_me_page and
        "IntelMeNoticeBar.IsOpen = false;" in main_window and
        "IntelMeNoticeBar.IsOpen = false;" in intel_me_view and
        'SetNotice(IntelMeNoticeBar, text["IntelMeUnavailableTitle"], text[reasonKey], InfoBarSeverity.Warning);' in intel_me_view,
        "Intel ME availability notice or reset missing")
for reason in ("MissingRegion", "UnreadableRegion", "Placeholder", "NotIntelSpi"):
    require(f'IntelEngineAvailability.{reason} => "IntelMeUnavailable{reason}"' in intel_me_view,
            f"Intel ME notice reason missing: {reason}")
require("IntelMeCatalogProfileText(image.IntelEngineFirmware)" in intel_me_view and
        "IntelEngineCatalog.PinnedEntries.FirstOrDefault" in intel_me_view and
        "candidate.Family == family && candidate.Version == report.Version && candidate.Size == report.RegionLength" in intel_me_view and
        "string.Equals(candidate.Sha256, report.RegionSha256, StringComparison.OrdinalIgnoreCase)" in intel_me_view,
        "Intel ME profile must use an exact catalog match to the opened image")
for token in ("ShowIntelEngineRepairCard", "TpmBiosRepairPlanner", "TpmBiosRepairImageUpdater",
              "SelectIntelMe9RepairDonor", ".FlashEngine(", "LoadConfiguredMe9FullImage"):
    require(token not in tpm_view and token not in intel_me_view, f"retired TPM repair UI returned: {token}")
for token in ("TpmNoticeBar", "LoadingIntelEngineDonor", "FlashingIntelEngine"):
    require(token not in main_window and token not in xaml, f"retired TPM repair routing returned: {token}")
require("IntelEngineImageUpdater.ReplaceRegionFileAsync" in intel_me_view and
        "IntelMeUpdateAppliedMessage" in intel_me_view and "IntelMeCleanAppliedMessage" in intel_me_view and
        ".FlashEngineRegion(" not in intel_me_view and "FlashIntelEngineAsync" not in intel_me_view,
        "Intel ME update and cleanup must modify the working image instead of flashing directly")
require("SetNotice(IntelMeNoticeBar, title, message, severity);" in main_window,
        "Intel ME operation notice routing missing")
require("TpmDiagnosis" not in tpm_view and
        "windowsTpmStatusProvider = WindowsTpmReader.Check" in main_window and
        "bitLockerStatusProvider = BitLockerReader.Check" in main_window and
        "TpmWindowsStatusText(tpmReport)" in tpm_view and "BitLockerStatusText(bitLocker)" in tpm_view and
        "TpmAh52Instructions" in tpm_view and "TpmAh52Pictures" in tpm_view,
        "TPM must show automatic Windows TPM/BitLocker state and illustrated AH52 isolation")
tpm_reader = read("src/XeonV3Control.App/Hardware/WindowsTpmReader.cs")
require(tpm_reader.index("X99HostProbe.IsX99Host()") < tpm_reader.index("ManagementObjectSearcher") and
        'InvokeMethod("IsReady"' in tpm_reader and "Win32_Tpm" in tpm_reader,
        "Windows TPM check must be read-only and guarded by X99 host detection")
require(re.search(r"_ = RefreshTpmComputerStatusAsync\(computer, rows, revision\);\s*"
                  r"ShowTpmAh52Isolation\(TpmResults\);\s*ShowTpmSocketMap\(TpmResults\);", tpm_view),
        "TPM isolation illustrations and socket map must follow the automatic computer status card")
smoke = main_window[main_window.index("private async Task RunUiSmokeAsync("):
                    main_window.index("private async Task VerifyAnalysisActionsAsync(")]
require(0 <= smoke.find("NavigateTo(WorkspacePage.Tpm);") < smoke.find("await VerifyTpmSystemStatusAsync(smokeDirectory);") <
        smoke.find("await VerifyTpmSocketMapAsync(smokeDirectory);"),
        "main UI smoke must verify the TPM automatic status and map after normal TPM navigation")
require("windowsTpmStatusProvider = static () => new WindowsTpmReport(WindowsTpmState.Ready, \"2.0\");" in smoke and
        "bitLockerStatusProvider = static () => BitLockerProtectionStatus.NotEncrypted;" in smoke,
        "UI smoke must not access real TPM or BitLocker services")
render_start = main_window.index("private void RenderActiveImageViews()")
render = main_window[render_start:]
require("TpmResults.Children.Clear();" in render and
        re.search(r"if \(currentPage == WorkspacePage\.Tpm\)\s*\{\s*ShowTpmDetails\(image\.TpmFirmware\);", render),
        "TPM active page refresh missing")

save_view = read("src/XeonV3Control.App/Views/SaveView.cs")
require("BiosImageLoader.ReadVerifiedBytesAsync(image, token)" in save_view and
        "SHA256.HashDataAsync(verify, token)" in save_view and
        "File.Move(partial, full, overwrite: true)" in save_view and
        "BitLockerReader" not in save_view,
        "Save must verify and publish an image file without touching BitLocker")
require("flashButton.Click += FlashActiveImage" in save_view and
        "IsEnabled = smokeDirectory is null" in save_view and
        "ThrottleStopDriver.OpenForFirmwareFlash(token, allowEngineFlash: engineChanged," in save_view and
        "FlashBios(target, targetImage, biosProgress, token)" in save_view and
        save_view.index("await ShowDialogAsync(dialog) != ContentDialogResult.Primary") <
        save_view.index("ThrottleStopDriver.OpenForFirmwareFlash("),
        "BIOS programming requires explicit confirmation and must be disabled for UI smoke tests")
engine_checks = (
    "requiredScope: FirmwareReadScope.FullSpi",
    "ReadVerifiedBytesAsync(backup.Image, token)",
    "flasher.CheckBiosFlash(target, targetImage, token)",
    "flasher.FlashEngineRegion(",
)
require("plannedRs9Backup: rs9Backup && engineBackupPath is not null" in save_view and
        save_view.index("ReadVerifiedBytesAsync(backup.Image, token)") <
        save_view.index("driver.AllowRs9BiosFlashAfterBackup(backup)"),
        "RS9 on B85 must verify its full SPI backup before opening the BIOS write window")
require("bool engineChanged = EngineRegionChanged(targetImage)" in save_view and
        all(check in save_view for check in engine_checks) and
        [save_view.index(check) for check in engine_checks] == sorted(save_view.index(check) for check in engine_checks),
        "Engine programming requires a verified full SPI backup and successful BIOS preflight")
undervolt_view = read("src/XeonV3Control.App/Views/TurboBoost/TurboBoostUndervoltView.cs")
require("ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost)" in undervolt_view and
        "SystemFileSaveDialog" not in undervolt_view and "SaveVerifiedAsync" not in undervolt_view,
        "TurboBoost Save must update the workspace image without exporting it")
require("TpmRouteFixPackage" not in save_view and "TpmRouteFixPackage" not in main_window,
        "TPM route-fix returned to the app")
legacy_tpm_builder = read("tests/XeonV3Control.Tests/LegacyTpm/LegacyTpmPackageBuilder.cs")
require("existing.Length == 0 && package.AnyComponentPresent" in legacy_tpm_builder,
        "stranded TPM route-fix components can still be silently stacked")

# PASS 4 R2: bounded write surface and prove-or-restore markers.
pei = read("tests/LegacyFixtures/TpmPeiObserver/TpmPeiObserver.c")
dxe = read("tests/LegacyFixtures/TpmDebugDxe/TpmDebugDxe.c")
require(pei.count("pci->Write(") == 2, "PEI write surface is no longer exact write + rollback")
require(dxe.count("PciWrite32(") == 3 and dxe.count("PciWrite32(rb, PCI_LGMR_OFFSET") == 2,
        "DXE write surface is no longer exact LGMR write + rollback")
for token in ("ROUTE_FIX_REVERTED_NO_RESPONSE", "ROUTE_FIX_PRIOR_WRITE_OWNED", "ROUTE_FIX_NOT_NEEDED", "RestoreLgmr"):
    require(token in pei, f"PEI R2 marker missing: {token}")
for token in ("ROUTE_FIX_REVERTED_NO_RESPONSE", "ROUTE_FIX_PRIOR_WRITE_OWNED", "ROUTE_FIX_NOT_NEEDED", "RestoreLgmrDxe"):
    require(token in dxe, f"DXE R2 marker missing: {token}")
for forbidden in ("WriteLtControl", "WriteIoSad", "WriteTpmLocality", "WriteSoftStrap"):
    require(forbidden not in pei and forbidden not in dxe, f"forbidden Stage-60 write path appeared: {forbidden}")

# ABI contract between firmware and managed readers.
pei_reader = read("tests/XeonV3Control.Tests/LegacyTpm/UefiTpmPeiTraceReader.cs")
for token in ("RouteFixVersion = 6", "RouteFixTraceBytes = 6196", "RouteFixRecordBytes = 772"):
    require(token in pei_reader, f"PEI reader ABI drift: {token}")
require("TRACE_VERSION 6U" in pei and "sizeof(PEI_TPM_TRACE_RECORD) == 772U" in pei,
        "PEI firmware ABI drift")
require("REPORT_VERSION 5U" in dxe, "DXE firmware report version drift")

# RAID0 DXE: the embedded FFS resource must exist, be included by Core and match its pin.
raid0_resource = ROOT / "src/XeonV3Control.Core/Firmware/Raid0/XeonV3Raid0.ffs"
require(all((ROOT / path).is_file() for path in (
        "firmware/Raid0Dxe/Raid0Dxe.c",
        "firmware/Raid0Dxe/Raid0.h",
        "firmware/Raid0Dxe/Raid0Dxe.test.c")),
        "RAID0 DXE sources or native harness missing")
require('EmbeddedResource Include="Firmware/Raid0/*.ffs"' in
        read("src/XeonV3Control.Core/XeonV3Control.Core.csproj"),
        "RAID0 FFS resource is not embedded by Core")
raid0_pin = re.search(r'RAID0_FFS_SHA256 = "([0-9A-F]{64})"', read("scripts/Verify-FirmwareResources.py"))
require(raid0_pin is not None, "RAID0 FFS SHA-256 pin missing in Verify-FirmwareResources.py")
require(raid0_resource.is_file() and
        hashlib.sha256(raid0_resource.read_bytes()).hexdigest().upper() == raid0_pin.group(1),
        "RAID0 FFS resource is missing or does not match its pinned SHA-256")

print(f"PASS: static integration validation ({len(base_keys)} localization keys x {len(locales)})")
