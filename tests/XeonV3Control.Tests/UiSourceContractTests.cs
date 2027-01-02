using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class UiSourceContractTests
{
    [TestMethod]
    public void LoadedBoundaryIsOneShotAndHandlesUnexpectedErrors()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "Root.Loaded += RootLoaded;");
        StringAssert.Contains(source, "Root.Loaded -= RootLoaded;");
        StringAssert.Contains(source, "private async void RootLoaded");
        StringAssert.Contains(source, "catch (Exception error)");
        StringAssert.Contains(source, "ShowError(error);");
        Assert.IsFalse(source.Contains("Root.Loaded += async", StringComparison.Ordinal));
    }

    [TestMethod]
    public void CaptionButtonsFollowWindowThemeAndDeferToSystemInHighContrast()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "AppWindowTitleBar.IsCustomizationSupported()");
        StringAssert.Contains(source, "ButtonBackgroundColor = highContrast ? null : Colors.Transparent");
        StringAssert.Contains(source, "foreground = highContrast ? null : light ? Colors.Black : Colors.White;");
        StringAssert.Contains(source, "ButtonForegroundColor = foreground;");
        StringAssert.Contains(source, "ButtonInactiveForegroundColor = highContrast ? null");
        StringAssert.Contains(source, "Root.ActualThemeChanged += (_, _) => UpdateCaptionButtonColors();");
        StringAssert.Contains(source, "captionThemeSettings.Changed += CaptionSystemThemeChanged;");
    }

    [TestMethod]
    public void NavigationItemsReceiveLocalizedAccessibilityMetadata()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "SetNavigationItemText(SourceNavigationItem, text[\"NavSource\"])");
        StringAssert.Contains(source, "SetNavigationItemText(AnalysisNavigationItem, text[\"NavAnalysis\"])");
        StringAssert.Contains(source, "SetNavigationItemText(SecureBootNavigationItem, text[\"NavSecureBoot\"])");
        StringAssert.Contains(source, "SetNavigationItemText(DriversNavigationItem, text[\"NavDrivers\"])");
        StringAssert.Contains(source, "SetNavigationItemText(DriveNavigationItem, text[\"NavDrive\"])");
        StringAssert.Contains(source, "SetNavigationItemText(TurboBoostNavigationItem, text[\"NavTurboBoostUnlock\"])");
        StringAssert.Contains(source, "SetNavigationItemText(PersonalizationNavigationItem, text[\"NavPersonalization\"])");
        StringAssert.Contains(source, "SetNavigationItemText(IntelMeNavigationItem, text[\"NavIntelMe\"])");
        StringAssert.Contains(source, "SetNavigationItemText(TpmNavigationItem, text[\"NavTpm\"])");
        StringAssert.Contains(source, "SetNavigationItemText(SaveNavigationItem, text[\"NavSave\"])");
        StringAssert.Contains(source, "ToolTipService.SetToolTip(item, value)");
        StringAssert.Contains(source, "AutomationProperties.SetName(item, value)");
    }

    [TestMethod]
    public void UefiDriversExposeOnlyCatalogAuthorizedUpdatesAndHaveLocalizedNavigation()
    {
        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main, "SetNavigationItemText(DriversNavigationItem, text[\"NavDrivers\"])");
        StringAssert.Contains(main, "ShowDriverOverview(image.UefiDrivers, securityCards);");
        StringAssert.Contains(main, "ShowDriverDetails(image.UefiDrivers);");

        string biosPath = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Images", "BiosImage.cs");
        string bios = File.ReadAllText(biosPath);
        StringAssert.Contains(bios, "public IReadOnlyList<X99UefiDriverUpdatePlan> X99UefiDriverUpdates");
        StringAssert.Contains(bios, "X99UefiDriverUpdatePlanner.Plan(data, image, cancellationToken)");

        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        StringAssert.Contains(xaml, "x:Name=\"DriversNavigationItem\"");
        StringAssert.Contains(xaml, "x:Name=\"DriversPage\"");

        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "DriversView.cs");
        string view = File.ReadAllText(viewPath);
        StringAssert.Contains(view, "new AutoSuggestBox");
        StringAssert.Contains(view, "DriverMatchesSearch");
        StringAssert.Contains(view, "UefiDriverSearchPlaceholder");
        StringAssert.Contains(view, "ShowX99DriverUpdates(image.X99UefiDriverUpdates, report.Drivers.Count)");
        StringAssert.Contains(view, "UefiDriverUpdatesInventorySummary");
        StringAssert.Contains(view, ".OrderBy(X99DriverUpdateDisplayRank)");
        StringAssert.Contains(view, "X99UefiDriverUpdateDisposition.Ready => 0");
        StringAssert.Contains(view, "text[\"UefiDriverUpdateDisposition\" + plan.Disposition]");
        Assert.IsFalse(view.Contains("UefiDriverMutationPlanner", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("UefiDriverUpdatePlanner", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("X99UefiDriverUpdatePlanner", StringComparison.Ordinal));
        StringAssert.Contains(view, "plan.CanApply");
        StringAssert.Contains(view, "X99UefiDriverImageUpdater.ApplyFileAsync");
        StringAssert.Contains(view, "TemporaryBiosArtifact.UefiDriverUpdate");
        StringAssert.Contains(view, "UiOperationKind.UpdatingUefiDriver");
        Assert.IsFalse(view.Contains("ContentDialog", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("PlanAdd", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("PlanReplace", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("PlanRemove", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("PlanAdd", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("PlanReplace", StringComparison.Ordinal));
        Assert.IsFalse(xaml.Contains("PlanRemove", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UefiDriverCardsDoNotSnapshotThemeBrushesInCode()
    {
        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "DriversView.cs");
        string view = File.ReadAllText(viewPath);

        Assert.IsFalse(view.Contains("SemanticBackgroundBrush", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("SemanticBrush(", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("UiResources.Get<Brush>", StringComparison.Ordinal));
        StringAssert.Contains(view, "DriverBorderStyleKey");
        StringAssert.Contains(view, "DriverStatusStyleKey");
    }

    [TestMethod]
    public void UiSmokeExercisesTheUefiDriverPageInDarkTheme()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "SelectTaggedItem(ThemeComboBox, ThemePreference.Dark.ToString())");
        StringAssert.Contains(source, "Root.ActualTheme != ElementTheme.Dark");
        StringAssert.Contains(source, "drivers-dark.png");
        StringAssert.Contains(source, "UEFI drivers page did not preserve the dark theme.");
    }

    [TestMethod]
    public void ThemeAndHelpSmokeCoversNativeCaptionCopyMenuAndFocusableTooltips()
    {
        string source = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(source, "VerifyCaptionTheme(Colors.Black);");
        StringAssert.Contains(source, "VerifyCaptionTheme(Colors.White);");
        StringAssert.Contains(source, "await VerifyCertificateDetailsThemeAsync(smokeDirectory);");
        StringAssert.Contains(source, "target.ContextFlyout is not TextCommandBarFlyout");
        StringAssert.Contains(source, "ToolTipService.SetToolTip(target, tooltip);");
        StringAssert.Contains(source, "AutomationProperties.SetHelpText(target, explanation);");
        StringAssert.Contains(source, "The TPM tooltip did not open on keyboard focus.");
        Assert.IsFalse(source.Contains("text[\"ContextHelp\"]", StringComparison.Ordinal));
    }

    [TestMethod]
    public void UiSmokeChecksAnalysisAcrossWidthsAndNavigation()
    {
        string source = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(source, "VerifyAnalysisSummary(wide: false);");
        StringAssert.Contains(source, "VerifyAnalysisSummary(wide: true);");
        StringAssert.Contains(source, "await VerifyAnalysisSha256Async();");
        StringAssert.Contains(source, "Grid identity = AnalysisIdentityCards();");
        StringAssert.Contains(source, "await VerifyAnalysisActionsAsync(smokeDirectory);");
        StringAssert.Contains(source, "VerifyAnalysisCardColumns(smokeDirectory, expectedColumns: 1);");
        StringAssert.Contains(source, "VerifyAnalysisCardColumns(smokeDirectory, expectedColumns: 2);");
        StringAssert.Contains(source, "VerifyAnalysisCardColumns(smokeDirectory, expectedColumns: 3);");
        StringAssert.Contains(source, "analysis-features-medium.png");
        StringAssert.Contains(source, "analysis-structure.png");
        StringAssert.Contains(source, "analysis-top.png");
        StringAssert.Contains(source, "analysis-light.png");
        StringAssert.Contains(source, "analysis-narrow.png");
        StringAssert.Contains(source, "analysis-narrow-top.png");
        StringAssert.Contains(source, "AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter");
        StringAssert.Contains(source, "presenter.Maximize();");
        StringAssert.Contains(source, "presenter.Restore();");
        StringAssert.Contains(source, "analysis-maximized.png");
        StringAssert.Contains(source, "analysis-widths.txt");
        StringAssert.Contains(source, """VerifyAnalysisViewport(smokeDirectory, "maximized Source");""");
        StringAssert.Contains(source, """VerifyAnalysisViewport(smokeDirectory, "maximized Analysis on return");""");
        StringAssert.Contains(source, "SetActionButtonFeedback(copy, copied: true, text[\"Sha256Copied\"]);");
        StringAssert.Contains(source, "SetActionButtonFeedback(copy, copied: false, string.Empty);");
        int checksStart = source.IndexOf("private async Task VerifyAnalysisSha256Async(", StringComparison.Ordinal);
        int checksEnd = source.IndexOf("private static bool AreAnalysisColumnsPositioned(", StringComparison.Ordinal);
        Assert.IsFalse(source[checksStart..checksEnd].Contains("Clipboard.", StringComparison.Ordinal));
    }


    [TestMethod]
    public void WindowSizingConvertsLogicalPixelsAtTheCurrentDpi()
    {
        string designPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "UiDesign.cs");
        string design = File.ReadAllText(designPath);
        StringAssert.Contains(design, "ScaleDimension(logicalSize.Width, scale)");
        StringAssert.Contains(design, "ScaleDimension(logicalSize.Height, scale)");
        StringAssert.Contains(design, "Native.GetDpiForWindow(windowHandle)");
        StringAssert.Contains(design, "Math.Min(physicalSize.Width, workArea.Width)");

        string windowPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string window = File.ReadAllText(windowPath);
        StringAssert.Contains(window, "Root.XamlRoot?.RasterizationScale");
        StringAssert.Contains(window, "ResizeWindow(UiDesign.SmokeNarrowWindowSize)");
        StringAssert.Contains(window, "ResizeWindow(UiDesign.SmokeMediumWindowSize)");
        Assert.AreEqual(1, window.Split("AppWindow.Resize", StringSplitOptions.None).Length - 1);
    }

    [TestMethod]
    public void DiagnosticsShowsSystemQrFirstAndWritesFormattedStatusesInsideDiagnosticText()
    {
        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "TurboBoost", "TurboDiagnosticsView.cs"));
        int system = view.IndexOf("system.Name = \"DiagnosticsSystemCard\";", StringComparison.Ordinal);
        int manual = view.IndexOf("manual.Name = \"DiagnosticsManualCard\";", StringComparison.Ordinal);
        Assert.IsTrue(system >= 0 && manual > system, "System diagnostics card must precede manual QR check.");
        StringAssert.Contains(view, "TurboDiagnosticsFormatter.FormatText(reportText)");
        StringAssert.Contains(view, "DiagnosticTextBox(bootText)");
        StringAssert.Contains(view, "DiagnosticTextBox(importedDiagnosticsText)");
        StringAssert.Contains(view, "TurboCompactDiagnostics.LooksCompact(report)");
        StringAssert.Contains(view, "TurboCompactDiagnostics.TryExpand(report, out _)");
        Assert.IsFalse(view.Contains("DiagnosticLineRow", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("DiagnosticsFormatted", StringComparison.Ordinal));
        string formatter = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "TurboBoost", "TurboDiagnosticsFormatter.cs"));
        StringAssert.Contains(formatter, "public static string FormatText(string? report)");
        StringAssert.Contains(formatter, "TurboCompactDiagnostics.TryExpand(report, out string expanded)");
        StringAssert.Contains(formatter, "[ERROR ");
    }

    [TestMethod]
    public void QrUsesSmallestPixelScaleAndLowestErrorCorrection()
    {
        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "TurboBoost", "TurboDiagnosticsView.cs"));
        StringAssert.Contains(view, "QrPixelsPerModule = 2");
        Assert.IsFalse(view.Contains("QrDisplaySize", StringComparison.Ordinal));
        StringAssert.Contains(view, "QRCodeGenerator.ECCLevel.L");
        StringAssert.Contains(view, "GetGraphic(QrPixelsPerModule, modules, background)");
        StringAssert.Contains(view, "Source = bitmap, Stretch = Stretch.None");

        string badge = File.ReadAllText(RepositoryTestFiles.Find(
            "firmware", "TurboUnlockDxe", "BootBadge.h"));
        StringAssert.Contains(badge, "const int scale = 1;");
        string firmware = File.ReadAllText(RepositoryTestFiles.Find(
            "firmware", "TurboUnlockDxe", "TurboUnlockDxe.c"));
        StringAssert.Contains(firmware, "qrcodegen_Ecc_LOW");
    }

    [TestMethod]
    public void UndervoltDesktopReadsVoltageAndUpdatesTheWorkspaceImageWithoutExport()
    {
        string source = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Hardware", "UndervoltSearch.cs"));
        StringAssert.Contains(source, "(0x10UL << 32)");
        Assert.IsFalse(source.Contains("0x11", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("UndervoltSearchResult Run(", StringComparison.Ordinal));

        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "TurboBoost", "TurboBoostUndervoltView.cs"));
        StringAssert.Contains(view, "UpdateUndervoltImage(image, profile, token, applyManualSettings: true)");
        StringAssert.Contains(view, "UndervoltProfile.CreateManual(existing, core, cache, sa)");
        Assert.IsFalse(view.Contains("UndervoltSearch.ManualProfile", StringComparison.Ordinal));
        StringAssert.Contains(view, "TurboBoostUnlockImageUpdater.InstallFileAsync");
        StringAssert.Contains(view, "ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.TurboBoost)");
        Assert.IsFalse(view.Contains("SystemFileSaveDialog", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("SaveVerifiedAsync", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("UndervoltSearch.Manual(", StringComparison.Ordinal));
    }

    [TestMethod]
    public void PersonalizationPageExposesStartupBeeperWithoutBootLogoMutation()
    {
        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main, "WorkspacePage.Personalization");
        StringAssert.Contains(main, "PersonalizationNavigationItem.Visibility = imageNavigationVisibility;");
        StringAssert.Contains(main, "ShowPersonalizationDetails(image.Personalization);");
        Assert.IsFalse(main.Contains("UpdatingBootLogo", StringComparison.Ordinal));

        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        StringAssert.Contains(xaml, "x:Name=\"PersonalizationNavigationItem\"");
        StringAssert.Contains(xaml, "x:Name=\"PersonalizationPage\"");
        StringAssert.Contains(xaml, "x:Name=\"PersonalizationResults\"");

        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "PersonalizationView.cs");
        string view = File.ReadAllText(viewPath);
        StringAssert.Contains(view, "PersonalizationImageUpdater.SetStartupBeeperDisabledAsync");
        StringAssert.Contains(view, "UiOperationKind.UpdatingBeeper");
        StringAssert.Contains(view, "PersonalizationInstallLogoFromFile");
        StringAssert.Contains(view, "PersonalizationInstallLogoFromOs");
        StringAssert.Contains(view, "Tag = \"file\"");
        StringAssert.Contains(view, "Tag = \"os\"");
        StringAssert.Contains(view, "FindConfiguredOemLogoPath()");
        StringAssert.Contains(view, "WindowsEfiLogoExtractor.TryExtract(");
        StringAssert.Contains(view, "OsLogoLocator.FindConfigured(configured)");
        StringAssert.Contains(view, "StartupLogoImageUpdater.ReplacePixelsAsync");
        string efiLogo = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "Personalization", "WindowsEfiLogoExtractor.cs"));
        StringAssert.Contains(efiLogo, "bootres.dll");
        StringAssert.Contains(efiLogo, "WIMApplyImage");
        StringAssert.Contains(efiLogo, "winlogo*.bmp");
        string logoUpdater = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "Personalization", "StartupLogoImageUpdater.cs"));
        StringAssert.Contains(logoUpdater, "RepackExpandedSectionStreamForRelocation");
        StringAssert.Contains(logoUpdater, "UefiFirmwareVolumeRebuilder.RelocateReplacement");
        string rebuilder = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Bios", "Uefi", "UefiFirmwareVolumeRebuilder.cs"));
        StringAssert.Contains(rebuilder, "internal static byte[] RelocateReplacement(");
        StringAssert.Contains(rebuilder, "CreatePadFile(slotSize");
        Assert.IsFalse(view.Contains("BootLogo", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("ReplaceBootLogo", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("FileTypeImages", StringComparison.Ordinal));
    }

    [TestMethod]
    public void IntelMePageExplainsUnavailableEngineAndReportsTheOpenedImageProfile()
    {
        string main = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        string xaml = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml"));
        string view = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "IntelMeView.cs"));

        StringAssert.Contains(xaml, "x:Name=\"IntelMeNavigationItem\"");
        StringAssert.Contains(xaml, "x:Name=\"IntelMePage\"");
        StringAssert.Contains(main, "IntelMeNavigationItem.Visibility = imageNavigationVisibility;");
        StringAssert.Contains(main, "IntelMeNavigationItem.IsEnabled = idle && imageAvailable;");
        Assert.IsFalse(main.Contains("page == WorkspacePage.IntelMe && !HasUsableIntelEngineRegion()", StringComparison.Ordinal));
        StringAssert.Contains(main, "WorkspacePage.IntelMe");
        StringAssert.Contains(main, "activeDumpRegions = source == ImageSourceKind.UpdatedImage");
        StringAssert.Contains(main, "? previousDumpRegions");
        StringAssert.Contains(view, "GetIntelEngineAvailability() == IntelEngineAvailability.Available");
        StringAssert.Contains(view, "status is { Readable: false }");
        StringAssert.Contains(view, "activeDumpRegions.Count > 0 && status is null");
        StringAssert.Contains(view, "activeDumpRegions.Count == 0 && activeSource is not (ImageSourceKind.File or ImageSourceKind.UpdatedImage)");
        StringAssert.Contains(view, "image.IntelEngineFirmware.RegionPresent");
        Assert.IsTrue(view.IndexOf("status is { Readable: false }", StringComparison.Ordinal) <
            view.IndexOf("image.IntelEngineFirmware.RegionPresent", StringComparison.Ordinal),
            "Hardware read failure must take precedence over placeholder detection.");
        foreach (string reason in new[] { "MissingRegion", "UnreadableRegion", "Placeholder", "NotIntelSpi" })
        {
            StringAssert.Contains(view, $"IntelEngineAvailability.{reason} => \"IntelMeUnavailable{reason}\"");
        }
        int mePage = xaml.IndexOf("x:Name=\"IntelMePage\"", StringComparison.Ordinal);
        int tpmPage = xaml.IndexOf("x:Name=\"TpmPage\"", StringComparison.Ordinal);
        StringAssert.Contains(xaml[mePage..tpmPage], "x:Name=\"IntelMeNoticeBar\" IsOpen=\"False\" IsClosable=\"False\"");
        StringAssert.Contains(view, "IntelMeNoticeBar.IsOpen = false;");
        StringAssert.Contains(main, "IntelMeNoticeBar.IsOpen = false;");
        StringAssert.Contains(view, "SetNotice(IntelMeNoticeBar, text[\"IntelMeUnavailableTitle\"], text[reasonKey], InfoBarSeverity.Warning);");
        Assert.IsFalse(view.Contains("activeSource == ImageSourceKind.PartialSpi", StringComparison.Ordinal),
            "ME usability must follow preserved dump-region provenance, not the transient source enum.");
        StringAssert.Contains(view, "EngineFamilyText(image.IntelEngineFirmware.Family)");
        StringAssert.Contains(view, "image.IntelEngineFirmware.Version ?? text[\"NotAvailable\"]");
        StringAssert.Contains(view, "IntelMeCatalogProfileText(image.IntelEngineFirmware)");
        StringAssert.Contains(view, "IntelEngineCatalog.PinnedEntries.FirstOrDefault");
        StringAssert.Contains(view, "candidate.Family == family && candidate.Version == report.Version && candidate.Size == report.RegionLength");
        StringAssert.Contains(view, "string.Equals(candidate.Sha256, report.RegionSha256, StringComparison.OrdinalIgnoreCase)");
        StringAssert.Contains(view, "entry is null ? text[\"IntelMeCatalogNoMatch\"]");
        Assert.IsFalse(view.Contains("ShowIntelEngineRepairCard", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains(".FlashEngine(", StringComparison.Ordinal));
        StringAssert.Contains(view, "IntelEngineImageUpdater.ReplaceRegionFileAsync");
        StringAssert.Contains(view, "IntelMeUpdateAppliedMessage");
        StringAssert.Contains(view, "IntelMeCleanAppliedMessage");
        Assert.IsFalse(view.Contains("IntelMeUpdateFromFile", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("IntelMeCleanPrepare", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("IntelMeCleanExport", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains(".FlashEngineRegion(", StringComparison.Ordinal));
        StringAssert.Contains(view, "IntelMePrivacyArticle");
        StringAssert.Contains(view, "https://habr.com/ru/companies/pt/articles/336242/");
        StringAssert.Contains(view, "AddProtectionDetail(values, \"FRAP\"");
        Assert.IsFalse(view.Contains("IntelMeSpiProtectionHelp", StringComparison.Ordinal));
        int detailStart = view.IndexOf("private static void AddProtectionDetail", StringComparison.Ordinal);
        int detailEnd = view.IndexOf("private static bool RangeBoundsValid", StringComparison.Ordinal);
        Assert.IsTrue(detailStart >= 0 && detailEnd > detailStart);
        Assert.IsFalse(view[detailStart..detailEnd].Contains("Opacity", StringComparison.Ordinal));
        StringAssert.Contains(view, "summary + Environment.NewLine + explanation");
        StringAssert.Contains(view, "IntelMeSpiFrapExplanation");
        StringAssert.Contains(view, "IntelMeSpiProtectedRangeOnExplanation");
        StringAssert.Contains(view, "IntelMeSpiProtectedRangeOffExplanation");
        StringAssert.Contains(view, "FormatBiosControlExplanation(snapshot.BiosControl)");
        StringAssert.Contains(view, "IntelMeSpiBiosControlExplanation");
        StringAssert.Contains(view, "IntelMeSpiOtherBitsFormat");
        StringAssert.Contains(view, "IntelMeCleanNotApplied");
        StringAssert.Contains(view, "IntelMeCleanApplied\"");
        StringAssert.Contains(view, "IntelMeCleanAlreadyApplied");
        StringAssert.Contains(view, "IsIntelMeAlreadyCleaned(image)");
        StringAssert.Contains(view, "intelMeCleanCache[cleanedSha] = true;");
        StringAssert.Contains(main, "SetNotice(IntelMeNoticeBar, title, message, severity);");
        Assert.IsFalse(view.Contains("TpmBiosRepairEngineProfiles", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("ReadLiveEngineFirmware", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TpmPageShowsFirmwareInformationAndReadOnlyDiagnosticIllustrations()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "private static readonly bool TpmUiEnabled = true;");
        StringAssert.Contains(source, "TpmNavigationItem.Visibility = TpmUiEnabled ? imageNavigationVisibility : Visibility.Collapsed;");
        StringAssert.Contains(source, "TpmNavigationItem.IsEnabled = TpmUiEnabled && idle && imageAvailable;");
        StringAssert.Contains(source, "if (page == WorkspacePage.Tpm && !TpmUiEnabled)");
        StringAssert.Contains(source, "if (TpmUiEnabled)");
        StringAssert.Contains(source, "ShowTpmOverview(image.TpmFirmware, features);");
        StringAssert.Contains(source, "ShowTpmDetails(image.TpmFirmware);");
        StringAssert.Contains(source, "TpmHeading.Text = text[\"TpmTitle\"];");
        StringAssert.Contains(source, "SetNavigationItemText(TpmNavigationItem, text[\"NavTpm\"]);");
        int renderStart = source.IndexOf("private void RenderActiveImageViews()", StringComparison.Ordinal);
        string render = source[renderStart..];
        StringAssert.Contains(render, "TpmResults.Children.Clear();");
        StringAssert.Contains(render, "if (currentPage == WorkspacePage.Tpm)");
        StringAssert.Contains(render, "ShowTpmDetails(image.TpmFirmware);");

        StringAssert.Contains(source, "windowsTpmStatusProvider = WindowsTpmReader.Check");
        StringAssert.Contains(source, "bitLockerStatusProvider = BitLockerReader.Check");
        string view = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "TpmView.cs"));
        StringAssert.Contains(view, "(windowsTpmStatusProvider(), bitLockerStatusProvider())");
        StringAssert.Contains(view, "report.Descriptor.Transport");
        StringAssert.Contains(view, "TpmWindowsStatusText(tpmReport)");
        StringAssert.Contains(view, "BitLockerStatusText(bitLocker)");
        StringAssert.Contains(view, "AddRowWithHelp(rows, text[\"BitLockerStatusTitle\"]");
        StringAssert.Contains(view, "TpmAh52Instructions");
        StringAssert.Contains(view, "TpmAh52Pictures");
        Assert.IsFalse(view.Contains("TpmDiagnosis", StringComparison.Ordinal));
        int refresh = view.IndexOf("_ = RefreshTpmComputerStatusAsync(computer, rows, revision);", StringComparison.Ordinal);
        int isolation = view.IndexOf("ShowTpmAh52Isolation(TpmResults);", StringComparison.Ordinal);
        int map = view.IndexOf("ShowTpmSocketMap(TpmResults);", StringComparison.Ordinal);
        Assert.IsTrue(refresh >= 0 && refresh < isolation && isolation < map);

        string reader = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Hardware", "WindowsTpmReader.cs"));
        StringAssert.Contains(reader, "X99HostProbe.IsX99Host()");
        StringAssert.Contains(reader, "Win32_Tpm");
        StringAssert.Contains(reader, "InvokeMethod(\"IsReady\", null, null)");
        foreach (string forbidden in new[]
        {
            "SetPhysicalPresence", "TakeOwnership", "ChangeOwnerAuth", "Clear_", "Disable(", "Enable("
        })
        {
            Assert.IsFalse(reader.Contains(forbidden, StringComparison.Ordinal), forbidden);
        }
    }

    [TestMethod]
    public void UiSmokeChecksTpmSystemStatusAndMapAfterNormalTpmNavigation()
    {
        string source = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        int smokeStart = source.IndexOf("private async Task RunUiSmokeAsync(", StringComparison.Ordinal);
        int analysisChecks = source.IndexOf("private async Task VerifyAnalysisActionsAsync(", StringComparison.Ordinal);
        string smoke = source[smokeStart..analysisChecks];
        int navigation = smoke.IndexOf("NavigateTo(WorkspacePage.Tpm);", StringComparison.Ordinal);
        int diagnosis = smoke.IndexOf("await VerifyTpmSystemStatusAsync(smokeDirectory);", StringComparison.Ordinal);
        int map = smoke.IndexOf("await VerifyTpmSocketMapAsync(smokeDirectory);", StringComparison.Ordinal);
        Assert.IsTrue(navigation >= 0 && navigation < diagnosis && diagnosis < map);
        StringAssert.Contains(source, "windowsTpmStatusProvider = static () => new WindowsTpmReport(WindowsTpmState.Ready, \"2.0\");");
        StringAssert.Contains(source, "bitLockerStatusProvider = static () => BitLockerProtectionStatus.NotEncrypted;");
        StringAssert.Contains(source, "TPM page must not expose the TPM/TCG repair workflow.");
    }

    [TestMethod]
    public void TpmDiagnosticsKeepDedicatedTisMappingSeparateFromLgmrAndExternalProbe()
    {
        string firmwarePath = RepositoryTestFiles.Find("tests", "LegacyFixtures", "TpmDebugDxe", "TpmDebugDxe.c");
        string firmware = File.ReadAllText(firmwarePath);
        StringAssert.Contains(firmware, "dedicated \"TPM on LPC\" range");
        StringAssert.Contains(firmware, "ApplyLgmrFallbackDxe");
        StringAssert.Contains(firmware, "TPM_LGMR_VALUE");
        StringAssert.Contains(firmware, "ROUTE_FIX_CONFLICT");
        StringAssert.Contains(firmware, "ROUTE_FIX_ROLLBACK_OK");
        StringAssert.Contains(firmware, "ROUTE_FIX_REVERTED_NO_RESPONSE");
        StringAssert.Contains(firmware, "ROUTE_FIX_NOT_NEEDED");
        StringAssert.Contains(firmware, "FindPeiOwnedLgmrBaselineDxe");
        StringAssert.Contains(firmware, "RestoreLgmrDxe");
        Assert.IsFalse(firmware.Contains("FLAG_LPC_LGMR_TIS_WINDOW", StringComparison.Ordinal));
        Assert.IsFalse(firmware.Contains("WriteLtControl", StringComparison.Ordinal));
        Assert.IsFalse(firmware.Contains("WriteIoSad", StringComparison.Ordinal));

        string diagPath = RepositoryTestFiles.Find("tests", "LegacyFixtures", "TPM_DIAG", "tpm_diag.py.txt");
        string diag = File.ReadAllText(diagPath);
        StringAssert.Contains(diag, "IOCTL_READ_PHYSICAL = 0x80006498");
        StringAssert.Contains(diag, "IOCTL_READ_PCI_CONFIG = 0x800064A0");
        StringAssert.Contains(diag, "--snapshot-only");
        Assert.IsFalse(diag.Contains("0x8000649C", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(diag.Contains("0x800064A4", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(diag.Contains("--address", StringComparison.Ordinal));

        _ = RepositoryTestFiles.Find("tests", "LegacyFixtures", "TPM_DIAG", "laptop", "laptop_esp32_capture.py.txt");
        _ = RepositoryTestFiles.Find("tests", "LegacyFixtures", "TPM_DIAG", "laptop", "esp32_tpm_probe", "esp32_tpm_probe.ino.txt");
    }

    [TestMethod]
    public void LegacyGetsecProbeCoversAllEnabledProcessors()
    {
        string firmwarePath = RepositoryTestFiles.Find("tests", "LegacyFixtures", "TxtGetsecProbe", "TxtGetsecProbe.c");
        string firmware = File.ReadAllText(firmwarePath);
        StringAssert.Contains(firmware, "GETSEC[CAPABILITIES]");
        StringAssert.Contains(firmware, ".byte 0x0f, 0x37");
        StringAssert.Contains(firmware, "WriteCr4(report.OriginalCr4)");
        Assert.IsFalse(firmware.Contains("SENTER", StringComparison.OrdinalIgnoreCase) &&
                       firmware.Contains(".byte 0x0f, 0x01", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(firmware.Contains("wrmsr", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(firmware.Contains("outb", StringComparison.OrdinalIgnoreCase));

        string dxePath = RepositoryTestFiles.Find("tests", "LegacyFixtures", "TxtGetsecProbe", "TxtGetsecDxe.c");
        string dxe = File.ReadAllText(dxePath);
        StringAssert.Contains(dxe, "TxtGetsecReadyToBoot");
        StringAssert.Contains(dxe, "gReadyToBootEventGuid");
        StringAssert.Contains(dxe, ".byte 0x0f, 0x37");
        StringAssert.Contains(dxe, "StartupThisAP");
        StringAssert.Contains(dxe, "IA32_FEATURE_CONTROL");
        StringAssert.Contains(dxe, "rdmsr");
        StringAssert.Contains(dxe, "TXT_ERRORCODE");
        StringAssert.Contains(dxe, "MmioRead32(TXT_SPAD_EXIST)");
        StringAssert.Contains(dxe, "WriteCr4(sample->OriginalCr4)");
        Assert.IsFalse(dxe.Contains("wrmsr", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(dxe.Contains("outb", StringComparison.OrdinalIgnoreCase));

        string packagePath = RepositoryTestFiles.Find("tests", "XeonV3Control.Tests", "LegacyTpm", "TpmTxtGetsecProbePackage.cs");
        string package = File.ReadAllText(packagePath);
        StringAssert.Contains(package, "XeonV3TxtGetsecProbe.ffs");
        StringAssert.Contains(package, "ReadyToBoot");

        string updaterPath = RepositoryTestFiles.Find("tests", "XeonV3Control.Tests", "LegacyTpm", "LegacyTpmPackageBuilder.cs");
        string updater = File.ReadAllText(updaterPath);
        StringAssert.Contains(updater, "LegacyTxtGetsecPackage.InstallOnVolume");
        StringAssert.Contains(updater, "LegacyTxtGetsecPackage.RemoveIfInstalled");

        string readerPath = RepositoryTestFiles.Find("tests", "XeonV3Control.Tests", "LegacyTpm", "UefiTxtGetsecProbeReader.cs");
        string reader = File.ReadAllText(readerPath);
        StringAssert.Contains(reader, "TxtCapableChipsetPresent");
        StringAssert.Contains(reader, "GetsecCapabilitiesExecuted");
        StringAssert.Contains(reader, "AllEnabledProcessorsReportTxtCapableChipset");
        StringAssert.Contains(reader, "Ia32FeatureControlAnd");
        StringAssert.Contains(reader, "PreTxtErrorCode");

    }

    [TestMethod]
    public void TurboBoostCpuPatchRemovalIsExplicitlyGated()
    {
        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        StringAssert.Contains(xaml, "x:Name=\"SaveNavigationItem\"");
        StringAssert.Contains(xaml, "x:Name=\"SavePage\"");

        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "TurboBoost", "TurboBoostView.cs");
        string view = File.ReadAllText(viewPath);
        string undervoltView = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "TurboBoost", "TurboBoostUndervoltView.cs"));
        Assert.IsFalse(undervoltView.Contains("AddS3ResumeSettings", StringComparison.Ordinal));
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetDirectoryName(viewPath)!, "TurboS3ResumeView.cs")));
        string unlockUpdater = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "TurboBoost", "TurboBoostUnlockImageUpdater.cs"));
        StringAssert.Contains(unlockUpdater, "TurboS3ResumeImageUpdater.Synchronize");

        StringAssert.Contains(view, """StackPanel technical = TurboDisclosure("TurboTechnical");""");
        StringAssert.Contains(view, "AddTurboBoostSummary(summary, image);");
        StringAssert.Contains(view, "AddTurboBoostSummary(summary, image);");
        StringAssert.Contains(view, "text[OperationError.CpuPatchRemovalUnsupported] : TurboBoostCpuPatchRemovalStatusText(report)");
        StringAssert.Contains(view, "TurboCheckDriverImageUpdater.Plan");
        StringAssert.Contains(view, "TurboCheckDriverImageUpdater.ApplyFileAsync");
        StringAssert.Contains(view, "TurboBoostSetupImageUpdater.Plan");
        StringAssert.Contains(view, "TurboBoostSetupImageUpdater.ApplyFileAsync");
        StringAssert.Contains(view, "private int iccMax = 2048;");
        StringAssert.Contains(view, "private bool? tStatesDisabled = true;");
        StringAssert.Contains(view, "private string? powerTechnology = \"Custom\";");
        StringAssert.Contains(view, "ItemsSource = new[] { text[\"TurboBoostTStatesDisable\"], text[\"TurboBoostTStatesEnable\"] }");
        StringAssert.Contains(view, "\"Energy Efficient\" => 1,");
        StringAssert.Contains(view, "AddRow(instructions, \"Power Technology\", \"Custom\");");
        Assert.IsFalse(view.Contains("TurboBoostAutomatic", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("Power Technology\", \"Traditional\"", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("UefiTurboCheckReportReader", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("FlashActiveImage", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("TurboBoostBaselineStore", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("TurboBoostEvaluate", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("TurboBoostBenchmark.RunAsync", StringComparison.Ordinal));
        StringAssert.Contains(view, "ShowTurboBoostComparison();");
        string comparison = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "TurboBoost", "TurboBoostComparisonView.cs"));
        StringAssert.Contains(comparison, "TurboBoostBenchmarkWindows.RunAsync(progress, token)");
        StringAssert.Contains(comparison, "TurboBoostComparison.GainPercent(before, after)");
        Assert.IsFalse(comparison.Contains("InstallFileAsync", StringComparison.Ordinal));
        StringAssert.Contains(view, "RenderTurboBoostUnlockActions");
        StringAssert.Contains(view, "TurboBoostUnlockImageUpdater.CanUpdate(image)");
        StringAssert.Contains(view, "!TurboBoostSetupImageUpdater.IsPrepared(image)");
        int removeGate = view.IndexOf("if (TurboCheckDriverImageUpdater.CanRemove(image))", StringComparison.Ordinal);
        int removeCreation = view.IndexOf("var removeButton = new Button", StringComparison.Ordinal);
        int removeInsertion = view.IndexOf("actions.Children.Add(removeButton);", StringComparison.Ordinal);
        int actionsInsertion = view.IndexOf("card.Children.Add(actions);", StringComparison.Ordinal);
        Assert.IsTrue(removeGate >= 0 && removeCreation > removeGate &&
            removeInsertion > removeCreation && actionsInsertion > removeInsertion);
        Assert.IsFalse(view.Contains("IsEnabled = !image.UefiDrivers.Incomplete && copies == 1", StringComparison.Ordinal));
        StringAssert.Contains(view, "TurboBoostUnlockImageUpdater.InstallFileAsync");
        StringAssert.Contains(view, "image.FilePath, destination, image.Sha256, token");
        StringAssert.Contains(view, "TemporaryBiosArtifact.TurboBoostUnlock");
        StringAssert.Contains(view, "TurboCheckDriverRequest.EnsureCurrent");
        StringAssert.Contains(view, "TurboCheckDriverRequest.Remove");
        StringAssert.Contains(view, "TemporaryBiosArtifact.TurboCheckInstall");
        StringAssert.Contains(view, "TemporaryBiosArtifact.TurboCheckUpdate");
        StringAssert.Contains(view, "TemporaryBiosArtifact.TurboCheckRemoval");
        StringAssert.Contains(view, "TemporaryBiosArtifact.CpuPatchRemoval");
        int overviewStatus = view.IndexOf("AddRow(card, text[\"TurboBoostStatus\"]", StringComparison.Ordinal);
        int overviewRemoval = view.IndexOf("AddRow(card, text[\"TurboBoostCpuPatchRemovalStatus\"]", StringComparison.Ordinal);
        int overviewFindings = view.IndexOf("AddRow(card, text[\"TurboBoostFindings\"]", StringComparison.Ordinal);
        Assert.IsTrue(overviewStatus >= 0 && overviewRemoval > overviewStatus && overviewFindings > overviewRemoval);
        Assert.IsFalse(view.Contains("TurboBoostScope", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("CreateCpuPatchRemovalButton", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("button.Click += RemoveCpuPatch;", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("CpuPatchImageUpdater.RemoveFileAsync(", StringComparison.Ordinal));
        StringAssert.Contains(view, "TurboBoostNoticeBar");
        Assert.IsFalse(view.Contains("TurboBoostRemoveConfirmTitle", StringComparison.Ordinal));
        StringAssert.Contains(view, "Task.Run(");
    }

    [TestMethod]
    public void ForeignUnlockCleanupUiExecutesOnlySingleVerifiedForeignFfsWithoutBaseline()
    {
        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "TurboBoost", "TurboBoostView.cs");
        string view = File.ReadAllText(viewPath);

        StringAssert.Contains(view, "TurboBoostForeignUnlockModules");
        StringAssert.Contains(view, "TurboBoostUnlockDisposition");
        StringAssert.Contains(view, "TurboBoostForeignRemovalStatus");
        StringAssert.Contains(view, "TurboBoostForeignProposedAction");
        StringAssert.Contains(view, "TurboBoostUnlockConfidence");
        StringAssert.Contains(view, "plan.Operation == TurboBoostForeignRemovalOperation.RemoveInjectedFfs");
        StringAssert.Contains(view, "TurboBoostForeignUnlockImageUpdater.RemoveInjectedFfsFileAsync(");
        Assert.IsFalse(view.Contains("TurboBoostForeignRemoveConfirmTitle", StringComparison.Ordinal));
        StringAssert.Contains(view, "TurboBoostEmbeddedDiagnosticsTitle");
        StringAssert.Contains(view, "TurboBoostEmbeddedDiagnosticsExplanation");
        StringAssert.Contains(view, "Where(IsEmbeddedTurboBoostDiagnostic)");
        StringAssert.Contains(view, "IsExpanded = false");
        Assert.IsFalse(view.Contains("TurboBoostForeignSelectBaseline", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("TurboBoostForeignUnlockRemovalPlanner.PlanFilesAsync(", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("CurrentTurboBoostForeignPlanning", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("SameFirmwarePath", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("string.Join(text[\"InlineListSeparator\"], finding.MarkerHits)", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("RemoveAllForeign", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("RestoreBaselineFfsFileAsync", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TurboBoostOperationNoticesStayOnTheTurboBoostPage()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "UiOperationKind.RemovingForeignUnlock");
        StringAssert.Contains(source, "UiOperationKind.PreparingTurboBoost");
        StringAssert.Contains(source, "UiOperationKind.UpdatingTurboCheckDriver");
        StringAssert.Contains(source, "SetNotice(TurboBoostNoticeBar, title, message, severity);");
        StringAssert.Contains(source, "TurboBoostNoticeBar.IsOpen = false;");
        StringAssert.Contains(source, "await Task.Yield();");
        Assert.IsFalse(source.Contains("PlanningForeignUnlock", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("turboBoostForeignPlanning", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SecureBootNoticesAreStructuredAndMutationRequiresASafeLayout()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SecureBootView.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "AddSecureBootNotices(");
        StringAssert.Contains(source, "SecureBootIssueHost");
        StringAssert.Contains(source, "IsClosable = false");
        StringAssert.Contains(source, "Title = notice.Title");
        StringAssert.Contains(source, "Message = notice.Message");
        StringAssert.Contains(source, "BiosImage updatedImage = await Task.Run(async () =>");
        StringAssert.Contains(source, "SecureBootImageUpdater.UpdateFileAsync(sourceImage, target, token)");
        StringAssert.Contains(source, "if (managedLayoutAvailable && maintenanceRequired && !mutationBlocked)");
        StringAssert.Contains(source, "Content = IconText(UiGlyphs.UpdateCertificate, text[\"CertUpdate\"])");
        StringAssert.Contains(source, "repairButton.Click += RepairSecureBoot;");
        StringAssert.Contains(source, "if (report.HasUnretainedLegacy)");
        StringAssert.Contains(source, "report.IsRetainedCompatibility(certificate)");
        StringAssert.Contains(source, "text[\"CertRetainedCompatibility\"]");
        Assert.IsFalse(source.Contains("UpdateCertificates", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("SecureBootNoticeText", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("CompactStatus", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("IsEnabled = maintenanceRequired", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SecureBootOperationNoticesStayOnTheSecureBootPage()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "ShowOperationNotice(operationKind, string.Empty, text[\"Cancelled\"]");
        StringAssert.Contains(source, "ShowOperationError(operationKind, error);");
        StringAssert.Contains(source, "operationKind == UiOperationKind.UpdatingCertificates");
        StringAssert.Contains(source, "SetNotice(SecureBootNoticeBar, title, message, severity);");
    }

    [TestMethod]
    public void TemporaryFirmwareUsesFriendlyUiNamesAndDoesNotExposeInternalPaths()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "ImageSourceKind.UpdatedImage => text[\"SourceModifiedName\"]");
        StringAssert.Contains(source, "ImageSourceKind.FullSpi or ImageSourceKind.PartialSpi or ImageSourceKind.BiosRegion => text[\"SourceSystemName\"]");
        StringAssert.Contains(source, "source == ImageSourceKind.UpdatedImage && !string.IsNullOrWhiteSpace(activeInputPath)");
        StringAssert.Contains(source, "source == ImageSourceKind.File ? ActiveFileTooltip(image) : displayName");
        StringAssert.Contains(source, "ImageSourceKind.UpdatedImage => previousInputPath");
        StringAssert.Contains(source, "ImageSourceKind.UpdatedImage => previousPackageEntry");
        StringAssert.Contains(source, "? previousDumpRegions");
        StringAssert.Contains(source, "AddImageActionButtons(summary, activeInputPath ?? image.FilePath, image.Sha256);");
        StringAssert.Contains(source, "Name = \"AnalysisImageActions\"");
        StringAssert.Contains(source, "data.SetText(path);");
        StringAssert.Contains(source, "Windows.System.Launcher.LaunchFolderAsync(");
        StringAssert.Contains(source, "await StorageFolder.GetFolderFromPathAsync(directory))");
    }

    [TestMethod]
    public void SecureBootSummaryUsesRequestedCompactTitle()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Localization", "ru-RU.json");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "\"SecureBootSummary\": \"Secure Boot\"");
    }

    [TestMethod]
    public void SecureBootRepairCopyDoesNotRequireManualPlatformKeyEnrollment()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Localization", "ru-RU.json");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "\"CertUpdate\": \"Исправить Secure Boot\"");
        Assert.IsFalse(source.Contains("зарегистрировать доверенный PK", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(source.Contains("регистрирует Platform Key", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(source.Contains("Регистрация доверенного Platform Key", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void PartialSpiWarningDoesNotContainProgrammingDisclaimer()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Localization", "ru-RU.json");
        string source = File.ReadAllText(path);

        Assert.IsFalse(source.Contains("Этот файл нельзя считать полным резервным образом для программирования", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ManagementEngineOnlyReadRestrictionIsExplainedOnIntelMePage()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, ".Where(region => region.Kind != FlashRegionKind.ME)");
        StringAssert.Contains(source, "managementEngineIsTheOnlyUnreadableRegion");
        StringAssert.Contains(source, "if (!managementEngineIsTheOnlyUnreadableRegion)");
        string view = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "IntelMeView.cs"));
        StringAssert.Contains(view, "IntelEngineAvailability.UnreadableRegion => \"IntelMeUnavailableUnreadableRegion\"");
    }

    [TestMethod]
    public void LegacyPreferencesAreMigratedIntoCombinedSchemaOnRead()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "UserPreferences.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "LegacyLanguageValueName");
        StringAssert.Contains(source, "LegacyThemeValueName");
        StringAssert.Contains(source, "_ = TryPersist(preferences.Culture, preferences.Theme, out _);");
        StringAssert.Contains(source, "TryDeleteLegacyValue(key, LegacyLanguageValueName)");
        StringAssert.Contains(source, "TryDeleteLegacyValue(key, LegacyThemeValueName)");
    }

    [TestMethod]
    public void SettingsItemCanRestoreThePreviousWorkspacePage()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "private WorkspacePage pageBeforeSettings = WorkspacePage.Source;");
        StringAssert.Contains(source, "args.IsSettingsInvoked");
        StringAssert.Contains(source, "currentPage != WorkspacePage.Settings");
        StringAssert.Contains(source, "CloseSettings();");
        StringAssert.Contains(source, "pageBeforeSettings = currentPage;");
        StringAssert.Contains(source, "private void CloseSettings() => NavigateTo(pageBeforeSettings);");
    }


    [TestMethod]
    public void ResponsiveLayoutIsCalculatedFromTheContentViewport()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "private void ContentScrollerSizeChanged");
        StringAssert.Contains(source, "RegisterPropertyChangedCallback(ScrollViewer.ViewportWidthProperty");
        StringAssert.Contains(source, "ResponsiveLayout.Calculate(");
        StringAssert.Contains(source, "UiResourceKeys.LayoutActionCardsTwoColumnMinWidth");
        StringAssert.Contains(source, "bool useFullViewport = currentPage == WorkspacePage.Analysis;");
        StringAssert.Contains(source, "ContentPanel.MaxWidth = useFullViewport ? double.PositiveInfinity : maxContentWidth;");
        StringAssert.Contains(source, "ContentPanel.Width = layout.ContentWidth;");
        int navigation = source.IndexOf("private void NavigateTo(WorkspacePage page)", StringComparison.Ordinal);
        int selectionSync = source.IndexOf("private void SynchronizeNavigationSelection()", StringComparison.Ordinal);
        StringAssert.Contains(source[navigation..selectionSync], "ApplyResponsiveLayout(ContentScroller.ActualWidth);");
        StringAssert.Contains(source, "Grid.SetRow(SystemCard, layout.UseTwoColumnActions ? 0 : 1);");
        StringAssert.Contains(source, "Grid.SetColumn(SystemCard, layout.UseTwoColumnActions ? 1 : 0);");
    }

    [TestMethod]
    public void SystemDumpDistinguishesFullPartialAndBiosFallbackSources()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "FirmwareReadScope.FullSpi => ImageSourceKind.FullSpi");
        StringAssert.Contains(source, "FirmwareReadScope.PartialSpi => ImageSourceKind.PartialSpi");
        StringAssert.Contains(source, "_ => ImageSourceKind.BiosRegion");
        StringAssert.Contains(source, "activeSource == ImageSourceKind.BiosRegion");
        StringAssert.Contains(source, "? \"NoRegionsBiosRegion\"");
    }

    [TestMethod]
    public void BiosInformationUsesOnlyTheAnalyzedFirmwareImageIdentity()
    {
        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main, "ShowFirmwareImageIdentity(image, activeSource.Value);");
        StringAssert.Contains(main, "FirmwareImageIdentity identity = image.FirmwareIdentity;");
        StringAssert.Contains(main, """StackPanel bios = Card(grid, text["BiosInformation"]);""");
        StringAssert.Contains(main, "IdentityValue(identity.BiosManufacturer, false, false)");
        StringAssert.Contains(main, "IdentityValue(identity.BiosVersion, identity.BiosMessageUnreadable, false)");
        StringAssert.Contains(main, "IdentityReleaseDate(identity)");
        StringAssert.Contains(main, """StackPanel board = Card(grid, text["SystemBoard"]);""");
        StringAssert.Contains(main, "identity.BoardManufacturer,");
        StringAssert.Contains(main, """AddRow(board, text["BoardModel"], IdentityValue(""");
        StringAssert.Contains(main, "identity.BoardName,");
        StringAssert.Contains(main, "identity.BoardVersion,");
        StringAssert.Contains(main, "IdentityValue(identity.BoardSerialNumber, false, true)");
        StringAssert.Contains(main, "IdentityImageScope");
        StringAssert.Contains(main, "Glyph = UiGlyphs.Info");
        string design = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Layout", "UiDesign.cs"));
        StringAssert.Contains(design, """Info = "\uE946";""");
        StringAssert.Contains(main, "FirmwareImageIdentity.TryParseBiosReleaseDate(identity.BiosReleaseDate, out DateOnly date)");
        StringAssert.Contains(main, "date.ToString(text[\"BiosReleaseDateFormat\"], text.Culture)");
        Assert.IsFalse(main.Contains("IdentityValue(identity.BiosReleaseDate)", StringComparison.Ordinal));
        Assert.IsFalse(main.Contains("SystemFirmwareIdentity", StringComparison.Ordinal));
        Assert.IsFalse(main.Contains("SystemFirmwareIdentityReader", StringComparison.Ordinal));
        Assert.IsFalse(main.Contains("PreferSystemIdentity", StringComparison.Ordinal));
        string appDirectory = Path.GetDirectoryName(mainPath)!;
        Assert.IsFalse(File.Exists(Path.Combine(appDirectory, "SystemFirmwareIdentity.cs")));

        string imageReaderPath = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Images", "FirmwareImageIdentity.cs");
        string imageReader = File.ReadAllText(imageReaderPath);
        StringAssert.Contains(imageReader, "BIOS Message:");
        StringAssert.Contains(imageReader, "$FID");
        StringAssert.Contains(imageReader, "firmware-board-identities.json");
        Assert.IsFalse(imageReader.Contains("DllImport", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AnalysisPageSurfacesCompactStatusWarningsAndReadableIdentityDetails()
    {
        string main = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        string app = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "App.xaml"));

        int statusSummary = main.IndexOf(
            "Results.Children.Add(BuildAnalysisStatusSummary(image));",
            StringComparison.Ordinal);
        int summaryCard = main.IndexOf(
            "ShowFirmwareImageIdentity(image, activeSource.Value);",
            StringComparison.Ordinal);
        Assert.IsTrue(statusSummary >= 0 && summaryCard > statusSummary,
            "The compact warning summary must precede the image information card.");
        StringAssert.Contains(main,
            "BuildSecureBootNotices(secureBootReport, includeMissingCertificates: false, includeUpdateBlocked: false)");
        StringAssert.Contains(main, "AnalysisSecureBootWarningsFormat");
        StringAssert.Contains(main, "AnalysisSecureBootErrorsFormat");
        StringAssert.Contains(main, "AnalysisSecureBootErrorsAndWarningsFormat");
        StringAssert.Contains(main, "UefiDriverNoKnownIssuesNoticeTitle");
        StringAssert.Contains(main, "AnalysisUefiAttentionFormat");
        StringAssert.Contains(main, "AnalysisUefiIncomplete");
        StringAssert.Contains(main, "AnalysisUefiNoDrivers");
        StringAssert.Contains(main, "private InfoBar BuildAnalysisStatusSummary");
        StringAssert.Contains(main, "Style = UiResources.Get<Style>(UiResourceKeys.AnalysisSummaryInfoBarStyle),");
        StringAssert.Contains(main, """Title = text["AnalysisSecuritySummary"],""");
        StringAssert.Contains(main, "IsIconVisible = false,");
        StringAssert.Contains(main, "UiResourceKeys.LayoutAnalysisStatusMaxWidth");
        StringAssert.Contains(main, """var grid = new Grid { Name = "AnalysisIdentityCards" };""");
        StringAssert.Contains(main, """StackPanel summary = Card(grid, text["Summary"]);""");
        StringAssert.Contains(main,
            "UseResponsiveCards(grid, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 3);");
        StringAssert.Contains(main, "UseResponsiveCards(features,");
        StringAssert.Contains(main, "groups.Children.Add(AnalysisStatusGroup(");
        StringAssert.Contains(main,
            """text["SecureBootSummary"], secureBootSeverity, [secureBootSummary], ShowSecureBootPage""");
        StringAssert.Contains(main,
            """text["UefiDriversSummary"], driverSeverity, driverSummaries, ShowDriversPage""");
        StringAssert.Contains(main, "text[\"Checks\"], structureSeverity");
        StringAssert.Contains(main, "AnalysisStructureNoKnownIssues");
        StringAssert.Contains(main, "structureIssues.Count == 0 ? [text[\"AnalysisStructureNoKnownIssues\"]]");
        StringAssert.Contains(main, "ShowStructureDetailsPage");
        StringAssert.Contains(main, "text[\"AnalysisTpmSummary\"], tpmSeverity");
        StringAssert.Contains(main, "text[\"AnalysisSmartFanSummary\"], smartFanSeverity");
        StringAssert.Contains(main, "text[\"AnalysisTurboBoostSummary\"], turboSeverity");
        StringAssert.Contains(main, "ShowTpmPage");
        StringAssert.Contains(main, "ShowPersonalizationPage");
        StringAssert.Contains(main, "ShowTurboBoostPage");
        StringAssert.Contains(main, "groups.Children[0] is not Grid secureBoot");
        StringAssert.Contains(main, "groups.Children[5] is not Grid turboBoost");
        StringAssert.Contains(main, "UseResponsiveCards(groups, 240, maxColumns: 3);");
        StringAssert.Contains(main, "secureBootWarnings > 0 || secureBootReport.Incomplete");
        StringAssert.Contains(main, "driverAttention > 0 || driverReport.Incomplete");
        StringAssert.Contains(main, "Margin = new Thickness(0, 4, 0, 8)");
        StringAssert.Contains(main, "Style = UiResources.Get<Style>(styleKey),");
        StringAssert.Contains(main, "var details = new HyperlinkButton");
        StringAssert.Contains(main, """string caption = text["ShowDetails"];""");
        StringAssert.Contains(main, """string.Format(text.Culture, text["InlinePairFormat"], caption, title)""");
        StringAssert.Contains(main, "grid.SizeChanged +=");

        StringAssert.Contains(main, "AddImageActionButtons(summary, activeInputPath ?? image.FilePath, image.Sha256);");
        StringAssert.Contains(main, """string caption = text["Sha256Copy"];""");
        StringAssert.Contains(main, "TextWrapping = TextWrapping.NoWrap,");
        StringAssert.Contains(main, "AutomationProperties.SetHelpText(button, tooltip);");
        StringAssert.Contains(main, "MinHeight = 32");
        Assert.IsFalse(main.Contains("CreateRow(text[\"Sha256\"]", StringComparison.Ordinal));
        StringAssert.Contains(main, "package.SetText(sha256);");
        StringAssert.Contains(main, "ShowStatus(text[\"Error\"], errorText, InfoBarSeverity.Error);");
        StringAssert.Contains(main, "SetActionButtonFeedback(button, copied: true, successText);");
        StringAssert.Contains(main, "label.Opacity = copied ? 0 : 1;");
        StringAssert.Contains(main, "check.Visibility = copied ? Visibility.Visible : Visibility.Collapsed;");
        StringAssert.Contains(main, "AutomationEvents.LiveRegionChanged");
        StringAssert.Contains(main,
            "Width = new GridLength(UiResources.Get<double>(UiResourceKeys.LayoutRowLabelWidth))");
        Assert.IsFalse(main.Contains("LayoutRowLabelMaxWidth", StringComparison.Ordinal));

        StringAssert.Contains(app, "x:Key=\"LayoutRowLabelWidth\">160</x:Double>");
        Assert.IsFalse(app.Contains("x:Key=\"StatusSummary", StringComparison.Ordinal));
        StringAssert.Contains(app, "x:Key=\"InfoBarSuccessSeverityBackgroundBrush\"");
        StringAssert.Contains(app, "Color=\"{ThemeResource CardBackgroundFillColorDefault}\"");
        StringAssert.Contains(main, "text[\"IdentityNotPresent\"]");
        StringAssert.Contains(main, "text[\"IdentityNotSpecified\"]");
        StringAssert.Contains(main, "text[\"IdentityReadError\"]");
        StringAssert.Contains(main, "text[\"IdentityUnrecognizedValueFormat\"]");
    }

    [TestMethod]
    public void MainContentAndStatusAreCenteredWithinTheNavigationViewport()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string source = File.ReadAllText(path);

        int contentPanel = source.IndexOf("x:Name=\"ContentPanel\"", StringComparison.Ordinal);
        int statusHost = source.IndexOf("x:Name=\"StatusHost\"", StringComparison.Ordinal);
        Assert.IsTrue(contentPanel >= 0);
        Assert.IsTrue(statusHost >= 0);
        StringAssert.Contains(source[contentPanel..], "HorizontalAlignment=\"Center\"");
        string statusMarkup = source[statusHost..Math.Min(source.Length, statusHost + 700)];
        StringAssert.Contains(statusMarkup, "HorizontalAlignment=\"Center\"");
        StringAssert.Contains(statusMarkup, "VerticalAlignment=\"Bottom\"");
        StringAssert.Contains(statusMarkup, "Canvas.ZIndex=\"1\"");
        Assert.IsFalse(statusMarkup.Contains("Grid.Row=\"1\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SecureBootUiUsesManagedStoresAndCentersCurrentImageStatus()
    {
        string codePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string code = File.ReadAllText(codePath);
        StringAssert.Contains(code, "SecureBootReport secureBootReport = image.ManagedSecureBoot ?? image.SecureBoot;");
        StringAssert.Contains(code, "ShowSecureBootDetails(secureBootReport, image.ManagedSecureBoot is not null);");

        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        int label = xaml.IndexOf("x:Name=\"CurrentFileLabel\"", StringComparison.Ordinal);
        Assert.IsTrue(label >= 0);
        int dot = xaml.IndexOf("x:Name=\"CurrentFileDot\"", StringComparison.Ordinal);
        Assert.IsTrue(dot >= 0, "The current-image status chip needs its accent dot.");
        string footer = xaml[..xaml.IndexOf("</NavigationView.PaneFooter>", StringComparison.Ordinal)];
        StringAssert.Contains(footer, "HorizontalAlignment=\"Center\"");
    }

    [TestMethod]
    public void FilePickerAndDropUseUnifiedImageOrPackagePipeline()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "FirmwarePackageLoader.SupportedInputExtensions");
        StringAssert.Contains(source, "FirmwarePackageLoader.HasSupportedInputExtension(path)");
        StringAssert.Contains(source, "FirmwarePackageLoader.IsPackagePath(path)");
        StringAssert.Contains(source, "FirmwarePackageLoader.InspectAsync(path, token)");
        StringAssert.Contains(source, "SelectPackageCandidateAsync(package.Candidates)");
        StringAssert.Contains(source, "MaterializePackageCandidateAsync(selected, token)");
        StringAssert.Contains(source, "packageEntry: selected.LogicalPath");

        string packagePath = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Images", "FirmwarePackage.cs");
        string packageSource = File.ReadAllText(packagePath);
        Assert.IsFalse(packageSource.Contains("Process.Start", StringComparison.Ordinal));
        Assert.IsFalse(packageSource.Contains("ProcessStartInfo", StringComparison.Ordinal));
        Assert.IsFalse(packageSource.Contains("tar.exe", StringComparison.OrdinalIgnoreCase));
    }
    [TestMethod]
    public void SourcePickerOffersExplicitCategoriesAndKeepsDropHintSeparate()
    {
        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        Assert.IsFalse(xaml.Contains("FileTypeFilterComboBox", StringComparison.Ordinal));
        StringAssert.Contains(xaml, "x:Name=\"DropHint\"");

        string codePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string code = File.ReadAllText(codePath);
        StringAssert.Contains(code, "IReadOnlyList<SystemFileOpenDialog.Filter> OpenFileFilters()");
        StringAssert.Contains(code, "text[\"FileTypeAllSupported\"]");
        StringAssert.Contains(code, "text[\"FileTypeBiosImages\"]");
        StringAssert.Contains(code, "text[\"FileTypeArchives\"]");
        StringAssert.Contains(code, "text[\"FileTypeManufacturerPackages\"]");
        StringAssert.Contains(code, "SystemFileOpenDialog.PickSingleFile(hwnd, OpenFileFilters())");
        Assert.IsFalse(code.Contains("FileTypeChoices", StringComparison.Ordinal));
        Assert.IsFalse(code.Contains("FileOpenPicker", StringComparison.Ordinal));
        StringAssert.Contains(code, "FileHint.Text = text[\"FileHint\"];");
        StringAssert.Contains(code, "DropHint.Text = text[\"DropBiosHere\"];");

        string dialogPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SystemFileOpenDialog.cs");
        string dialog = File.ReadAllText(dialogPath);
        StringAssert.Contains(dialog, "Guid(\"42F85136-DB7E-439C-85F1-E4075D135FC8\")");
        StringAssert.Contains(dialog, "void SetFileTypes(uint count");
        StringAssert.Contains(dialog, "dialog.SetFileTypes(");
        StringAssert.Contains(dialog, "string.Join(';', patterns)");
        Assert.IsFalse(dialog.Contains("DllImport", StringComparison.Ordinal));
        Assert.IsFalse(dialog.Contains("LibraryImport", StringComparison.Ordinal));
    }

    [TestMethod]
    public void LongOperationsDisableWorkspaceNavigationAndContentUntilCompletion()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path).ReplaceLineEndings("\n");

        StringAssert.Contains(source, "private void UpdateInteractionState()");
        StringAssert.Contains(source, "bool idle = operation is null;");
        StringAssert.Contains(source, "ContentScroller.IsEnabled = idle;");
        StringAssert.Contains(source, "SourceNavigationItem.IsEnabled = idle;");
        StringAssert.Contains(source, "AnalysisNavigationItem.IsEnabled = idle && imageAvailable;");
        StringAssert.Contains(source, "settingsItem.IsEnabled = idle;");
        StringAssert.Contains(source, "OpenButton.IsEnabled = idle;");
        StringAssert.Contains(source, "ReadButton.IsEnabled = idle;");
        StringAssert.Contains(source, "CancelButton.IsEnabled = !idle;");
        StringAssert.Contains(source, "if (operation is not null)\n        {\n            SynchronizeNavigationSelection();");
        StringAssert.Contains(source, "if (operation is not null || navigationSync || !args.IsSettingsInvoked");
        StringAssert.Contains(source, "UpdateInteractionState();\n        UpdateFileDropAvailability();");
    }

    [TestMethod]
    public void DragAndDropUsesTheContentAreaOnAnyPage()
    {
        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        int root = xaml.IndexOf("x:Name=\"Root\"", StringComparison.Ordinal);
        int sourcePage = xaml.IndexOf("x:Name=\"SourcePage\"", StringComparison.Ordinal);
        Assert.IsTrue(root >= 0 && sourcePage > root);
        string rootMarkup = xaml[root..sourcePage];
        Assert.IsFalse(rootMarkup.Contains("DragOver=\"SourceDragOver\"", StringComparison.Ordinal));
        Assert.IsFalse(rootMarkup.Contains("Drop=\"SourceDrop\"", StringComparison.Ordinal));

        string sourceMarkup = xaml[sourcePage..Math.Min(xaml.Length, sourcePage + 500)];
        StringAssert.Contains(sourceMarkup, "DragOver=\"SourceDragOver\"");
        StringAssert.Contains(sourceMarkup, "Drop=\"SourceDrop\"");

        string codePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string code = File.ReadAllText(codePath);
        StringAssert.Contains(code, "bool enabled = operation is null;");
        StringAssert.Contains(code, "SourcePage.AllowDrop = enabled && currentPage == WorkspacePage.Source;");
        StringAssert.Contains(code, "IsSourcePageDropPoint");
        StringAssert.Contains(code, "ContentScroller.TransformToVisual(Root)");
        StringAssert.Contains(code, "Root.XamlRoot?.RasterizationScale");
        StringAssert.Contains(code, "DropReplaceTitle");
        Assert.IsFalse(code.Contains("Root.AllowDrop", StringComparison.Ordinal));

        string elevatedPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "ElevatedFileDropTarget.cs");
        string elevated = File.ReadAllText(elevatedPath);
        StringAssert.Contains(elevated, "Func<int, int, bool> acceptsPoint");
        StringAssert.Contains(elevated, "DragQueryPoint(dropHandle, out Native.Point point)");
        StringAssert.Contains(elevated, "return acceptsPoint(point.X, point.Y);");
    }

    [TestMethod]
    public void FailedFileImportPreservesActiveSessionUntilSuccessfulReplacement()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);
        int start = source.IndexOf("private async Task LoadFileAsync", StringComparison.Ordinal);
        int end = source.IndexOf("private async Task<FirmwarePackageCandidate?>", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start);
        Assert.IsFalse(source[start..end].Contains("ResetActiveImageState();", StringComparison.Ordinal));
        StringAssert.Contains(source[start..end], "ShowImage(rawImage, ImageSourceKind.File");
        StringAssert.Contains(source, "private async void ReadSystem");
        int readSystem = source.IndexOf("private async void ReadSystem", StringComparison.Ordinal);
        int runOperation = source.IndexOf("await RunOperation", readSystem, StringComparison.Ordinal);
        Assert.IsTrue(source[readSystem..runOperation].Contains("ResetActiveImageState();", StringComparison.Ordinal));
    }

    [TestMethod]
    public void AnalysisResultsArePersistentAndTurboBoostStatusesUseWarningSeverity()
    {
        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main, "private InfoBar Notice(string title, string message, InfoBarSeverity severity, bool isClosable = false)");
        StringAssert.Contains(main, "IsClosable = isClosable");

        string turboPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "TurboBoost", "TurboBoostView.cs");
        string turbo = File.ReadAllText(turboPath);
        int detectedStart = turbo.IndexOf("TurboBoostUnlockStatus.Detected => Notice(", StringComparison.Ordinal);
        int possibleStart = turbo.IndexOf("TurboBoostUnlockStatus.Possible => Notice(", detectedStart, StringComparison.Ordinal);
        Assert.IsTrue(detectedStart >= 0 && possibleStart > detectedStart);
        StringAssert.Contains(turbo[detectedStart..possibleStart], "InfoBarSeverity.Warning");

        int notDetectedStart = turbo.IndexOf("TurboBoostUnlockStatus.NotDetected => Notice(", StringComparison.Ordinal);
        int fallbackStart = turbo.IndexOf("_ => Notice(", notDetectedStart, StringComparison.Ordinal);
        Assert.IsTrue(notDetectedStart >= 0 && fallbackStart > notDetectedStart);
        StringAssert.Contains(turbo[notDetectedStart..fallbackStart], "InfoBarSeverity.Warning");
    }

    [TestMethod]
    public void ThemeChangesReapplyWindowIconAndSettingsControlsAreNamedForAutomation()
    {
        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main, "AppWindow.SetIcon(MaterializeWindowIcon())");
        StringAssert.Contains(main, "GetManifestResourceStream(\"XeonV3Control.window-icon\")");
        StringAssert.Contains(main, "temporary.WindowIconPath");

        string settingsPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SettingsView.cs");
        string settings = File.ReadAllText(settingsPath);
        StringAssert.Contains(settings, "AutomationProperties.SetName(LanguageComboBox, text[\"LanguageSetting\"])");
        StringAssert.Contains(settings, "AutomationProperties.SetName(ThemeComboBox, text[\"ThemeSetting\"])");
        StringAssert.Contains(settings, "Root.RequestedTheme = ElementThemeFor(theme);");
        StringAssert.Contains(settings, "ApplyWindowIcon();");

        string projectPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "XeonV3Control.App.csproj");
        string project = File.ReadAllText(projectPath);
        StringAssert.Contains(project, "EmbeddedResource Include=\"Assets/XeonV3Control.ico\" LogicalName=\"XeonV3Control.window-icon\"");
    }

    [TestMethod]
    public void NavigationRestoresPageScrollAndShowsCompactImageContext()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);
        StringAssert.Contains(source, "pageScrollOffsets[currentPage] = ContentScroller.VerticalOffset;");
        StringAssert.Contains(source, "pageScrollOffsets.TryGetValue(page, out double savedOffset)");
        StringAssert.Contains(source, "CurrentImageContextLabel.Visibility = hasImage && !expanded");
        StringAssert.Contains(source, "pageScrollOffsets.Clear();");

        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);
        StringAssert.Contains(xaml, "x:Name=\"CurrentImageContextLabel\"");
        StringAssert.Contains(xaml, "TextTrimming=\"CharacterEllipsis\"");
    }

    [TestMethod]
    public void DriverDetailsAndFirmwareVolumesAreProgressivelyDiscoverable()
    {
        string driversPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "DriversView.cs");
        string drivers = File.ReadAllText(driversPath);
        StringAssert.Contains(drivers, "Content = text[\"ShowDetails\"]");
        StringAssert.Contains(drivers, "details.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;");
        StringAssert.Contains(drivers, "AddDriverExtendedDetails(details, driver);");

        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main, "AddFirmwareVolumePager(volumes, image.Volumes);");
        StringAssert.Contains(main, "FirmwareVolumeDisplayProgress");
        StringAssert.Contains(main, "ShowMoreFirmwareVolumes");
    }

    [TestMethod]
    public void SaveVerifiesExactBytesBeforePublishingTheImageFile()
    {
        string savePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SaveView.cs");
        string save = File.ReadAllText(savePath);
        StringAssert.Contains(save, "activeImage is not BiosImage image");
        StringAssert.Contains(save, "SystemFileSaveDialog.PickFile");
        StringAssert.Contains(save, "await SaveVerifiedAsync(image, destination, token);");
        StringAssert.Contains(save, "BiosImageLoader.ReadVerifiedBytesAsync(image, token)");
        StringAssert.Contains(save, "IsSourceImagePath(image, destination)");
        int verify = save.IndexOf("SHA256.HashDataAsync(verify, token)", StringComparison.Ordinal);
        int publish = save.IndexOf("File.Move(partial, full, overwrite: true)", StringComparison.Ordinal);
        Assert.IsTrue(verify >= 0 && publish > verify);
    }

    [TestMethod]
    public void RamPageUsesGatedInventoryAndActiveImageUnlockWithoutDirectFlash()
    {
        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "RamView.cs");
        string view = File.ReadAllText(viewPath);
        StringAssert.Contains(view, "ShowMemoryInventory(image);");
        StringAssert.Contains(view, "ShowMemoryTimings(source, image, report);");
        StringAssert.Contains(view, "ShowNumaTopology(source, image);");
        StringAssert.Contains(view, "ShowMemoryMap();");
        StringAssert.Contains(view, "ShowMemoryUnlock(source, image, report);");
        StringAssert.Contains(view, "ShowMemoryStability();");
        StringAssert.Contains(view, "MemoryBoardGate.Evaluate(image, X99HostProbe.IsX99Host())");
        StringAssert.Contains(view, "RamInventoryTitle");
        StringAssert.Contains(view, "RamFrequency");
        StringAssert.Contains(view, "RamMemoryMapTitle");
        StringAssert.Contains(view, "SystemMemoryMapReader.Read()");
        StringAssert.Contains(view, "NumaTopologyProfile.Inspect(source, image, 0)");
        StringAssert.Contains(view, "ramStabilityHistory");
        Assert.IsFalse(view.Contains("ShowRamMore", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("RamMoreTitle", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("RamMoreList", StringComparison.Ordinal));
        foreach (string culture in LocalizationCatalog.SupportedCultures)
        {
            string localization = File.ReadAllText(RepositoryTestFiles.Find(
                "src", "XeonV3Control.Core", "Localization", culture + ".json"));
            Assert.IsFalse(localization.Contains("\"RamMoreTitle\"", StringComparison.Ordinal), culture);
            Assert.IsFalse(localization.Contains("\"RamMoreList\"", StringComparison.Ordinal), culture);
        }
        StringAssert.Contains(view, "RamTimingsTitle");
        StringAssert.Contains(view, "RamTrainedTimingsUnavailable");
        StringAssert.Contains(view, "RamSpdLiveRead");
        StringAssert.Contains(view, "ThrottleStopDriver.OpenForSmbus(token)");
        StringAssert.Contains(view, "SmbusSpdReader.ReadAll(driver, token)");
        StringAssert.Contains(view, "MemoryTimingUnlock.PrepareFileAsync(image, destination, token)");
        StringAssert.Contains(view, "TemporaryBiosArtifact.RamTimingUnlock");
        StringAssert.Contains(view, "ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Ram);");
        StringAssert.Contains(view, "UiOperationKind.PreparingRamTimingUnlock");
        StringAssert.Contains(view, "UiOperationKind.ReadingMemorySpd");

        Assert.IsFalse(view.Contains("SystemFileSaveDialog", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("File.WriteAllBytes", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("FlashUnlockedRamAsync", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("X99SpiFlasher", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("FlashBios", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("MemoryTimingUnlock.Apply", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("ContentDialog", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("TextBox", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("NumberBox", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("Slider", StringComparison.Ordinal));

        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);
        StringAssert.Contains(main,
            "if (operationKind is UiOperationKind.PreparingRamTimingUnlock or UiOperationKind.ReadingMemorySpd)");
        StringAssert.Contains(main, "RamResults.Children.Clear();");
        Assert.IsFalse(main.Contains("FlashingRamImage", StringComparison.Ordinal));

        string sessionPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SessionLifetime.cs");
        StringAssert.Contains(File.ReadAllText(sessionPath),
            "TemporaryBiosArtifact.RamTimingUnlock => ApplicationIdentity.RamTimingUnlockArtifactPrefix");
        string identityPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "ApplicationIdentity.cs");
        StringAssert.Contains(File.ReadAllText(identityPath),
            "RamTimingUnlockArtifactPrefix = \"ram-timing-unlock\"");
    }


    [TestMethod]
    public void GpuFirmwareActionsRequireTheCurrentLiveDump()
    {
        string setup = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "Views", "SystemSetupView.cs"));
        StringAssert.Contains(setup, "private bool CanAccessLiveGpuState => smokeDirectory is null &&");
        StringAssert.Contains(setup, "ImageSourceKind.FullSpi or ImageSourceKind.PartialSpi or ImageSourceKind.BiosRegion");
        StringAssert.Contains(setup, "CanAccessLiveGpuState && operation is null && ReferenceEquals(activeImage, image)");
        StringAssert.Contains(setup, "ReBarSystemConfigurator.Inspect(image, CanAccessLiveGpuState, ReadVariable)");
        foreach (string action in new[] { "DisarmResidentConfigAsync", "ShowSystemSetupWizardAsync", "ApplyReBarSystemStateAsync" })
        {
            int start = setup.IndexOf("private async Task " + action + "(", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, action);
            int firstStatement = setup.IndexOf('{', start) + 1;
            Assert.IsTrue(setup.AsSpan(firstStatement).TrimStart().StartsWith(
                "if (!CanChangeLiveGpuState(image)) return;", StringComparison.Ordinal), action);
        }
    }

    [TestMethod]
    public void UiSmokeInvokesWorkspaceSaveAndVerifiesTheExplicitExport()
    {
        string main = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        string turbo = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Diagnostics", "Smoke", "TurboBoostSmoke.cs"));
        string save = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "SaveView.cs"));

        StringAssert.Contains(main, "await VerifyManualUndervoltSaveAsync(smokeSource, smokeDirectory)");
        StringAssert.Contains(turbo, "await InvokeAnalysisControlAsync(save)");
        StringAssert.Contains(turbo, "InstalledUndervolt(updated) != expected");
        StringAssert.Contains(turbo, "ReadVerifiedBytesAsync(original)");
        StringAssert.Contains(main, "await VerifyWorkspaceExportAsync(smokeDirectory)");
        StringAssert.Contains(turbo, "await InvokeAnalysisControlAsync(export)");
        StringAssert.Contains(turbo, "ReadVerifiedBytesAsync(imageToExport with { FilePath = exported })");
        StringAssert.Contains(save, "Path.Combine(smokeOutput, \"exported.bin\")");
        StringAssert.Contains(save, "await SaveVerifiedAsync(image, destination, token)");
    }

    [TestMethod]
    public void SavePageFlashesOnlyAfterConfirmationAndDisablesFlashingInSmoke()
    {
        string savePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SaveView.cs");
        string save = File.ReadAllText(savePath);
        Assert.IsFalse(save.Contains("BitLockerReader", StringComparison.Ordinal));
        StringAssert.Contains(save, "flashButton.Click += FlashActiveImage");
        StringAssert.Contains(save, "BiosImageLoader.Analyze(target, image.FilePath)");
        StringAssert.Contains(save, "FlashBios(target, targetImage, biosProgress, token)");
        StringAssert.Contains(save, "IsEnabled = smokeDirectory is null");
        int confirm = save.IndexOf("await ShowDialogAsync(dialog) != ContentDialogResult.Primary", StringComparison.Ordinal);
        int open = save.IndexOf("ThrottleStopDriver.OpenForFirmwareFlash(token, allowEngineFlash: engineChanged,",
            StringComparison.Ordinal);
        Assert.IsTrue(confirm >= 0 && open > confirm);
        int backup = save.IndexOf("ReadVerifiedBytesAsync(backup.Image, token)", StringComparison.Ordinal);
        int allow = save.IndexOf("driver.AllowRs9BiosFlashAfterBackup(backup)", StringComparison.Ordinal);
        Assert.IsTrue(backup > open && allow > backup);
    }

    [TestMethod]
    public void SavePageIncludesChangedEngineOnlyAfterVerifyingFullBackupAndBiosPreflight()
    {
        string save = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "SaveView.cs"));
        StringAssert.Contains(save, "bool engineChanged = EngineRegionChanged(targetImage)");
        StringAssert.Contains(save, "if (engineBackupPath is null)");
        StringAssert.Contains(save, "region.Offset == targetEngine.Offset && region.Length == targetEngine.Length");

        int backup = save.IndexOf("requiredScope: FirmwareReadScope.FullSpi", StringComparison.Ordinal);
        int verify = save.IndexOf("ReadVerifiedBytesAsync(backup.Image, token)", StringComparison.Ordinal);
        int preflight = save.IndexOf("flasher.CheckBiosFlash(target, targetImage, token)", StringComparison.Ordinal);
        int writeEngine = save.IndexOf("flasher.FlashEngineRegion(", StringComparison.Ordinal);
        Assert.IsTrue(backup >= 0 && verify > backup && preflight > verify && writeEngine > preflight);
        StringAssert.Contains(save, "new FlashOutcome(null, engine, backup.Image.FilePath, error, biosStarted)");
        StringAssert.Contains(save, "FlashCombinedBiosUnverified");
        StringAssert.Contains(save, "FlashCombinedBiosNotStarted");

        string driver = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Hardware", "ThrottleStopDriver.cs")).ReplaceLineEndings("\n");
        StringAssert.Contains(driver, "#if DESKTOP_APP\n    internal static ThrottleStopDriver OpenForFirmwareFlash(");
        StringAssert.Contains(driver,
            "engineFlashAllowed && AddressWithinWindow(pendingFlashAddress, length, engineRegionStart, engineRegionEndExclusive)");
    }

    [TestMethod]
    public void AllWorkspacePagesAndNavigationItemsAreDeclared()
    {
        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);

        string[] navigationItems =
        [
            "SourceNavigationItem", "AnalysisNavigationItem", "SecureBootNavigationItem", "DriversNavigationItem",
            "DriveNavigationItem", "ReBarNavigationItem", "TurboBoostNavigationItem", "RamNavigationItem",
            "PersonalizationNavigationItem", "IntelMeNavigationItem", "TpmNavigationItem", "SaveNavigationItem"
        ];
        string[] pages =
        [
            "SourcePage", "AnalysisPage", "SecureBootPage", "DriversPage", "DrivePage", "ReBarPage", "TurboBoostPage",
            "RamPage", "PersonalizationPage", "IntelMePage", "TpmPage", "SavePage"
        ];

        foreach (string name in navigationItems.Concat(pages))
        {
            StringAssert.Contains(xaml, $"x:Name=\"{name}\"");
        }
    }

    [TestMethod]
    public void FirmwareSetupFormIsEnglishOnlyByDesign()
    {
        string path = RepositoryTestFiles.Find("firmware", "TurboUnlockDxe", "SetupMenu.h");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "\"en-US\"");
        Assert.IsFalse(source.Contains("\"ru-RU\"", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("\"uk-UA\"", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("\"zh-CN\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ShellMirrorsTheContentTreeForRightToLeftLanguages()
    {
        string mainPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string main = File.ReadAllText(mainPath);

        // The whole content tree hangs under Root, so mirroring Root.FlowDirection
        // mirrors NavigationView, tables and directional glyphs with it.
        StringAssert.Contains(main, "Root.FlowDirection = text.IsRightToLeft");
        StringAssert.Contains(main, "Microsoft.UI.Xaml.FlowDirection.RightToLeft");
        StringAssert.Contains(main, "Microsoft.UI.Xaml.FlowDirection.LeftToRight");
    }

    [TestMethod]
    public void SecureBootRepairOffersThePlatformKeyPrivateKeyForSaving()
    {
        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "Views", "SecureBootView.cs");
        string view = File.ReadAllText(viewPath);
        StringAssert.Contains(view, "platformKeyPrivateKey = await SecureBootImageUpdater.UpdateFileAsync(sourceImage, target, token)");
        StringAssert.Contains(view, "SavePlatformKeyPrivateKey");
        StringAssert.Contains(view, "SystemFileSaveDialog.PickFile");
        StringAssert.Contains(view, "PemEncoding.Write(\"PRIVATE KEY\", platformKeyPrivateKey)");

        string updaterPath = RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "SecureBoot", "SecureBootImageUpdater.cs");
        string updater = File.ReadAllText(updaterPath);
        StringAssert.Contains(updater, "key.ExportPkcs8PrivateKey()");
        StringAssert.Contains(updater, "out byte[]? platformKeyPrivateKey");
    }

    [TestMethod]
    public void EngineFlashCapturesAndRestoresBoardIdentity()
    {
        string path = RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Platform", "Spi", "X99SpiFlasher.cs");
        string source = File.ReadAllText(path);
        StringAssert.Contains(source, "IntelEngineIdentityInspector.Capture(currentEngine)");
        StringAssert.Contains(source, "IntelEngineIdentityInspector.Restore(targetEngine, capturedIdentity)");
        StringAssert.Contains(source, "LiveEngineSha256");
        StringAssert.Contains(source, "IntelEngineIdentity? CapturedIdentity = null");
    }

    [TestMethod]
    public void NavigationIsGroupedWithUniqueSemanticGlyphs()
    {
        string xaml = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml"));

        // Three groups (BIOS work / security / modifications) marked by two named separators.
        Assert.AreEqual(2, xaml.Split("<NavigationViewItemSeparator ").Length - 1);
        StringAssert.Contains(xaml, "x:Name=\"SecurityGroupSeparator\"");
        StringAssert.Contains(xaml, "x:Name=\"ModificationGroupSeparator\"");

        var glyphs = new List<string>();
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     xaml, @"<NavigationViewItem\.Icon>\s*<FontIcon Glyph=""([^""]+)"""))
        {
            glyphs.Add("font:" + match.Groups[1].Value);
        }
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     xaml,
                     @"<NavigationViewItem\.Icon>\s*<PathIcon\b[^>]*\bData=""([^""]+)""",
                     System.Text.RegularExpressions.RegexOptions.Singleline))
        {
            glyphs.Add("path:" + match.Groups[1].Value);
        }

        Assert.AreEqual(12, glyphs.Count);
        Assert.AreEqual(8, glyphs.Count(item => item.StartsWith("font:", StringComparison.Ordinal)));
        Assert.AreEqual(4, glyphs.Count(item => item.StartsWith("path:", StringComparison.Ordinal)),
            "Drivers, Hard Drive, RAM and Intel ME use recognizable vector icons.");
        Assert.AreEqual(glyphs.Count, glyphs.Distinct(StringComparer.Ordinal).Count(),
            "Every navigation item needs a unique semantic glyph.");
    }

    [TestMethod]
    public void HardDrivePageShowsNvmeStatusAndAppliesDriverOnlyToTheWorkspaceCopy()
    {
        string xaml = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml"));
        StringAssert.Contains(xaml, "x:Name=\"DriveNavigationItem\"");
        StringAssert.Contains(xaml, "x:Name=\"DrivePage\"");
        StringAssert.Contains(xaml, "x:Name=\"DriveHeading\"");
        StringAssert.Contains(xaml, "x:Name=\"DriveSubtitle\"");
        StringAssert.Contains(xaml, "x:Name=\"DriveNoticeBar\"");
        StringAssert.Contains(xaml, "x:Name=\"DriveResults\"");

        string main = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(main, "SetNavigationItemText(DriveNavigationItem, text[\"NavDrive\"]);");
        StringAssert.Contains(main, "DriveHeading.Text = text[\"DriveTitle\"];");
        StringAssert.Contains(main, "DriveSubtitle.Text = text[\"DriveSubtitle\"];");
        StringAssert.Contains(main, "DriveNavigationItem.Visibility = imageNavigationVisibility;");
        StringAssert.Contains(main, "DriveNavigationItem.IsEnabled = idle && imageAvailable;");
        StringAssert.Contains(main, "WorkspacePage.Drive => DriveNavigationItem,");
        StringAssert.Contains(main, "DrivePage.Visibility = page == WorkspacePage.Drive ? Visibility.Visible : Visibility.Collapsed;");
        StringAssert.Contains(main, "ShowDriveDetails(image);");
        StringAssert.Contains(main, "DriveResults.Children.Clear();");
        StringAssert.Contains(main, "SetNotice(DriveNoticeBar, title, message, severity);");
        StringAssert.Contains(main, "NavigateTo(WorkspacePage.Drive);");
        StringAssert.Contains(main, "Hard Drive page failed.");
        StringAssert.Contains(main, "UpdatingNvmeDriver");

        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "DriveView.cs"));
        StringAssert.Contains(view, "NvmeImageUpdater.Inspect(source, image)");
        StringAssert.Contains(view, "NvmeImageUpdater.Inspect(image)");
        StringAssert.Contains(view, "NvmeImageUpdater.InstallFileAsync(");
        StringAssert.Contains(view, "NvmeImageUpdater.RemoveFileAsync(");
        StringAssert.Contains(view, "ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.Drive)");
        StringAssert.Contains(view, "text[\"NvmeInstall\"]");
        StringAssert.Contains(view, "text[\"NvmeInstallAlongside\"]");
        StringAssert.Contains(view, "text[\"NvmeRemove\"]");
        StringAssert.Contains(view, "NvmeCatalog.LicenseText()");
        StringAssert.Contains(view, "TemporaryBiosArtifact.UefiDriverUpdate");
        StringAssert.Contains(view, "SetNotice(DriveNoticeBar, text[\"Completed\"], text[\"NvmeInstalledMessage\"], InfoBarSeverity.Success);");
        StringAssert.Contains(view, "SetNotice(DriveNoticeBar, text[\"Completed\"], text[\"NvmeRemovedMessage\"], InfoBarSeverity.Success);");
        Assert.IsFalse(view.Contains("FlashBios", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("FlashEngine", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("SaveVerifiedAsync", StringComparison.Ordinal));

        string core = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "Nvme", "NvmeImageUpdater.cs"));
        StringAssert.Contains(core, "bool allowAlongsideNative = false");
        StringAssert.Contains(core, "NvmeCatalog.CreateTemplate(");
        StringAssert.Contains(core, "NvmeReason.NativeStackPresent");
        StringAssert.Contains(core, "string.Equals(driver.Name?.Trim(), \"CSMCORE\", StringComparison.OrdinalIgnoreCase)");
        StringAssert.Contains(core, "UefiDriverMutationPlanner.PlanAdd(");
        StringAssert.Contains(core, "UefiFfsMutationPlanner.PlanRemoveExact(");
        StringAssert.Contains(core, "SameUnrelatedDrivers(sourceImage, resultImage)");
    }

    [TestMethod]
    public void CurrentImageStatusChipShowsTheModifiedState()
    {
        string xaml = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml"));
        StringAssert.Contains(xaml, "x:Name=\"CurrentFileDot\"");
        StringAssert.Contains(xaml, "AccentTextFillColorPrimaryBrush");

        string code = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(code, "bool modified = source is ImageSourceKind.UpdatedImage");
        StringAssert.Contains(code, "CurrentImageModified");
        StringAssert.Contains(code, "SystemFillColorCautionBrush");
    }

    [TestMethod]
    public void DropZoneHighlightsAndSecondaryActionsAreStyled()
    {
        string xaml = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml"));
        StringAssert.Contains(xaml, "DragLeave=\"SourceDragLeave\"");
        StringAssert.Contains(xaml, "SecondaryActionButtonStyle");

        string code = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(code, "SourcePage.Background = dragDropHighlight");
        StringAssert.Contains(code, "AccentFillColorDefaultBrush");

        string app = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "App.xaml"));
        StringAssert.Contains(app, "SecondaryActionButtonStyle");

        string save = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "Views", "SaveView.cs"));
        StringAssert.Contains(save, "UiResourceKeys.PrimaryActionButtonStyle");
    }

    [TestMethod]
    public void SettingsProvidesUpdateChecksCommunityLinksAndSupport()
    {
        string xaml = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml"));
        StringAssert.Contains(xaml, "x:Name=\"UpdatesTitle\"");
        StringAssert.Contains(xaml, "x:Name=\"CheckUpdatesButton\" Click=\"CheckUpdatesClicked\"");
        StringAssert.Contains(xaml, "x:Name=\"UpdateGitHubLink\"");
        StringAssert.Contains(xaml, "x:Name=\"UpdateReleaseLink\"");
        StringAssert.Contains(xaml, "NavigateUri=\"https://github.com/SlimRG/XeonV3Control2\"");
        StringAssert.Contains(xaml, "x:Name=\"SupportTelegramContactLink\"");
        StringAssert.Contains(xaml, "NavigateUri=\"https://t.me/SlimRG\"");
        StringAssert.Contains(xaml, "x:Name=\"SupportTelegramPaidLink\"");
        StringAssert.Contains(xaml, "NavigateUri=\"https://t.me/XeonV3Control2\"");

        string settings = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "SettingsView.cs"));
        StringAssert.Contains(settings, "AppUpdateChecker.CheckAsync(current)");
        StringAssert.Contains(settings, "text[\"UpdateAvailableFormat\"]");
        StringAssert.Contains(settings, "text[\"UpdateUpToDateFormat\"]");
        StringAssert.Contains(settings, "text[\"UpdateCheckFailed\"]");
        StringAssert.Contains(settings, "text[\"SupportGitHubStarFree\"]");
        StringAssert.Contains(settings, "text[\"SupportTelegramPaid\"]");
        StringAssert.Contains(settings, "RefreshUpdatesView();");
        StringAssert.Contains(settings, "version.Revision > 0 ? version.ToString(4)");

        string update = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.Core", "Features", "Updates", "AppUpdateChecker.cs"));
        StringAssert.Contains(update, "application/vnd.github+json");
        StringAssert.Contains(update, "UserAgent.ParseAdd");
        StringAssert.Contains(update, "SafeReleaseUrl");
        StringAssert.Contains(update, "Client.GetAsync(ReleasesApiUrl, cancellationToken)");
    }

    [TestMethod]
    public void AnalysisSmartFanWarnsWhenS3ExistsWithoutTheModule()
    {
        string main = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(main, "SmartFanNeedsS3InstallWarning(image)");
        StringAssert.Contains(main, "text[\"SmartFanS3NotInstalledWarning\"]");
        StringAssert.Contains(main, "SmartFanStatus.Available => smartFanS3Warning ? InfoBarSeverity.Warning");

        string smartFan = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "SmartFanView.cs"));
        StringAssert.Contains(smartFan, "image.SleepSupport.State == PlatformSleepSupport.Supported");
        StringAssert.Contains(smartFan, "SmartFanNeedsS3InstallWarning(image)");
        StringAssert.Contains(smartFan, "hasS3Warning != expectS3Warning");
    }

    [TestMethod]
    public void ReleaseSingleFilePackagesXbfFilesForWindows10()
    {
        string project = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "XeonV3Control.App.csproj"));
        StringAssert.Contains(project, "<DisableEmbeddedXbf>true</DisableEmbeddedXbf>");
        StringAssert.Contains(project, "BeforeTargets=\"_ComputeFilesToBundle\"");
        StringAssert.Contains(project, "Include=\"@(ProcessedXamlFiles)\"");
        StringAssert.Contains(project, "Condition=\"'%(ProcessedXamlFiles.Extension)' == '.xbf'\"");
    }

    [TestMethod]
    public void SourcePageEmptyStateIsMergedAndVisuallyDistinct()
    {
        string xaml = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml"));
        StringAssert.Contains(xaml, "x:Name=\"EmptyPanel\"");
        StringAssert.Contains(xaml, "Glyph=\"&#xE7C3;\"");
        StringAssert.Contains(xaml, "Glyph=\"&#xE710;\"");
        StringAssert.Contains(xaml, "LayoutEmptyBadgeGlyphFontSize");
        StringAssert.Contains(xaml, "ControlFillColorDefaultBrush");
        Assert.IsFalse(xaml.Contains("TextOnAccentFillColorPrimaryBrush", StringComparison.Ordinal));

        string code = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        StringAssert.Contains(code, "DropHint.Visibility = available ? Visibility.Visible : Visibility.Collapsed;");
        StringAssert.Contains(code, "SecurityGroupSeparator.Visibility = imageNavigationVisibility;");
        StringAssert.Contains(code, "ModificationGroupSeparator.Visibility = imageNavigationVisibility;");

        string app = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "App.xaml"));
        StringAssert.Contains(app, "SolidBackgroundFillColorTertiaryBrush");
        StringAssert.Contains(app, "ControlStrokeColorDefaultBrush");
    }

    [TestMethod]
    public void ManualUndervoltUsesSignedBoundedInputs()
    {
        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "TurboBoost", "TurboBoostUndervoltView.cs"));
        StringAssert.Contains(view, "ManualOffsetBox(text[\"UndervoltManualCore\"], 0, manualCore)");
        StringAssert.Contains(view, "ManualOffsetBox(text[\"UndervoltManualCache\"], 1, manualCache)");
        StringAssert.Contains(view, "ManualOffsetBox(text[\"UndervoltManualSa\"], 2, manualSa)");
        StringAssert.Contains(view, "Minimum = UndervoltPackage.MinimumOffset(domain)");
        StringAssert.Contains(view, "Maximum = UndervoltPackage.MaximumOffset(domain)");
        StringAssert.Contains(view, "ManualOffsetValue(coreBox, 0) is not int core");
        StringAssert.Contains(view, "ManualOffsetValue(cacheBox, 1) is not int cache");
        StringAssert.Contains(view, "ManualOffsetValue(saBox, 2) is not int sa");
        StringAssert.Contains(view, "double.IsFinite(value)");
        StringAssert.Contains(view, "text[\"UndervoltOffsetOutOfRange\"]");
        foreach (string culture in LocalizationCatalog.SupportedCultures)
        {
            string localization = File.ReadAllText(RepositoryTestFiles.Find(
                "src", "XeonV3Control.Core", "Localization", culture + ".json"));
            StringAssert.Contains(localization, "\"UndervoltOffsetOutOfRange\"");
            StringAssert.Contains(localization, "\"UndervoltManualHint\"");
            StringAssert.Contains(localization, "+120");
            StringAssert.Contains(localization, "+150");
            StringAssert.Contains(localization, "+60");
        }
    }

    [TestMethod]
    public void DrivePageShowsWindowsIntelRaidPathAndLocalizedGuidance()
    {
        string view = File.ReadAllText(RepositoryTestFiles.Find(
            "src", "XeonV3Control.App", "Views", "DriveView.cs"));
        StringAssert.Contains(view, "AddWindowsRaid0PathCard(image);");
        StringAssert.Contains(view, "WindowsRaid0Path.Analyze(image)");
        StringAssert.Contains(view, "card.Name = \"DriveWindowsRaid0Card\";");
        StringAssert.Contains(view, "text[\"Raid0WindowsHowTo\"]");
        StringAssert.Contains(view, "text[\"Raid0WindowsDriverNote\"]");
        foreach (string culture in LocalizationCatalog.SupportedCultures)
        {
            string localization = File.ReadAllText(RepositoryTestFiles.Find(
                "src", "XeonV3Control.Core", "Localization", culture + ".json"));
            StringAssert.Contains(localization, "\"Raid0WindowsTitle\"");
            StringAssert.Contains(localization, "\"Raid0WindowsNoModule\"");
            StringAssert.Contains(localization, "Prepare-Raid0Windows.ps1");
        }
        string script = File.ReadAllText(RepositoryTestFiles.Find(
            "scripts", "Prepare-Raid0Windows.ps1"));
        StringAssert.Contains(script, "Get-AuthenticodeSignature");
        StringAssert.Contains(script, "[CmdletBinding()]");
    }
}
