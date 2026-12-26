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
    public void CaptionButtonsUseSystemForegroundAndGuardCustomization()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "AppWindowTitleBar.IsCustomizationSupported()");
        StringAssert.Contains(source, "ButtonBackgroundColor = Colors.Transparent");
        StringAssert.Contains(source, "ButtonForegroundColor = null");
        StringAssert.Contains(source, "ButtonInactiveForegroundColor = null");
        Assert.IsFalse(source.Contains("Colors.White", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("Colors.Black", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("ActualThemeChanged +=", StringComparison.Ordinal));
        Assert.IsFalse(source.Contains("UpdateTitleBar", StringComparison.Ordinal));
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
        StringAssert.Contains(main, "ShowDriverOverview(image.UefiDrivers);");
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
        Assert.IsFalse(view.Contains("BootLogo", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("ReplaceBootLogo", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("FileTypeImages", StringComparison.Ordinal));
    }

    [TestMethod]
    public void IntelMePageExplainsUnavailableEngineAndTpmOwnsRepairActions()
    {
        string main = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs"));
        string xaml = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml"));
        string view = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "IntelMeView.cs"));
        string tpm = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "TpmView.cs"));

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
        Assert.IsFalse(view.Contains("ShowIntelEngineRepairCard", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains(".FlashEngine(", StringComparison.Ordinal));
        StringAssert.Contains(view, ".FlashEngineRegion(");
        StringAssert.Contains(view, "requiredScope: FirmwareReadScope.FullSpi");
        Assert.IsTrue(view.IndexOf("VerifiedDump.CreateAsync", StringComparison.Ordinal) <
            view.IndexOf("ShowDialogAsync(dialog)", StringComparison.Ordinal));
        Assert.IsTrue(view.IndexOf("ShowDialogAsync(dialog)", StringComparison.Ordinal) <
            view.IndexOf(".FlashEngineRegion(", StringComparison.Ordinal));
        StringAssert.Contains(main, "SetNotice(IntelMeNoticeBar, title, message, severity);");
        Assert.IsFalse(view.Contains("TpmBiosRepairEngineProfiles", StringComparison.Ordinal));
        Assert.IsFalse(view.Contains("ReadLiveEngineFirmware", StringComparison.Ordinal));
        StringAssert.Contains(tpm, "X99SpiFlasher(driver).FlashEngine");
        StringAssert.Contains(tpm, "TpmBiosRepairEngineProfiles.LoadConfiguredMe9FullImage");
        StringAssert.Contains(tpm, "if (!HasUsableIntelEngineRegion())");
        Assert.IsFalse(tpm.Contains("ReadLiveEngineFirmware", StringComparison.Ordinal));
        Assert.IsFalse(tpm.Contains("IntelMeNoticeBar", StringComparison.Ordinal));
        int savePage = xaml.IndexOf("x:Name=\"SavePage\"", StringComparison.Ordinal);
        StringAssert.Contains(xaml[tpmPage..savePage], "x:Name=\"TpmNoticeBar\"");
        StringAssert.Contains(main, "SetNotice(TpmNoticeBar, title, message, severity);");
        foreach (string kind in new[] { "LoadingIntelEngineDonor", "PreparingIntelEngineImage", "FlashingIntelEngine" })
        {
            StringAssert.Contains(tpm, $"ShowOperationError(UiOperationKind.{kind}, error);");
        }
    }

    [TestMethod]
    public void TpmPageShowsFirmwareInformationFromTheImage()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml.cs");
        string source = File.ReadAllText(path);

        StringAssert.Contains(source, "private static readonly bool TpmUiEnabled = true;");
        StringAssert.Contains(source, "TpmNavigationItem.Visibility = TpmUiEnabled ? imageNavigationVisibility : Visibility.Collapsed;");
        StringAssert.Contains(source, "TpmNavigationItem.IsEnabled = TpmUiEnabled && idle && imageAvailable;");
        StringAssert.Contains(source, "if (page == WorkspacePage.Tpm && !TpmUiEnabled)");
        StringAssert.Contains(source, "if (TpmUiEnabled)");
        StringAssert.Contains(source, "ShowTpmOverview(image.TpmFirmware);");
        StringAssert.Contains(source, "ShowTpmDetails(image.TpmFirmware);");
        int renderStart = source.IndexOf("private void RenderActiveImageViews()", StringComparison.Ordinal);
        string render = source[renderStart..];
        StringAssert.Contains(render, "TpmResults.Children.Clear();");
        StringAssert.Contains(render, "TpmNoticeBar.IsOpen = false;");
        StringAssert.Contains(render, "if (currentPage == WorkspacePage.Tpm)");
        StringAssert.Contains(render, "ShowTpmDetails(image.TpmFirmware);");
        StringAssert.Contains(source[..renderStart], "TpmNoticeBar.IsOpen = false;");

        string view = File.ReadAllText(RepositoryTestFiles.Find("src", "XeonV3Control.App", "TpmView.cs"));
        Assert.IsFalse(view.Contains("WindowsTpmReader", StringComparison.Ordinal));
        StringAssert.Contains(view, "report.Descriptor.Transport");
        StringAssert.Contains(view, "TpmAh52Instructions");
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
        StringAssert.Contains(view, "AddTurboBoostSummary(card, image);");
        StringAssert.Contains(view, "AddTurboBoostSummary(summary, image);");
        StringAssert.Contains(view, "text[OperationError.CpuPatchRemovalUnsupported] : TurboBoostCpuPatchRemovalStatusText(report)");
        StringAssert.Contains(view, "TurboCheckDriverImageUpdater.Plan");
        StringAssert.Contains(view, "TurboCheckDriverImageUpdater.ApplyFileAsync");
        StringAssert.Contains(view, "TurboBoostSetupImageUpdater.Plan");
        StringAssert.Contains(view, "TurboBoostSetupImageUpdater.ApplyFileAsync");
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
        Assert.IsFalse(view.Contains("ShowDialogAsync", StringComparison.Ordinal));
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
        StringAssert.Contains(source, "activeSource == ImageSourceKind.UpdatedImage && !string.IsNullOrWhiteSpace(activeInputPath)");
        StringAssert.Contains(source, "source == ImageSourceKind.File ? ActiveFileTooltip(image) : displayName");
        StringAssert.Contains(source, "ImageSourceKind.UpdatedImage => previousInputPath");
        StringAssert.Contains(source, "ImageSourceKind.UpdatedImage => previousPackageEntry");
        StringAssert.Contains(source, "? previousDumpRegions");
        StringAssert.Contains(source, "AddRow(summary, text[\"Path\"], activeInputPath ?? image.FilePath);");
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
        StringAssert.Contains(source, "ResponsiveLayout.Calculate(");
        StringAssert.Contains(source, "UiResourceKeys.LayoutActionCardsTwoColumnMinWidth");
        StringAssert.Contains(source, "ContentPanel.Width = layout.ContentWidth;");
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
        StringAssert.Contains(main, "ShowFirmwareImageIdentity();");
        StringAssert.Contains(main, "FirmwareImageIdentity identity = activeImage?.FirmwareIdentity ?? FirmwareImageIdentity.Empty;");
        StringAssert.Contains(main, "CreateCard(text[\"BiosInformation\"], out StackPanel bios)");
        StringAssert.Contains(main, "IdentityValue(identity.BiosManufacturer, false, false)");
        StringAssert.Contains(main, "IdentityValue(identity.BiosVersion, identity.BiosMessageUnreadable, false)");
        StringAssert.Contains(main, "IdentityReleaseDate(identity)");
        StringAssert.Contains(main, "CreateCard(text[\"SystemBoard\"], out StackPanel board)");
        StringAssert.Contains(main, "identity.BoardManufacturer,");
        StringAssert.Contains(main, "identity.BoardName,");
        StringAssert.Contains(main, "identity.BoardVersion,");
        StringAssert.Contains(main, "IdentityValue(identity.BoardSerialNumber, false, true)");
        StringAssert.Contains(main, "IdentityImageScope");
        StringAssert.Contains(main, "ApplyIdentityCardsLayout();");
        StringAssert.Contains(main, "useTwoColumnIdentityCards");
        StringAssert.Contains(main, "LayoutIdentityCardsTwoColumnMinWidth");
        StringAssert.Contains(main, "FirmwareImageIdentity.TryParseBiosReleaseDate(identity.BiosReleaseDate, out DateOnly date)");
        StringAssert.Contains(main, "date.ToString(\"D\", text.Culture)");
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
            "Results.Children.Add(BuildAnalysisStatusSummary(secureBootReport, image.UefiDrivers));",
            StringComparison.Ordinal);
        int summaryCard = main.IndexOf(
            "var summary = Card(Results, text[\"Summary\"]);",
            StringComparison.Ordinal);
        Assert.IsTrue(statusSummary >= 0 && summaryCard > statusSummary,
            "The compact warning summary must precede the image information card.");
        StringAssert.Contains(main,
            "BuildSecureBootNotices(secureBootReport, includeMissingCertificates: false, includeUpdateBlocked: false)");
        StringAssert.Contains(main, "AnalysisSecureBootWarningsFormat");
        StringAssert.Contains(main, "AnalysisSecureBootErrorsFormat");
        StringAssert.Contains(main, "AnalysisSecureBootErrorsAndWarningsFormat");
        StringAssert.Contains(main, "AnalysisUefiNoKnownIssues");
        StringAssert.Contains(main, "AnalysisUefiAttentionFormat");
        StringAssert.Contains(main, "AnalysisUefiIncomplete");
        StringAssert.Contains(main, "AnalysisUefiNoDrivers");
        StringAssert.Contains(main, "UiGlyphs.StatusWarning");
        StringAssert.Contains(main, "UiGlyphs.StatusError");
        StringAssert.Contains(main, "UiGlyphs.StatusSuccess");
        StringAssert.Contains(main, "UiGlyphs.StatusInfo");

        StringAssert.Contains(main, "AddSha256Row(summary, image.Sha256);");
        StringAssert.Contains(main, "UiResourceKeys.MonospaceTextBlockStyle");
        StringAssert.Contains(main, "if (!Clipboard.SetContentWithOptions(package, null))");
        StringAssert.Contains(main, "ShowStatus(text[\"Error\"], text[\"Sha256CopyFailed\"], InfoBarSeverity.Error);");
        StringAssert.Contains(main, "if (StatusBar.IsOpen && NoticeMessage(StatusBar) == text[\"Sha256CopyFailed\"])");
        StringAssert.Contains(main, "text[\"Sha256Copy\"]");
        StringAssert.Contains(main, "text[\"Sha256Copied\"]");
        StringAssert.Contains(main,
            "Width = new GridLength(UiResources.Get<double>(UiResourceKeys.LayoutRowLabelWidth))");
        Assert.IsFalse(main.Contains("LayoutRowLabelMaxWidth", StringComparison.Ordinal));

        StringAssert.Contains(app, "x:Key=\"LayoutRowLabelWidth\">160</x:Double>");
        StringAssert.Contains(app, "x:Key=\"LayoutIdentityCardsTwoColumnMinWidth\">900</x:Double>");
        StringAssert.Contains(app, "x:Key=\"StatusSummarySuccessBorderStyle\"");
        StringAssert.Contains(app, "x:Key=\"StatusSummaryWarningBorderStyle\"");
        StringAssert.Contains(app, "x:Key=\"StatusSummaryErrorBorderStyle\"");
        StringAssert.Contains(app,
            "Value=\"{ThemeResource SystemFillColorSuccessBrush}\"");
        StringAssert.Contains(app, "x:Key=\"InfoBarSuccessSeverityBackgroundBrush\"");
        StringAssert.Contains(app, "Color=\"{ThemeResource CardBackgroundFillColorDefault}\"");
        StringAssert.Contains(main,
            "Grid.SetRow(boardIdentityCard, useTwoColumnIdentityCards ? 0 : 1);");
        StringAssert.Contains(main,
            "Grid.SetColumn(boardIdentityCard, useTwoColumnIdentityCards ? 1 : 0);");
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
    public void FlashPreflightReanalyzesExactBytes()
    {
        string savePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SaveView.cs");
        string save = File.ReadAllText(savePath);
        StringAssert.Contains(save, "targetImage = await Task.Run(() => BiosImageLoader.Analyze(target, image.FilePath));");
        StringAssert.Contains(save, "BiosImageLoader.EnsureValidBiosImage(targetImage)");
        StringAssert.Contains(save, "FlashBios(target, targetImage");
        Assert.IsFalse(save.Contains("TpmRouteFixPackage", StringComparison.Ordinal));
    }

    [TestMethod]
    public void RamPageUsesGatedInventoryAndActiveImageUnlockWithoutDirectFlash()
    {
        string viewPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "RamView.cs");
        string view = File.ReadAllText(viewPath);
        StringAssert.Contains(view, "ShowMemoryInventory(image);");
        StringAssert.Contains(view, "ShowMemoryTimings(source, image, report);");
        StringAssert.Contains(view, "ShowNumaTopology(image);");
        StringAssert.Contains(view, "ShowMemoryUnlock(source, image, report);");
        StringAssert.Contains(view, "ShowMemoryStability();");
        StringAssert.Contains(view, "MemoryBoardGate.Evaluate(image, X99HostProbe.IsX99Host())");
        StringAssert.Contains(view, "RamInventoryTitle");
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
    public void FlashPreflightIncludesBitLockerStatus()
    {
        string savePath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "SaveView.cs");
        string save = File.ReadAllText(savePath);
        StringAssert.Contains(save, "BitLockerReader.Check()");
        StringAssert.Contains(save, "BitLockerStatusTitle");
        StringAssert.Contains(save, "BitLockerStatusText");
        StringAssert.Contains(save, "BitLockerProtectionStatus");
    }

    [TestMethod]
    public void AllWorkspacePagesAndNavigationItemsAreDeclared()
    {
        string xamlPath = RepositoryTestFiles.Find("src", "XeonV3Control.App", "MainWindow.xaml");
        string xaml = File.ReadAllText(xamlPath);

        string[] navigationItems =
        [
            "SourceNavigationItem", "AnalysisNavigationItem", "SecureBootNavigationItem", "DriversNavigationItem",
            "ReBarNavigationItem", "TurboBoostNavigationItem", "RamNavigationItem", "PersonalizationNavigationItem",
            "IntelMeNavigationItem", "TpmNavigationItem", "SaveNavigationItem"
        ];
        string[] pages =
        [
            "SourcePage", "AnalysisPage", "SecureBootPage", "DriversPage", "ReBarPage", "TurboBoostPage",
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

        Assert.AreEqual(11, glyphs.Count);
        Assert.AreEqual(8, glyphs.Count(item => item.StartsWith("font:", StringComparison.Ordinal)));
        Assert.AreEqual(3, glyphs.Count(item => item.StartsWith("path:", StringComparison.Ordinal)),
            "Drivers, RAM and Intel ME use recognizable vector icons.");
        Assert.AreEqual(glyphs.Count, glyphs.Distinct(StringComparer.Ordinal).Count(),
            "Every navigation item needs a unique semantic glyph.");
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
        StringAssert.Contains(save, "UiResourceKeys.SecondaryActionButtonStyle");
        StringAssert.Contains(save, "UiResourceKeys.PrimaryActionButtonStyle");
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
}
