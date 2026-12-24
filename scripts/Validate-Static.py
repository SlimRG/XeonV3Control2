#!/usr/bin/env python3
from __future__ import annotations

import json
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
    for key in ("TpmAh52Title", "TpmAh52Prerequisite", "TpmAh52Instructions", "TpmBiosRepairTitle"):
        require(bool(catalog.get(key)), f"missing TPM information in {name}:{key}")
    for key in ("IntelMeUnavailableTitle", "IntelMeUnavailableMissingRegion",
                "IntelMeUnavailableUnreadableRegion", "IntelMeUnavailablePlaceholder", "IntelMeUnavailableNotIntelSpi"):
        require(bool(catalog.get(key)), f"missing Intel ME notice in {name}:{key}")


# Main XAML must remain structurally valid and expose the integrated page set.
xaml_path = ROOT / "src/XeonV3Control.App/MainWindow.xaml"
ET.parse(xaml_path)
xaml = xaml_path.read_text(encoding="utf-8")
for name in ("PersonalizationPage", "IntelMePage", "TpmPage", "IntelMeNavigationItem", "TpmNavigationItem"):
    require(f'x:Name="{name}"' in xaml, f"missing XAML element {name}")

# Every literal localization key used by the app must exist in all catalogs.
app_literal_keys: set[str] = set()
for path in (ROOT / "src/XeonV3Control.App").rglob("*.cs"):
    app_literal_keys.update(re.findall(r'text\["([A-Za-z0-9_]+)"\]', path.read_text(encoding="utf-8")))
missing_text_keys = sorted(app_literal_keys - base_keys)
require(not missing_text_keys, f"app localization keys missing from catalog: {missing_text_keys}")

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

# Intel ME summarizes usable Engine data; TPM owns the guarded firmware repair workflow.
main_window = read("src/XeonV3Control.App/MainWindow.xaml.cs")
intel_me_view = read("src/XeonV3Control.App/Views/IntelMeView.cs")
tpm_view = read("src/XeonV3Control.App/Views/TpmView.cs")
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
for token in ("ShowIntelEngineRepairCard", "FlashEngine(", "LoadConfiguredMe9FullImage"):
    require(token in tpm_view, f"TPM page lost Engine operation: {token}")
    require(token not in intel_me_view, f"Intel ME page still owns Engine operation: {token}")
require(".FlashEngineRegion(" in intel_me_view and "requiredScope: FirmwareReadScope.FullSpi" in intel_me_view and
        intel_me_view.index("VerifiedDump.CreateAsync") < intel_me_view.index("ShowDialogAsync(dialog)") <
        intel_me_view.index(".FlashEngineRegion("), "Cleaned ME requires full backup and confirmation before flashing")
require("SetNotice(IntelMeNoticeBar, title, message, severity);" in main_window,
        "Cleaned ME operation notice routing missing")
require("ShowIntelEngineRepairCard(TpmResults);" in tpm_view and
        "if (!HasUsableIntelEngineRegion())" in tpm_view,
        "TPM repair placement or Engine provenance gate missing")
require("ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Tpm);" in tpm_view,
        "Prepared repair image must open TPM page")
for kind in ("LoadingIntelEngineDonor", "PreparingIntelEngineImage", "FlashingIntelEngine"):
    require(f"UiOperationKind.{kind}" in tpm_view and
            f"ShowOperationError(UiOperationKind.{kind}, error);" in tpm_view,
            f"TPM operation routing incomplete: {kind}")
require("SetNotice(TpmNoticeBar" in main_window and "IntelMeNoticeBar" not in tpm_view,
        "TPM operation notice routing missing")
tpm_page = xaml[xaml.index('x:Name="TpmPage"'):xaml.index('x:Name="SavePage"')]
require('x:Name="TpmNoticeBar"' in tpm_page, "TPM page notice bar missing")
render_start = main_window.index("private void RenderActiveImageViews()")
render = main_window[render_start:]
require("TpmNoticeBar.IsOpen = false;" in main_window[:render_start] and
        "TpmNoticeBar.IsOpen = false;" in render and
        "TpmResults.Children.Clear();" in render and
        re.search(r"if \(currentPage == WorkspacePage\.Tpm\)\s*\{\s*ShowTpmDetails\(image\.TpmFirmware\);", render),
        "TPM notice reset or active page refresh missing")

save_view = read("src/XeonV3Control.App/Views/SaveView.cs")
require("BiosImageLoader.Analyze(target, image.FilePath)" in save_view and
        "FlashBios(target, targetImage" in save_view,
        "flasher is not using the exact re-analyzed target image")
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

print(f"PASS: static integration validation ({len(base_keys)} localization keys x {len(locales)})")
