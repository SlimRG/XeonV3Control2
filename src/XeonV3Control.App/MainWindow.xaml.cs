using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Graphics;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow : Window
{
    // TPM hardware validation is active again; keep the feature gate explicit so it can
    // still be controlled from one place without removing the implementation.
    private static readonly bool TpmUiEnabled = true;

    private LocalizationCatalog text;
    private readonly UserPreferences preferences;
    private readonly bool settingsPersistenceEnabled;
    private readonly SessionLifetime temporary;
    private readonly Action releaseResources;
    private readonly string? smokeDirectory;
    private readonly bool workspaceSmoke;
    private readonly string? smokeImage;
    private readonly string? startupImage;
    private CancellationTokenSource? operation;
    private UiOperationKind? currentOperationKind;
    private BiosImage? activeImage;
    private IntelEngineFirmwareReport? originalEngineReport;
    private Func<WindowsTpmReport> windowsTpmStatusProvider = WindowsTpmReader.Check;
    private Func<BitLockerProtectionStatus> bitLockerStatusProvider = BitLockerReader.Check;
    private int tpmSystemStatusRevision;
    private ImageSourceKind? activeSource;
    private ImageSourceKind? activeOriginalSource;
    private IReadOnlyList<FirmwareRegionReadStatus> activeDumpRegions = [];
    private string? activeInputPath;
    private string? activePackageEntry;
    private string? materializedWindowIconPath;
    private bool closing;
    private bool navigationSync;
    private bool alreadyRunningDialogOpen;
    private ElevatedFileDropTarget? elevatedFileDropTarget;
    private readonly SemaphoreSlim dialogGate = new(1, 1);
    private readonly Dictionary<WorkspacePage, double> pageScrollOffsets = [];
    private readonly Dictionary<Button, int> actionFeedbackRevisions = [];
    private WorkspacePage currentPage = WorkspacePage.Source;
    private WorkspacePage pageBeforeSettings = WorkspacePage.Source;
    private int startupLogoPreviewRevision;
    private string? importedDiagnosticsText;

    private enum WorkspacePage
    {
        Source,
        Analysis,
        SecureBoot,
        Drivers,
        Drive,
        ReBar,
        TurboBoost,
        Ram,
        Personalization,
        IntelMe,
        Tpm,
        Save,
        Settings
    }

    private enum ImageSourceKind
    {
        File,
        FullSpi,
        PartialSpi,
        BiosRegion,
        UpdatedImage
    }

    private enum UiOperationKind
    {
        Loading,
        Dumping,
        UpdatingCertificates,
        UpdatingUefiDriver,
        UpdatingNvmeDriver,
        RemovingForeignUnlock,
        UpdatingBeeper,
        UpdatingLogo,
        UpdatingSmartFan,
        PreparingIntelEngineImage,
        PreparingTurboBoost,
        PreparingNumaTopology,
        PreparingRamTimingUnlock,
        ReadingMemorySpd,
        InstallingTurboBoostUnlock,
        MeasuringTurboBoostComparison,
        TuningUndervolt,
        UpdatingTurboCheckDriver,
        SavingImage,
        FlashingImage
    }


    public MainWindow(string? culture, SessionLifetime temporary, Action releaseResources,
        string? smokeDirectory = null, string? smokeImage = null, string? startupImage = null,
        bool workspaceSmoke = false)
    {
        settingsPersistenceEnabled = smokeDirectory is null;
        preferences = settingsPersistenceEnabled ? UserPreferences.Load() : new UserPreferences();
        text = new LocalizationCatalog(culture ?? preferences.Culture);
        this.temporary = temporary;
        this.releaseResources = releaseResources;
        this.smokeDirectory = smokeDirectory;
        this.workspaceSmoke = workspaceSmoke;
        this.smokeImage = smokeImage;
        this.startupImage = startupImage;

        InitializeComponent();
        ContentScroller.RegisterPropertyChangedCallback(ScrollViewer.ViewportWidthProperty, (_, _) =>
        {
            if (currentPage == WorkspacePage.Analysis)
            {
                ApplyResponsiveLayout(ContentScroller.ActualWidth);
            }
        });
        Title = ApplicationIdentity.DisplayName;
        AppTitleBar.Title = ApplicationIdentity.DisplayName;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ResizeWindow(UiDesign.DefaultWindowSize);

        ApplyThemePreference(preferences.Theme);
        ApplyLocalization();
        ApplyImageAvailabilityState();
        NavigateTo(WorkspacePage.Source);

        ConfigureCaptionButtons();
        ApplyWindowIcon();
        AppWindow.Closing += (_, e) =>
        {
            if (operation is not null)
            {
                e.Cancel = true;
                closing = true;
                operation.Cancel();
                return;
            }

            elevatedFileDropTarget?.Dispose();
            elevatedFileDropTarget = null;
            releaseResources();
        };

        Root.Loaded += RootLoaded;
    }

    private void ApplyLocalization()
    {
        Root.FlowDirection = text.IsRightToLeft
            ? Microsoft.UI.Xaml.FlowDirection.RightToLeft
            : Microsoft.UI.Xaml.FlowDirection.LeftToRight;
        SetNavigationItemText(SourceNavigationItem, text["NavSource"]);
        SetNavigationItemText(AnalysisNavigationItem, text["NavAnalysis"]);
        SetNavigationItemText(SecureBootNavigationItem, text["NavSecureBoot"]);
        SetNavigationItemText(DriversNavigationItem, text["NavDrivers"]);
        SetNavigationItemText(DriveNavigationItem, text["NavDrive"]);
        SetNavigationItemText(ReBarNavigationItem, text["NavReBar"]);
        SetNavigationItemText(RamNavigationItem, text["NavRam"]);
        SetNavigationItemText(TurboBoostNavigationItem, text["NavTurboBoostUnlock"]);
        SetNavigationItemText(PersonalizationNavigationItem, text["NavPersonalization"]);
        SetNavigationItemText(IntelMeNavigationItem, text["NavIntelMe"]);
        SetNavigationItemText(TpmNavigationItem, text["NavTpm"]);
        SetNavigationItemText(SaveNavigationItem, text["NavSave"]);
        AppTitleBar.Subtitle = text["PlatformName"];
        if (ShellNavigation.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.Content = text["Settings"];
            ToolTipService.SetToolTip(settingsItem, text["Settings"]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(settingsItem, text["Settings"]);
        }

        Heading.Text = text["Title"];
        Subtitle.Text = text["Subtitle"];
        AnalysisHeading.Text = text["AnalysisTitle"];
        AnalysisSubtitle.Text = text["AnalysisSubtitle"];
        SecureBootHeading.Text = text["SecureBootTitle"];
        SecureBootSubtitle.Text = text["SecureBootSubtitle"];
        DriversHeading.Text = text["UefiDriversTitle"];
        DriversSubtitle.Text = text["UefiDriversSubtitle"];
        ReBarHeading.Text = text["NavReBar"];
        ReBarSubtitle.Text = text["ReBarSubtitle"];
        DriveHeading.Text = text["DriveTitle"];
        DriveSubtitle.Text = text["DriveSubtitle"];
        TurboBoostHeading.Text = text["TurboBoostTitle"];
        TurboBoostSubtitle.Text = text["TurboBoostSubtitle"];
        RamHeading.Text = text["RamTitle"];
        RamSubtitle.Text = text["RamSubtitle"];
        TurboOverviewTab.Header = text["TurboOverviewTab"];
        TurboSettingsTab.Header = text["TurboSettingsTab"];
        TurboPerformanceTab.Header = text["TurboPerformanceTab"];
        TurboDiagnosticsTab.Header = text["TurboDiagnosticsTab"];
        PersonalizationHeading.Text = text["PersonalizationTitle"];
        PersonalizationSubtitle.Text = text["PersonalizationSubtitle"];
        IntelMeHeading.Text = text["IntelMeTitle"];
        IntelMeSubtitle.Text = text["IntelMeSubtitle"];
        TpmHeading.Text = text["TpmTitle"];
        TpmSubtitle.Text = text["TpmSubtitle"];
        SaveHeading.Text = text["SaveTitle"];
        SaveSubtitle.Text = text["SaveSubtitle"];

        SetNotice(SupportBar, string.Empty, text["Support"], InfoBarSeverity.Informational);
        SupportBar.IsClosable = false;
        FileTitle.Text = text["File"];
        FileHint.Text = text["FileHint"];
        SystemTitle.Text = text["System"];
        SystemHint.Text = text["SystemHint"];
        EmptyTitle.Text = text["Empty"];
        EmptyHint.Text = text["EmptyHint"];
        DropHint.Text = text["DropBiosHere"];

        DecorateButtons();
        ApplySettingsLocalization();

        if (currentOperationKind is UiOperationKind operationKind)
        {
            BusyLabel.Text = text[operationKind.ToString()];
        }

        if (activeImage is not null)
        {
            RenderActiveImageViews();
            ApplyImageAvailabilityState();
        }
    }

    private async void RootLoaded(object sender, RoutedEventArgs e)
    {
        _ = sender;
        _ = e;
        Root.Loaded -= RootLoaded;
        ApplyResponsiveLayout(ContentScroller.ActualWidth);
        try
        {
            ConfigureTextContextMenu();
            if (smokeDirectory is null)
            {
                InitializeElevatedFileDrop();
            }

            if (smokeDirectory is not null && smokeImage is not null)
            {
                await RunUiSmokeAsync(smokeDirectory, smokeImage);
                return;
            }

            if (!string.IsNullOrWhiteSpace(startupImage))
            {
                await LoadFileAsync(startupImage);
            }
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private static void SetNavigationItemText(NavigationViewItem item, string value)
    {
        item.Content = value;
        ToolTipService.SetToolTip(item, value);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, value);
    }

    private async Task RunUiSmokeAsync(string smokeDirectory, string smokeImage)
    {
        try
        {
            Directory.CreateDirectory(smokeDirectory);
            UiSmoke.VerifyStaDataTransfer();
            // UI smoke never queries the host TPM or BitLocker service.
            windowsTpmStatusProvider = static () => new WindowsTpmReport(WindowsTpmState.Ready, "2.0");
            bitLockerStatusProvider = static () => BitLockerProtectionStatus.NotEncrypted;
            if (workspaceSmoke)
            {
                await VerifyWorkspaceSmokeAsync(smokeDirectory, smokeImage);
                File.WriteAllText(Path.Combine(smokeDirectory, "result.txt"), "PASS workspace " + text.Language);
                return;
            }
            if (AnalysisNavigationItem.Visibility != Visibility.Collapsed ||
                SecureBootNavigationItem.Visibility != Visibility.Collapsed ||
                DriversNavigationItem.Visibility != Visibility.Collapsed ||
                DriveNavigationItem.Visibility != Visibility.Collapsed ||
                ReBarNavigationItem.Visibility != Visibility.Collapsed ||
                TurboBoostNavigationItem.Visibility != Visibility.Collapsed ||
                RamNavigationItem.Visibility != Visibility.Collapsed ||
                PersonalizationNavigationItem.Visibility != Visibility.Collapsed ||
                IntelMeNavigationItem.Visibility != Visibility.Collapsed ||
                TpmNavigationItem.Visibility != Visibility.Collapsed ||
                SaveNavigationItem.Visibility != Visibility.Collapsed ||
                SecurityGroupSeparator.Visibility != Visibility.Collapsed ||
                ModificationGroupSeparator.Visibility != Visibility.Collapsed ||
                DropHint.Visibility != Visibility.Collapsed || !SourcePage.AllowDrop)
            {
                throw new IOException("Initial source state is invalid.");
            }

            string empty = Path.Combine(smokeDirectory, "empty.png");
            File.WriteAllBytes(empty, []);
            await UiSmoke.CaptureAsync(Root, empty);
            if (ShellNavigation.DisplayMode != NavigationViewDisplayMode.Expanded ||
                Grid.GetRow(SystemCard) != 0 || Grid.GetColumn(SystemCard) != 1)
            {
                double scale = Root.XamlRoot?.RasterizationScale ??
                    UiDesign.GetRasterizationScale(WinRT.Interop.WindowNative.GetWindowHandle(this));
                throw new IOException(FormattableString.Invariant(
                    $"Wide adaptive navigation failed. Viewport {ContentScroller.ViewportWidth:F1} DIP. DPI {scale * UiDesign.StandardDpi:F0}. DisplayMode {ShellNavigation.DisplayMode}. System card row {Grid.GetRow(SystemCard)}, column {Grid.GetColumn(SystemCard)}."));
            }

            ResizeWindow(UiDesign.SmokeNarrowWindowSize);
            string narrow = Path.Combine(smokeDirectory, "narrow.png");
            File.WriteAllBytes(narrow, []);
            await UiSmoke.CaptureAsync(Root, narrow);
            if (ShellNavigation.DisplayMode != NavigationViewDisplayMode.Minimal ||
                CurrentFileLabel.Visibility != Visibility.Collapsed ||
                Grid.GetRow(SystemCard) != 1 || Grid.GetColumn(SystemCard) != 0)
            {
                throw new IOException("Narrow adaptive layout failed.");
            }

            ResizeWindow(UiDesign.SmokeMediumWindowSize);
            string medium = Path.Combine(smokeDirectory, "medium.png");
            File.WriteAllBytes(medium, []);
            await UiSmoke.CaptureAsync(Root, medium);
            if (ShellNavigation.DisplayMode != NavigationViewDisplayMode.Compact ||
                CurrentFileLabel.Visibility != Visibility.Collapsed ||
                Grid.GetRow(SystemCard) != 1 || Grid.GetColumn(SystemCard) != 0)
            {
                throw new IOException("Medium adaptive layout failed.");
            }

            ResizeWindow(UiDesign.DefaultWindowSize);
            await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
            Root.UpdateLayout();
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            var before = OpenButton.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point());
            var operationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOperation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task smokeOperation = RunOperation(async token =>
            {
                operationStarted.TrySetResult(true);
                await releaseOperation.Task.WaitAsync(token);
            }, UiOperationKind.Dumping);
            try
            {
                await operationStarted.Task;
                Root.UpdateLayout();

                if (operation is null || SourcePage.AllowDrop || OpenButton.IsEnabled || ReadButton.IsEnabled ||
                    ContentScroller.IsEnabled || SourceNavigationItem.IsEnabled ||
                    ShellNavigation.SettingsItem is not NavigationViewItem { IsEnabled: false } ||
                    !CancelButton.IsEnabled || BusyPanel.Visibility != Visibility.Visible ||
                    StatusHost.Visibility != Visibility.Visible || Progress.IsIndeterminate)
                {
                    throw new IOException("Operation interlock did not disable source actions and file drop.");
                }

                if (StatusHost.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: byte.MaxValue, Opacity: 1 })
                {
                    throw new IOException("Progress panel background must be opaque.");
                }

                string busy = Path.Combine(smokeDirectory, "busy.png");
                File.WriteAllBytes(busy, []);
                await UiSmoke.CaptureAsync(Root, busy);
                var during = OpenButton.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point());
                if (before != during)
                {
                    throw new IOException($"Busy indicator moved the content: before={before}, during={during}.");
                }
            }
            finally
            {
                releaseOperation.TrySetResult(true);
                await smokeOperation;
            }
            Root.UpdateLayout();
            if (operation is not null || !SourcePage.AllowDrop || !OpenButton.IsEnabled || !ReadButton.IsEnabled ||
                !ContentScroller.IsEnabled || !SourceNavigationItem.IsEnabled ||
                ShellNavigation.SettingsItem is not NavigationViewItem { IsEnabled: true } ||
                CancelButton.IsEnabled || BusyPanel.Visibility != Visibility.Collapsed ||
                StatusHost.Visibility != Visibility.Collapsed)
            {
                throw new IOException("Operation interlock did not restore source actions and file drop.");
            }

            await LoadFileAsync(smokeImage);
            if (AnalysisPage.Visibility != Visibility.Visible || SourcePage.Visibility != Visibility.Collapsed ||
                AnalysisNavigationItem.Visibility != Visibility.Visible || SecureBootNavigationItem.Visibility != Visibility.Visible ||
                DriversNavigationItem.Visibility != Visibility.Visible || TurboBoostNavigationItem.Visibility != Visibility.Visible ||
                DriveNavigationItem.Visibility != Visibility.Visible ||
                RamNavigationItem.Visibility != Visibility.Visible ||
                ReBarNavigationItem.Visibility != Visibility.Visible ||
                PersonalizationNavigationItem.Visibility != Visibility.Visible ||
                TpmNavigationItem.Visibility != Visibility.Visible || SaveNavigationItem.Visibility != Visibility.Visible ||
                SecurityGroupSeparator.Visibility != Visibility.Visible ||
                ModificationGroupSeparator.Visibility != Visibility.Visible ||
                !AnalysisNavigationItem.IsEnabled || !SecureBootNavigationItem.IsEnabled || !DriversNavigationItem.IsEnabled ||
                !DriveNavigationItem.IsEnabled ||
                !TurboBoostNavigationItem.IsEnabled || !PersonalizationNavigationItem.IsEnabled ||
                !RamNavigationItem.IsEnabled ||
                !TpmNavigationItem.IsEnabled || !SaveNavigationItem.IsEnabled ||
                !ReferenceEquals(ShellNavigation.SelectedItem, AnalysisNavigationItem) ||
                CurrentFileLabel.Visibility != Visibility.Visible || CurrentImageContextLabel.Visibility != Visibility.Collapsed ||
                StatusHost.Visibility != Visibility.Collapsed ||
                SourcePage.AllowDrop || StatusBar.Severity == InfoBarSeverity.Error)
            {
                throw new IOException("Image workflow failed: " + NoticeMessage(StatusBar));
            }
            bool smokeHasIntelEngine = HasUsableIntelEngineRegion();
            if (IntelMeNavigationItem.Visibility != Visibility.Visible || !IntelMeNavigationItem.IsEnabled)
            {
                throw new IOException("Intel ME navigation state is invalid.");
            }

            NavigateTo(WorkspacePage.Source);
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string sourceLoaded = Path.Combine(smokeDirectory, "source.png");
            File.WriteAllBytes(sourceLoaded, []);
            await UiSmoke.CaptureAsync(Root, sourceLoaded);
            NavigateTo(WorkspacePage.Analysis);
            Root.UpdateLayout();
            await VerifyAnalysisActionsAsync(smokeDirectory);

            NavigateTo(WorkspacePage.SecureBoot);
            if (SecureBootPage.Visibility != Visibility.Visible || SecureBootResults.Children.Count == 0 ||
                SecureBootIssueHost.Children.Count == 0)
            {
                throw new IOException("Secure Boot page failed.");
            }
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string secureBoot = Path.Combine(smokeDirectory, "secureboot.png");
            File.WriteAllBytes(secureBoot, []);
            await UiSmoke.CaptureAsync(Root, secureBoot);

            NavigateTo(WorkspacePage.Drivers);
            if (DriversPage.Visibility != Visibility.Visible || DriversResults.Children.Count == 0)
            {
                throw new IOException("UEFI drivers page failed.");
            }
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string drivers = Path.Combine(smokeDirectory, "drivers.png");
            File.WriteAllBytes(drivers, []);
            await UiSmoke.CaptureAsync(Root, drivers);

            NavigateTo(WorkspacePage.ReBar);
            if (ReBarPage.Visibility != Visibility.Visible || ReBarResults.Children.Count == 0 ||
                !ReBarNavigationItem.IsEnabled || !ReferenceEquals(ShellNavigation.SelectedItem, ReBarNavigationItem))
            {
                throw new IOException("ReBAR page failed.");
            }
            string reBar = Path.Combine(smokeDirectory, "rebar.png");
            File.WriteAllBytes(reBar, []);
            await UiSmoke.CaptureAsync(Root, reBar);

            NavigateTo(WorkspacePage.Drive);
            if (DrivePage.Visibility != Visibility.Visible || DriveResults.Children.Count == 0 ||
                !DriveNavigationItem.IsEnabled || !ReferenceEquals(ShellNavigation.SelectedItem, DriveNavigationItem))
            {
                throw new IOException("Hard Drive page failed.");
            }
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string drive = Path.Combine(smokeDirectory, "drive.png");
            File.WriteAllBytes(drive, []);
            await UiSmoke.CaptureAsync(Root, drive);

            NavigateTo(WorkspacePage.TurboBoost);
            if (TurboBoostPage.Visibility != Visibility.Visible || TurboBoostResults.Children.Count == 0 ||
                !ReferenceEquals(ShellNavigation.SelectedItem, TurboBoostNavigationItem))
            {
                throw new IOException("TurboBoost Unlock page failed.");
            }

            Button? FindTurboBoostAction(string key) => TurboTabElements().OfType<Button>()
                .SingleOrDefault(button => Equals(button.Content, text[key]));

            void CheckTurboBoostActions(BiosImage image)
            {
                bool canRemove = !image.UefiDrivers.Incomplete &&
                    TurboCheckDriverImageUpdater.InstalledCopies(image) == 1;
                Button? remove = FindTurboBoostAction("TurboCheckRemove");
                if (canRemove ? remove is not { IsEnabled: true } : remove is not null)
                {
                    throw new IOException("TurboCheck removal action must be visible only when available.");
                }

                bool canInstall = TurboBoostSetupImageUpdater.IsPrepared(image) &&
                    !TurboBoostUnlockImageUpdater.HasModuleConflict(image) &&
                    !TurboBoostUnlockImageUpdater.IsInstalled(image);
                bool canUpdate = canInstall && TurboBoostUnlockImageUpdater.CanUpdate(image);
                Button? install = FindTurboBoostAction("TurboBoostInstallUnlock");
                Button? update = FindTurboBoostAction("TurboBoostUpdateUnlock");
                if (FindTurboBoostAction("TurboBoostEvaluate") is not null ||
                    FindTurboBoostAction("TurboCompareBefore") is not { IsEnabled: true } ||
                    FindTurboBoostAction("TurboCompareAfter") is not { IsEnabled: true } ||
                    (canInstall && !canUpdate ? install is not { IsEnabled: true } : install is not null) ||
                    (canUpdate ? update is not { IsEnabled: true } : update is not null))
                {
                    throw new IOException("TurboBoost Unlock must expose direct installation or update without evaluation.");
                }

                bool canSave = TurboBoostSetupImageUpdater.IsPrepared(image) &&
                    !TurboBoostUnlockImageUpdater.HasModuleConflict(image);
                Button? save = TurboTabElements().OfType<Button>()
                    .SingleOrDefault(button => button.Name == "TurboUndervoltSaveButton");
                if (save is null || save.IsEnabled != canSave || !Equals(save.Content, text["UndervoltManualWrite"]) ||
                    FindTurboBoostAction("UndervoltStart") is not null ||
                    FindTurboBoostAction("UndervoltManualTest") is not null)
                {
                    throw new IOException("TurboBoost settings must expose image save without live voltage testing.");
                }
            }

            if (activeImage is BiosImage smokeSource)
            {
                CheckTurboBoostActions(smokeSource);
                await CheckTurboTabsAsync();
                if (!TurboBoostSetupImageUpdater.IsPrepared(smokeSource) &&
                    !TurboBoostUnlockImageUpdater.HasModuleConflict(smokeSource))
                {
                    byte[] smokeBytes = await BiosImageLoader.ReadVerifiedBytesAsync(smokeSource);
                    TurboBoostSetupPlan smokePlan = TurboBoostSetupImageUpdater.Plan(smokeBytes, smokeSource);
                    if (smokePlan.CanExecute)
                    {
                        if (FindTurboBoostAction("TurboCheckInstallOrUpdate") is not { IsEnabled: true })
                        {
                            throw new IOException("Initial TurboBoost preparation action is invalid.");
                        }

                        await MutateTurboCheckDriverAsync(TurboCheckDriverRequest.EnsureCurrent);
                        if (activeImage is not BiosImage prepared ||
                            !TurboBoostSetupImageUpdater.IsPrepared(prepared) ||
                            FindTurboBoostAction("TurboCheckInstallOrUpdate") is not null)
                        {
                            throw new IOException("TurboBoost preparation did not complete.");
                        }
                        CheckTurboBoostActions(prepared);
                    }
                }
                if (activeImage is { CStateDefaults: TurboBoostCStateDefaults.Configured, SetupPowerLimits: { } limits })
                    CheckTurboPowerLimitControls(limits);
                await VerifyManualUndervoltSaveAsync(smokeSource, smokeDirectory);
            }

            NavigateTo(WorkspacePage.Personalization);
            if (PersonalizationPage.Visibility != Visibility.Visible || PersonalizationResults.Children.Count == 0 ||
                !ReferenceEquals(ShellNavigation.SelectedItem, PersonalizationNavigationItem))
            {
                throw new IOException("Personalization page failed.");
            }
            CheckSmartFanCard();

            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string personalization = Path.Combine(smokeDirectory, "personalization.png");
            File.WriteAllBytes(personalization, []);
            await UiSmoke.CaptureAsync(Root, personalization);

            NavigateTo(WorkspacePage.IntelMe);
            if (IntelMePage.Visibility != Visibility.Visible ||
                !ReferenceEquals(ShellNavigation.SelectedItem, IntelMeNavigationItem) ||
                IntelMeNoticeBar.IsOpen == smokeHasIntelEngine ||
                (IntelMeResults.Children.Count > 0) != smokeHasIntelEngine ||
                (!smokeHasIntelEngine && string.IsNullOrWhiteSpace(NoticeMessage(IntelMeNoticeBar))))
            {
                throw new IOException("Intel ME page failed.");
            }
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string intelMe = Path.Combine(smokeDirectory, "intelme.png");
            File.WriteAllBytes(intelMe, []);
            await UiSmoke.CaptureAsync(Root, intelMe);
            if (smokeHasIntelEngine)
            {
                await VerifyIntelMeCleanupCardAsync(smokeDirectory);
            }

            NavigateTo(WorkspacePage.Ram);
            if (RamPage.Visibility != Visibility.Visible ||
                !ReferenceEquals(ShellNavigation.SelectedItem, RamNavigationItem) ||
                RamResults.Children.Count == 0)
            {
                throw new IOException("RAM page failed.");
            }
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string ram = Path.Combine(smokeDirectory, "ram.png");
            File.WriteAllBytes(ram, []);
            await UiSmoke.CaptureAsync(Root, ram);
            ContentScroller.ChangeView(null, ContentScroller.ScrollableHeight, null, true);
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string ramBottom = Path.Combine(smokeDirectory, "ram-bottom.png");
            File.WriteAllBytes(ramBottom, []);
            await UiSmoke.CaptureAsync(Root, ramBottom);

            NavigateTo(WorkspacePage.Tpm);
            if (TpmNavigationItem.Visibility != Visibility.Visible || !TpmNavigationItem.IsEnabled ||
                TpmPage.Visibility != Visibility.Visible || AnalysisPage.Visibility != Visibility.Collapsed ||
                TpmResults.Children.Count == 0 || !ReferenceEquals(ShellNavigation.SelectedItem, TpmNavigationItem))
            {
                throw new IOException("TPM page failed.");
            }
            await VerifyTpmSystemStatusAsync(smokeDirectory);
            await VerifyTpmSocketMapAsync(smokeDirectory);

            await VerifyWorkspaceExportAsync(smokeDirectory);
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string savePage = Path.Combine(smokeDirectory, "save.png");
            File.WriteAllBytes(savePage, []);
            await UiSmoke.CaptureAsync(Root, savePage);

            // Keep the driver page as the settings return target for the dark-theme regression.
            NavigateTo(WorkspacePage.Drivers);
            NavigateTo(WorkspacePage.Settings);
            if (SettingsPage.Visibility != Visibility.Visible ||
                !ReferenceEquals(ShellNavigation.SelectedItem, ShellNavigation.SettingsItem) || SourcePage.AllowDrop)
            {
                throw new IOException("Settings navigation failed.");
            }
            if (UpdatesTitle.Text != text["UpdatesTitle"] ||
                !Equals(CheckUpdatesButton.Content, text["UpdateCheckButton"]) ||
                UpdateCurrentVersionValue.Text != FormatVersion(CurrentAppVersion()) ||
                UpdateGitHubLink.NavigateUri?.AbsoluteUri != ApplicationIdentity.GitHubUrl ||
                SupportGitHubLink.NavigateUri?.AbsoluteUri != ApplicationIdentity.GitHubUrl ||
                SupportTelegramContactLink.NavigateUri?.AbsoluteUri != ApplicationIdentity.TelegramContactUrl ||
                SupportTelegramPaidLink.NavigateUri?.AbsoluteUri != ApplicationIdentity.TelegramSupportUrl ||
                !CheckUpdatesButton.IsEnabled || UpdateReleaseLink.Visibility != Visibility.Collapsed)
            {
                throw new IOException("Settings updates or support controls failed.");
            }
            await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
            Root.UpdateLayout();
            string settings = Path.Combine(smokeDirectory, "settings.png");
            File.WriteAllBytes(settings, []);
            await UiSmoke.CaptureAsync(Root, settings);

            string initialLanguage = text.Language;
            string languageTarget = LocalizationCatalog.SupportedCultures.First(culture =>
                !string.Equals(culture, initialLanguage, StringComparison.OrdinalIgnoreCase));
            SelectTaggedItem(LanguageComboBox, languageTarget);
            await Task.Delay(UiDesign.LanguageChangeSettleMilliseconds);
            Root.UpdateLayout();
            if (!string.Equals(text.Language, languageTarget, StringComparison.OrdinalIgnoreCase) ||
                SettingsPage.Visibility != Visibility.Visible)
            {
                throw new IOException("Runtime language switching failed.");
            }

            SelectTaggedItem(LanguageComboBox, initialLanguage);
            await Task.Delay(UiDesign.LanguageChangeSettleMilliseconds);
            Root.UpdateLayout();
            if (!string.Equals(text.Language, initialLanguage, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Repeated runtime language switching failed.");
            }

            ThemePreference initialTheme = preferences.Theme;

            SelectTaggedItem(ThemeComboBox, ThemePreference.Light.ToString());
            await Task.Delay(UiDesign.ThemeChangeSettleMilliseconds);
            Root.UpdateLayout();
            if (Root.ActualTheme != ElementTheme.Light ||
                StatusHost.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: byte.MaxValue, Opacity: 1 })
            {
                throw new IOException("Progress panel background must be opaque in the light theme.");
            }
            VerifyCaptionTheme(Colors.Black);

            NavigateTo(WorkspacePage.Analysis);
            AnalysisNavigationItem.Focus(FocusState.Keyboard);
            string analysisLight = Path.Combine(smokeDirectory, "analysis-light.png");
            File.WriteAllBytes(analysisLight, []);
            await UiSmoke.CaptureAsync(Root, analysisLight);
            NavigateTo(WorkspacePage.SecureBoot);
            await VerifyCertificateDetailsThemeAsync(smokeDirectory);
            NavigateTo(WorkspacePage.Drivers);
            NavigateTo(WorkspacePage.Settings);

            // Exercise the UEFI driver page in a forced dark theme. Driver cards are created in code,
            // so this catches regressions where a ThemeResource is accidentally resolved to a Brush snapshot.
            SelectTaggedItem(ThemeComboBox, ThemePreference.Dark.ToString());
            await Task.Delay(UiDesign.ThemeChangeSettleMilliseconds);
            Root.UpdateLayout();
            if (preferences.Theme != ThemePreference.Dark || Root.RequestedTheme != ElementTheme.Dark)
            {
                throw new IOException("Runtime dark-theme switching failed.");
            }
            if (StatusHost.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: byte.MaxValue, Opacity: 1 })
            {
                throw new IOException("Progress panel background must be opaque in the dark theme.");
            }
            VerifyCaptionTheme(Colors.White);

            CloseSettings();
            await Task.Delay(UiDesign.ThemeChangeSettleMilliseconds);
            Root.UpdateLayout();
            if (SettingsPage.Visibility != Visibility.Collapsed || DriversPage.Visibility != Visibility.Visible ||
                !ReferenceEquals(ShellNavigation.SelectedItem, DriversNavigationItem) || Root.ActualTheme != ElementTheme.Dark)
            {
                throw new IOException("UEFI drivers page did not preserve the dark theme.");
            }
            string driversDark = Path.Combine(smokeDirectory, "drivers-dark.png");
            File.WriteAllBytes(driversDark, []);
            await UiSmoke.CaptureAsync(Root, driversDark);

            NavigateTo(WorkspacePage.Settings);
            SelectTaggedItem(ThemeComboBox, initialTheme.ToString());
            await Task.Delay(UiDesign.ThemeChangeSettleMilliseconds);
            Root.UpdateLayout();
            if (preferences.Theme != initialTheme || Root.RequestedTheme != ElementThemeFor(initialTheme))
            {
                throw new IOException("Runtime theme restoration failed.");
            }

            CloseSettings();
            if (SettingsPage.Visibility != Visibility.Collapsed || DriversPage.Visibility != Visibility.Visible ||
                !ReferenceEquals(ShellNavigation.SelectedItem, DriversNavigationItem))
            {
                throw new IOException("Repeated settings invocation did not restore the previous page.");
            }

            NavigateTo(WorkspacePage.Source);
            if (!SourcePage.AllowDrop)
            {
                throw new IOException("Source page did not enable file drop.");
            }
            ResetActiveImageState();
            if (AnalysisNavigationItem.Visibility != Visibility.Collapsed ||
                SecureBootNavigationItem.Visibility != Visibility.Collapsed ||
                DriversNavigationItem.Visibility != Visibility.Collapsed ||
                DriveNavigationItem.Visibility != Visibility.Collapsed ||
                ReBarNavigationItem.Visibility != Visibility.Collapsed ||
                TurboBoostNavigationItem.Visibility != Visibility.Collapsed ||
                RamNavigationItem.Visibility != Visibility.Collapsed ||
                PersonalizationNavigationItem.Visibility != Visibility.Collapsed ||
                IntelMeNavigationItem.Visibility != Visibility.Collapsed ||
                TpmNavigationItem.Visibility != Visibility.Collapsed ||
                SaveNavigationItem.Visibility != Visibility.Collapsed ||
                CurrentFileLabel.Visibility != Visibility.Collapsed ||
                Results.Children.Count != 0 ||
                AnalysisPage.Visibility == Visibility.Visible || SecureBootPage.Visibility == Visibility.Visible ||
                DriversPage.Visibility == Visibility.Visible || TurboBoostPage.Visibility == Visibility.Visible ||
                DrivePage.Visibility == Visibility.Visible || DriveResults.Children.Count != 0 ||
                ReBarPage.Visibility == Visibility.Visible || ReBarResults.Children.Count != 0 ||
                PersonalizationPage.Visibility == Visibility.Visible || IntelMePage.Visibility == Visibility.Visible ||
                TpmPage.Visibility == Visibility.Visible ||
                SavePage.Visibility == Visibility.Visible)
            {
                throw new IOException("Image reset state failed.");
            }

            await LoadFileAsync(smokeImage);
            NavigateTo(WorkspacePage.Source);
            ResizeWindow(UiDesign.SmokeNarrowWindowSize);
            DateTime narrowDeadline = DateTime.UtcNow.AddSeconds(3);
            do
            {
                await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
                Root.UpdateLayout();
                if (SourcePage.Visibility == Visibility.Visible && AnalysisPage.Visibility == Visibility.Collapsed &&
                    ShellNavigation.DisplayMode == NavigationViewDisplayMode.Minimal &&
                    CurrentFileLabel.Visibility == Visibility.Collapsed)
                {
                    break;
                }
            } while (DateTime.UtcNow < narrowDeadline);
            if (SourcePage.Visibility != Visibility.Visible || AnalysisPage.Visibility != Visibility.Collapsed ||
                ShellNavigation.DisplayMode != NavigationViewDisplayMode.Minimal ||
                CurrentFileLabel.Visibility != Visibility.Collapsed)
            {
                throw new IOException("Responsive source navigation failed.");
            }

            NavigateTo(WorkspacePage.Analysis);
            if (AnalysisPage.Visibility != Visibility.Visible || SourcePage.Visibility != Visibility.Collapsed ||
                CurrentImageContextLabel.Visibility != Visibility.Visible)
            {
                throw new IOException("Responsive analysis navigation failed.");
            }

            await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
            Root.UpdateLayout();
            VerifyAnalysisSummary(wide: false);
            VerifyAnalysisCardColumns(smokeDirectory, expectedColumns: 1);
            await VerifyAnalysisSha256Async();
            ContentScroller.ChangeView(null, 0d, null, true);
            string analysisNarrowTop = Path.Combine(smokeDirectory, "analysis-narrow-top.png");
            File.WriteAllBytes(analysisNarrowTop, []);
            await UiSmoke.CaptureAsync(Root, analysisNarrowTop);

            Grid narrowIdentityCards = AnalysisIdentityCards();
            // Align the first stacked card with the viewport.
            double identityTop = narrowIdentityCards.TransformToVisual(ContentPanel)
                .TransformPoint(new Windows.Foundation.Point()).Y;
            ContentScroller.ChangeView(null, Math.Clamp(identityTop, 0d, ContentScroller.ScrollableHeight), null, true);
            string analysisNarrow = Path.Combine(smokeDirectory, "analysis-narrow.png");
            File.WriteAllBytes(analysisNarrow, []);
            await UiSmoke.CaptureAsync(Root, analysisNarrow);

            ResizeWindow(UiDesign.SmokeMediumWindowSize);
            await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
            Root.UpdateLayout();
            VerifyAnalysisSummary(wide: true);
            Grid mediumFeatures = VerifyAnalysisCardColumns(smokeDirectory, expectedColumns: 2);
            await VerifyAnalysisSha256Async();
            mediumFeatures.StartBringIntoView();
            string analysisMedium = Path.Combine(smokeDirectory, "analysis-features-medium.png");
            File.WriteAllBytes(analysisMedium, []);
            await UiSmoke.CaptureAsync(Root, analysisMedium);

            ResizeWindow(UiDesign.DefaultWindowSize);
            await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
            Root.UpdateLayout();
            if (ShellNavigation.DisplayMode != NavigationViewDisplayMode.Expanded ||
                CurrentFileLabel.Visibility != Visibility.Visible || CurrentImageContextLabel.Visibility != Visibility.Collapsed)
            {
                throw new IOException("Expanded navigation did not restore the current file label.");
            }
            VerifyAnalysisSummary(wide: true);
            VerifyAnalysisCardColumns(smokeDirectory, expectedColumns: 3);
            await VerifyAnalysisSha256Async();
            ContentScroller.ChangeView(null, 0d, null, true);
            string analysisTop = Path.Combine(smokeDirectory, "analysis-top.png");
            File.WriteAllBytes(analysisTop, []);
            await UiSmoke.CaptureAsync(Root, analysisTop);

            await VerifyMaximizedAnalysisAsync(smokeDirectory);

            ContentScroller.ChangeView(null, UiDesign.SmokeScrollOffset, null, true);
            string loaded = Path.Combine(smokeDirectory, "loaded.png");
            File.WriteAllBytes(loaded, []);
            await UiSmoke.CaptureAsync(Root, loaded);
            File.WriteAllText(Path.Combine(smokeDirectory, "result.txt"), "PASS " + text.Language + " " + Root.ActualTheme);
        }
        catch (Exception error)
        {
            AppLog.Error(error);
            File.WriteAllText(Path.Combine(smokeDirectory, "result.txt"), "FAIL " + error);
            Environment.ExitCode = 1;
        }
        finally
        {
            Close();
        }
    }

    private async Task VerifyMaximizedAnalysisAsync(string smokeDirectory)
    {
        if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            throw new IOException("UI smoke requires an overlapped window presenter.");
        }

        presenter.Maximize();
        try
        {
            await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
            Root.UpdateLayout();
            ContentScroller.ChangeView(null, 0d, null, true);
            VerifyAnalysisViewport(smokeDirectory, "maximized Analysis");
            string screenshot = Path.Combine(smokeDirectory, "analysis-maximized.png");
            File.WriteAllBytes(screenshot, []);
            await UiSmoke.CaptureAsync(Root, screenshot);

            // Check leaving and re-entering Analysis without changing the window size.
            NavigateTo(WorkspacePage.Source);
            Root.UpdateLayout();
            VerifyAnalysisViewport(smokeDirectory, "maximized Source");
            NavigateTo(WorkspacePage.Analysis);
            Root.UpdateLayout();
            VerifyAnalysisViewport(smokeDirectory, "maximized Analysis on return");
        }
        finally
        {
            presenter.Restore();
        }

        await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
        Root.UpdateLayout();
        VerifyAnalysisViewport(smokeDirectory, "restored Analysis");
    }

    private void VerifyAnalysisViewport(string smokeDirectory, string stage)
    {
        const double tolerance = 1;
        double viewport = ContentScroller.ViewportWidth;
        double width = ContentPanel.ActualWidth;
        double maxWidth = UiResources.Get<double>(UiResourceKeys.LayoutContentMaxWidth);
        bool analysis = currentPage == WorkspacePage.Analysis;
        double left = analysis
            ? AnalysisPage.TransformToVisual(ContentScroller).TransformPoint(new Windows.Foundation.Point()).X
            : 0;
        double right = viewport - (left + AnalysisPage.ActualWidth);
        string gutters = analysis ? FormattableString.Invariant($", gutters {left:F2}/{right:F2} epx") : string.Empty;
        File.AppendAllText(Path.Combine(smokeDirectory, "analysis-widths.txt"),
            FormattableString.Invariant($"{stage}: viewport {viewport:F2} epx, panel {width:F2} epx{gutters}\n"));

        if (!double.IsFinite(viewport) || viewport <= 0 ||
            (analysis
                ? !double.IsPositiveInfinity(ContentPanel.MaxWidth) || Math.Abs(width - viewport) > tolerance
                : ContentPanel.MaxWidth != maxWidth ||
                    Math.Abs(width - Math.Min(ContentScroller.ActualWidth, maxWidth)) > tolerance))
        {
            throw new IOException($"Invalid content width at {stage}. See analysis-widths.txt.");
        }

        if (analysis)
        {
            double expectedGutter = viewport < UiResources.Get<double>(UiResourceKeys.LayoutMediumBreakpoint) ? 12 : 24;
            if (Math.Abs(left - expectedGutter) > tolerance || Math.Abs(right - expectedGutter) > tolerance)
            {
                throw new IOException($"Invalid Analysis viewport gutters at {stage}. See analysis-widths.txt.");
            }
        }
    }

    private void VerifyAnalysisSummary(bool wide)
    {
        if (activeImage is not { } image || Results.Children.Count == 0 ||
            Results.Children[0] is not InfoBar
            {
                IsOpen: true, IsClosable: false, IsIconVisible: false, Content: Grid contentHost,
                Background: SolidColorBrush { Color.A: byte.MaxValue, Opacity: 1 }
            } bar ||
            contentHost.Children.Count != 1 || contentHost.Children[0] is not Grid { Children.Count: 6 } groups ||
            groups.Children[0] is not Grid secureBoot ||
            groups.Children[1] is not Grid drivers ||
            groups.Children[2] is not Grid structure ||
            groups.Children[3] is not Grid tpm ||
            groups.Children[4] is not Grid smartFan ||
            groups.Children[5] is not Grid turboBoost ||
            groups.ColumnDefinitions.Count is < 1 or > 3 ||
            groups.Children.OfType<FrameworkElement>().Any(group =>
                group.ActualWidth <= 0 || Math.Abs(group.ActualWidth - secureBoot.ActualWidth) > 1))
        {
            throw new IOException("Analysis summary must show six equal groups in a native InfoBar with an opaque background.");
        }

        SecureBootReport secureBootReport = image.ManagedSecureBoot ?? image.SecureBoot;
        IReadOnlyList<SecureBootNoticeItem> notices = BuildSecureBootNotices(
            secureBootReport, includeMissingCertificates: false, includeUpdateBlocked: false);
        InfoBarSeverity secureBootSeverity = AnalysisGroupSeverity(
            notices.Any(notice => notice.Severity == InfoBarSeverity.Error),
            notices.Any(notice => notice.Severity == InfoBarSeverity.Warning),
            secureBootReport.Certificates.Count == 0);
        InfoBarSeverity driverSeverity = AnalysisGroupSeverity(
            image.UefiDrivers.Drivers.Any(driver => driver.SecurityStatus == UefiDriverSecurityStatus.KnownVulnerable),
            image.UefiDrivers.Incomplete || image.UefiDrivers.Drivers.Any(driver =>
                driver.SecurityStatus is UefiDriverSecurityStatus.ReviewRecommended or UefiDriverSecurityStatus.Unknown),
            image.UefiDrivers.Drivers.Count == 0);
        int columns = groups.ColumnDefinitions.Count;
        for (int index = 0; index < groups.Children.Count; index++)
        {
            var child = (FrameworkElement)groups.Children[index];
            if (Grid.GetRow(child) != index / columns || Grid.GetColumn(child) != index % columns)
            {
                throw new IOException($"Analysis summary group {index} has invalid position (wide={wide}).");
            }
        }
        if (bar.Title != text["AnalysisSecuritySummary"])
        {
            throw new IOException($"Analysis summary title is invalid (wide={wide}).");
        }

        VerifyGroup(secureBoot, text["SecureBootSummary"], secureBootSeverity, true);
        VerifyGroup(drivers, text["UefiDriversSummary"], driverSeverity, true);
        VerifyGroup(structure, text["Checks"],
            image.Issues.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, true);
        InfoBarSeverity tpmSeverity = image.TpmFirmware.Status switch
        {
            TpmFirmwareSupportStatus.SupportPresent => InfoBarSeverity.Success,
            TpmFirmwareSupportStatus.Inconclusive => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational
        };
        VerifyGroup(tpm, text["AnalysisTpmSummary"], tpmSeverity, true);
        bool smartFanS3Warning = SmartFanNeedsS3InstallWarning(image);
        InfoBarSeverity smartFanSeverity = image.Personalization.SmartFan switch
        {
            SmartFanStatus.Installed => InfoBarSeverity.Success,
            SmartFanStatus.Available => smartFanS3Warning ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
            SmartFanStatus.Conflict => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational
        };
        VerifyGroup(smartFan, text["AnalysisSmartFanSummary"], smartFanSeverity, true);
        if (smartFanS3Warning)
        {
            StackPanel smartFanContent = (StackPanel)smartFan.Children[1];
            if (!smartFanContent.Children.OfType<TextBlock>().Any(status =>
                    status.Text == text["SmartFanS3NotInstalledWarning"]))
            {
                throw new IOException("Analysis summary must warn when S3 is present without the SmartFan module.");
            }
        }
        InfoBarSeverity turboSeverity = GetTurboBoostImageStatus(image) switch
        {
            TurboBoostUnlockStatus.Detected => InfoBarSeverity.Success,
            TurboBoostUnlockStatus.Inconclusive => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational
        };
        VerifyGroup(turboBoost, text["AnalysisTurboBoostSummary"], turboSeverity, true);
        StackPanel structureContent = (StackPanel)structure.Children[1];
        if (image.Issues.Count == 0 &&
            (structureContent.Children.Count != 3 || structureContent.Children[1] is not TextBlock { Text: var structureStatus } ||
             structureStatus != text["AnalysisStructureNoKnownIssues"]))
        {
            throw new IOException("Analysis structure check must state that no known issues were detected.");
        }
        return;

        void VerifyGroup(Grid group, string title, InfoBarSeverity severity, bool hasDetails)
        {
            (string glyph, string styleKey) = AnalysisStatusIcon(severity);
            if (group.Children.Count != 2 ||
                group.Children[0] is not FontIcon { Foreground: SolidColorBrush } icon ||
                icon.Glyph != glyph || !ReferenceEquals(icon.Style, UiResources.Get<Style>(styleKey)) ||
                group.Children[1] is not StackPanel content || content.Children.Count < (hasDetails ? 3 : 1) ||
                content.Children[0] is not TextBlock heading ||
                heading.Text != title ||
                content.Children.Skip(1).Take(content.Children.Count - 1 - (hasDetails ? 1 : 0)).Any(child =>
                    child is not TextBlock status || string.IsNullOrWhiteSpace(status.Text)))
            {
                throw new IOException($"Analysis summary group is invalid: {title}.");
            }
            if (!hasDetails) return;
            if (content.Children[^1] is not HyperlinkButton { IsEnabled: true, IsTabStop: true } details ||
                details.Content as string != text["ShowDetails"] ||
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(details) !=
                    string.Format(text.Culture, text["InlinePairFormat"], text["ShowDetails"], title))
            {
                throw new IOException($"Analysis summary details link is invalid: {title}.");
            }
            double linkTop = details.TransformToVisual(bar).TransformPoint(new Windows.Foundation.Point()).Y;
            if (bar.ActualHeight - (linkTop + details.ActualHeight) < 7)
            {
                throw new IOException($"Analysis summary lacks bottom spacing under the details link: {title}.");
            }
        }
    }

    private async Task VerifyAnalysisActionsAsync(string smokeDirectory)
    {
        if (Results.Children[0] is not InfoBar { Content: Grid { Children.Count: 1 } host } ||
            host.Children[0] is not Grid { Children.Count: 6 } groups)
        {
            throw new IOException("Analysis summary shortcuts are unavailable.");
        }

        Expander structure = Results.Children.OfType<Expander>()
            .Single(item => Equals(item.Header, text["AnalysisStructureDetails"]));
        var structureGroup = (Grid)groups.Children[2];
        HyperlinkButton structureDetails = ((StackPanel)structureGroup.Children[1]).Children
            .OfType<HyperlinkButton>().Single();
        await InvokeAnalysisControlAsync(structureDetails);
        if (currentPage != WorkspacePage.Analysis || !structure.IsExpanded)
        {
            throw new IOException("Analysis structure details link did not reveal the structure section.");
        }

        (int Group, WorkspacePage Destination)[] destinations =
        [
            (0, WorkspacePage.SecureBoot), (1, WorkspacePage.Drivers), (3, WorkspacePage.Tpm),
            (4, WorkspacePage.Personalization), (5, WorkspacePage.TurboBoost)
        ];
        foreach ((int groupIndex, WorkspacePage destination) in destinations)
        {
            var group = (Grid)groups.Children[groupIndex];
            var content = (StackPanel)group.Children[1];
            HyperlinkButton details = content.Children.OfType<HyperlinkButton>().Single();
            await InvokeAnalysisControlAsync(details);
            if (currentPage != destination)
            {
                throw new IOException($"Analysis details did not navigate to {destination}.");
            }
            NavigateTo(WorkspacePage.Analysis);
            Root.UpdateLayout();
        }

        var structureContent = (StackPanel)structure.Content;
        if (structureContent.Children.OfType<Button>().Any(button => button.Flyout is not null))
        {
            throw new IOException("Analysis structure should not include a help button.");
        }
        structure.StartBringIntoView();
        await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
        string screenshot = Path.Combine(smokeDirectory, "analysis-structure.png");
        File.WriteAllBytes(screenshot, []);
        await UiSmoke.CaptureAsync(Root, screenshot);

        NavigateTo(WorkspacePage.Tpm);
        Root.UpdateLayout();
        var firmware = (StackPanel)((Border)TpmResults.Children[0]).Child;
        var heading = (TextBlock)firmware.Children[0];
        if (firmware.Children.OfType<Button>().Any() ||
            ToolTipService.GetToolTip(heading) is not ToolTip { Content: TextBlock helpText } tooltip ||
            helpText.Text != text["TpmFirmwareHelp"] ||
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(heading) != helpText.Text ||
            !heading.Focus(FocusState.Keyboard))
        {
            throw new IOException("TPM help must be available on the heading and accessible by keyboard.");
        }
        DateTime tooltipDeadline = DateTime.UtcNow.AddSeconds(3);
        while (!tooltip.IsOpen && DateTime.UtcNow < tooltipDeadline)
        {
            await Task.Delay(50);
            Root.UpdateLayout();
        }
        if (!tooltip.IsOpen)
        {
            throw new IOException("The TPM tooltip did not open on keyboard focus.");
        }
        tooltip.IsOpen = false;
        NavigateTo(WorkspacePage.Analysis);
        Root.UpdateLayout();
        ContentScroller.ChangeView(null, 0d, null, true);
    }

    private async Task VerifyTpmSystemStatusAsync(string smokeDirectory)
    {
        if (TpmHeading.Text != text["TpmTitle"] || !Equals(TpmNavigationItem.Content, text["NavTpm"]))
        {
            throw new IOException("TPM heading or navigation label is incorrect.");
        }

        Border[] borders = TpmResults.Children.OfType<Border>().ToArray();
        StackPanel[] cards = borders.Select(border => border.Child).OfType<StackPanel>().ToArray();
        StackPanel? computer = cards.SingleOrDefault(card => card.Name == "TpmCurrentComputer");
        StackPanel? rows = computer?.Children.OfType<StackPanel>()
            .SingleOrDefault(item => item.Name == "TpmCurrentComputerStatus");
        if (borders.Length != 3 || cards.Length != 3 || computer is null || rows is null ||
            cards[2].Name != "TpmSocketMap" || TpmResults.Children.OfType<Grid>().Any())
        {
            throw new IOException("TPM page must contain the image, computer and socket cards only.");
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (rows.Children.Count != 2 || StatusValue(rows, 0) == text["TpmChecking"])
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new IOException("Automatic Windows TPM and BitLocker status did not load.");
            }
            await Task.Delay(50);
            Root.UpdateLayout();
        }
        if (StatusValue(rows, 0) != TpmWindowsStatusText(new WindowsTpmReport(WindowsTpmState.Ready, "2.0")) ||
            StatusValue(rows, 1) != BitLockerStatusText(BitLockerProtectionStatus.NotEncrypted))
        {
            throw new IOException("Automatic Windows TPM or BitLocker status is incorrect.");
        }

        Expander? isolation = TpmResults.Children.OfType<Expander>().SingleOrDefault(expander =>
            expander.Header is TextBlock heading && heading.Text == text["TpmAh52Title"]);
        if (isolation?.Content is not StackPanel isolationContent ||
            isolationContent.Children.OfType<Grid>().SingleOrDefault(grid => grid.Name == "TpmAh52Pictures") is not
                Grid { Children.Count: 2 } pictures ||
            pictures.Children.Any(child => child is not Border { Child: StackPanel { Children.Count: 2 } picture } ||
                picture.Children[0] is not Viewbox { Child: Canvas }))
        {
            throw new IOException("AH52 isolation instructions or their two contact illustrations are missing.");
        }
        isolation.IsExpanded = true;
        Root.UpdateLayout();
        isolation.StartBringIntoView();
        await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
        string isolationScreenshot = Path.Combine(smokeDirectory, "tpm-ah52.png");
        File.WriteAllBytes(isolationScreenshot, []);
        await UiSmoke.CaptureAsync(Root, isolationScreenshot);
        isolation.IsExpanded = false;
        Root.UpdateLayout();

        string[] repairActions =
        [
            text["TpmBiosRepairSelectMe9Donor"],
            text["TpmBiosRepairPrepare"],
            text["TpmBiosRepairFlashEngine"]
        ];
        if (TpmResults.Children.OfType<Border>().Any(border =>
            border.Child is StackPanel card && card.Children.Any(child =>
                child is TextBlock heading && heading.Text == text["TpmBiosRepairTitle"] ||
                child is ComboBox { Header: string header } && header == text["TpmBiosRepairEngineProfile"] ||
                child is Button { Content: string caption } && repairActions.Contains(caption))))
        {
            throw new IOException("TPM page must not expose the TPM/TCG repair workflow.");
        }

        static string? StatusValue(StackPanel rows, int index) =>
            rows.Children[index] is Grid row && row.Children.Count == 2 &&
            row.Children[1] is TextBlock value ? value.Text : null;
    }

    private static async Task InvokeAnalysisControlAsync(Control control)
    {
        if (!control.Focus(FocusState.Keyboard) ||
            FrameworkElementAutomationPeer.CreatePeerForElement(control)?.GetPattern(PatternInterface.Invoke)
                is not IInvokeProvider invocation)
        {
            throw new IOException($"The smoke action '{control.Name}' is not focusable or invokable.");
        }

        invocation.Invoke();
        await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
    }

    private void ConfigureTextContextMenu()
    {
        if (Heading.ContextFlyout is TextCommandBarFlyout defaultMenu)
        {
            defaultMenu.Opened += OnTextContextMenuOpened;
            Closed += (_, _) => defaultMenu.Opened -= OnTextContextMenuOpened;
        }
        Root.AddHandler(UIElement.ContextRequestedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs>(
                (_, _) => DispatcherQueue.TryEnqueue(ApplyTextContextMenuSurface)), handledEventsToo: true);
    }

    private void OnTextContextMenuOpened(object? sender, object args) => ApplyTextContextMenuSurface();

    private void ApplyTextContextMenuSurface()
    {
        if (FindTextMenuPresenter() is { Content: CommandBar bar } presenter)
        {
            // The native commands remain intact. Use the solid palette already resolved for this window.
            presenter.RequestedTheme = Root.ActualTheme;
            bar.RequestedTheme = Root.ActualTheme;
            bar.Background = AppTitleBar.Background;
            var foreground = captionThemeSettings?.HighContrast == true ? AppTitleBar.Foreground :
                new SolidColorBrush(Root.ActualTheme == ElementTheme.Light ? Colors.Black : Colors.White);
            bar.Foreground = foreground;
            foreach (AppBarButton button in bar.PrimaryCommands.Concat(bar.SecondaryCommands).OfType<AppBarButton>())
            {
                button.RequestedTheme = Root.ActualTheme;
                button.Foreground = foreground;
            }
        }
    }

    private FlyoutPresenter? FindTextMenuPresenter() =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
            .Select(popup => popup.Child).OfType<FlyoutPresenter>()
            .FirstOrDefault(item => item.Content is CommandBar);

    private async Task VerifyCopyMenuAsync(TextBlock target, string smokeDirectory)
    {
        if (target.ContextFlyout is not TextCommandBarFlyout flyout)
        {
            throw new IOException("The native text copy menu is unavailable.");
        }

        bool light = Root.ActualTheme == ElementTheme.Light;
        bool highContrast = captionThemeSettings?.HighContrast == true;
        target.SelectAll();
        flyout.ShowAt(target);
        try
        {
            await Task.Delay(UiDesign.ThemeChangeSettleMilliseconds);
            FlyoutPresenter? presenter = FindTextMenuPresenter();
            if (presenter?.Content is not CommandBar bar)
            {
                throw new IOException($"Native text menu did not render in {Root.ActualTheme}.");
            }

            if (light)
            {
                string screenshot = Path.Combine(smokeDirectory, "copy-menu-light.png");
                File.WriteAllBytes(screenshot, []);
                await UiSmoke.CaptureAsync(presenter, screenshot);
            }

            if (bar.Background is not SolidColorBrush { Color.A: byte.MaxValue, Opacity: 1 } background ||
                (!highContrast && (light ? background.Color.R < 200 : background.Color.R >= 100)))
            {
                throw new IOException($"Native text menu background is invalid in {Root.ActualTheme}: " +
                    $"{bar.Background?.GetType().Name} {(bar.Background as SolidColorBrush)?.Color}.");
            }

            AppBarButton[] buttons = bar.PrimaryCommands.Concat(bar.SecondaryCommands).OfType<AppBarButton>().ToArray();
            Microsoft.UI.Xaml.Input.StandardUICommandKind[] expected =
            [
                Microsoft.UI.Xaml.Input.StandardUICommandKind.SelectAll,
                Microsoft.UI.Xaml.Input.StandardUICommandKind.Copy
            ];
            foreach (var kind in expected)
            {
                AppBarButton? button = buttons.FirstOrDefault(command =>
                    command.Command is Microsoft.UI.Xaml.Input.StandardUICommand native && native.Kind == kind);
                if (button is not { IsEnabled: true, Foreground: SolidColorBrush foreground } ||
                    string.IsNullOrWhiteSpace(button.Label) ||
                    (!highContrast && (light ? foreground.Color.R >= 100 : foreground.Color.R < 200)))
                {
                    throw new IOException($"Native text menu command {kind} is not readable in {Root.ActualTheme}. " +
                        $"Commands: {string.Join(", ", buttons.Select(item =>
                            $"{item.Label} ({item.Command?.GetType().Name}, {(item.Foreground as SolidColorBrush)?.Color})"))}.");
                }
            }
        }
        finally
        {
            flyout.Hide();
            target.Select(target.ContentStart, target.ContentStart);
            await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
        }
    }

    private Grid VerifyAnalysisCardColumns(string smokeDirectory, int expectedColumns)
    {
        Grid identity = AnalysisIdentityCards();
        Grid features = Results.Children.OfType<StackPanel>()
            .SelectMany(item => item.Children.OfType<Grid>())
            .Single(item => item.Name == "AnalysisImageFeatures");

        Grid securityCards = Results.Children.OfType<Grid>().Single(item => item.Name == "AnalysisSecurityCards");
        foreach (Grid grid in new[] { identity, features, securityCards })
        {
            int cardCount = ReferenceEquals(grid, securityCards) ? 2 : 3;
            int columns = Math.Min(expectedColumns, cardCount);
            if (grid.ColumnDefinitions.Count != columns || grid.Children.Count != cardCount)
            {
                throw new IOException($"{grid.Name} should have {cardCount} items in {columns} columns.");
            }

            for (int index = 0; index < grid.Children.Count; index++)
            {
                var item = (FrameworkElement)grid.Children[index];
                if (Grid.GetRow(item) != index / columns || Grid.GetColumn(item) != index % columns)
                {
                    throw new IOException($"{grid.Name} changed the reading order.");
                }
            }
        }

        File.AppendAllText(Path.Combine(smokeDirectory, "analysis-widths.txt"),
            FormattableString.Invariant(
                $"Overview: {features.ActualWidth:F2} epx, identity {identity.ColumnDefinitions.Count} columns, features {features.ColumnDefinitions.Count} columns, security cards {securityCards.ColumnDefinitions.Count} columns\n"));
        return features;
    }

    private Grid AnalysisIdentityCards() =>
        Results.Children.OfType<Grid>().Single(item => item.Name == "AnalysisIdentityCards");

    private async Task VerifyAnalysisSha256Async()
    {
        if (activeImage is null ||
            AnalysisIdentityCards().Children[0] is not Border { Child: StackPanel summary } ||
            summary.Children.OfType<Grid>().SingleOrDefault(item => item.Name == "AnalysisImageActions") is not
                Grid { Children.Count: 3 } actions || activeImage.Sha256.Length != 64)
        {
            throw new IOException("Analysis must show one row of folder, path and SHA-256 actions.");
        }
        Button[] actionButtons = actions.Children.OfType<Button>().ToArray();
        Button copy = actionButtons[2];
        if (copy.Tag as string != activeImage.Sha256 ||
            !copy.IsEnabled || !copy.IsTabStop ||
            copy.Content is not Grid { Children.Count: 2 } content ||
            content.Children[0] is not TextBlock label || label.Text != text["Sha256Copy"] ||
            label.TextWrapping != TextWrapping.NoWrap ||
            content.Children[1] is not FontIcon check || check.Glyph != UiGlyphs.CheckMark)
        {
            throw new IOException("Analysis SHA-256 copy button is invalid.");
        }
        for (int index = 0; index < actionButtons.Length; index++)
        {
            if (Grid.GetColumn(actionButtons[index]) != index ||
                actionButtons[index].ActualWidth <= 0 ||
                Math.Abs(actionButtons[index].ActualWidth - actionButtons[0].ActualWidth) > 1)
            {
                throw new IOException("Analysis action buttons must be compact and equally arranged in one row.");
            }
        }

        if (!string.Equals(await Sha256ClipboardData(activeImage.Sha256).GetView().GetTextAsync(),
                activeImage.Sha256, StringComparison.Ordinal))
        {
            throw new IOException("Analysis SHA-256 clipboard data must contain the unchanged 64-character hash.");
        }
        if (!copy.Focus(FocusState.Keyboard))
        {
            throw new IOException("Analysis SHA-256 copy button could not take keyboard focus.");
        }
        Root.UpdateLayout();
        Windows.Foundation.Point buttonOrigin = copy.TransformToVisual(actions).TransformPoint(new Windows.Foundation.Point());
        VerifyCopyState(copied: false);
        // Exercise the same green-check feedback path without writing to the clipboard.
        SetActionButtonFeedback(copy, copied: true, text["Sha256Copied"]);
        VerifyCopyState(copied: true);
        SetActionButtonFeedback(copy, copied: false, string.Empty);
        VerifyCopyState(copied: false);
        return;

        void VerifyCopyState(bool copied)
        {
            string caption = text["Sha256Copy"];
            string expectedName = copied ? text["Sha256Copied"] : caption;
            string expectedTooltip = copied ? text["Sha256Copied"] : text["Sha256CopyTooltip"];
            if (label.Text != caption || check.Visibility != (copied ? Visibility.Visible : Visibility.Collapsed) ||
                label.Opacity != (copied ? 0 : 1) ||
                ToolTipService.GetToolTip(copy) as string != expectedTooltip ||
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(copy) != expectedName)
            {
                throw new IOException("Analysis SHA-256 green-check feedback or accessible name is invalid.");
            }
            if (copied)
            {
                Root.UpdateLayout();
                Windows.Foundation.Point currentOrigin = copy.TransformToVisual(actions).TransformPoint(new Windows.Foundation.Point());
                if (Math.Abs(currentOrigin.X - buttonOrigin.X) > 1 || Math.Abs(currentOrigin.Y - buttonOrigin.Y) > 1 ||
                    !ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot), copy))
                {
                    throw new IOException("Analysis SHA-256 confirmation moved the focused button.");
                }
            }
        }
    }

    private static bool AreAnalysisColumnsPositioned(FrameworkElement first, FrameworkElement second, bool wide) =>
        Grid.GetRow(first) == 0 && Grid.GetColumn(first) == 0 &&
        Grid.GetRow(second) == (wide ? 0 : 1) && Grid.GetColumn(second) == (wide ? 1 : 0);

    private void AppTitleBarPaneToggleRequested(TitleBar sender, object args)
    {
        _ = sender;
        _ = args;
        if (operation is not null)
        {
            return;
        }
        ShellNavigation.IsPaneOpen = !ShellNavigation.IsPaneOpen;
    }

    private void ShellNavigationDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        _ = sender;
        _ = args;
        UpdateCurrentFileLabelVisibility();
    }

    private void ShellNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (navigationSync)
        {
            return;
        }
        if (operation is not null)
        {
            SynchronizeNavigationSelection();
            return;
        }

        WorkspacePage page;
        if (args.IsSettingsSelected)
        {
            page = WorkspacePage.Settings;
        }
        else if (ReferenceEquals(args.SelectedItem, AnalysisNavigationItem))
        {
            page = WorkspacePage.Analysis;
        }
        else if (ReferenceEquals(args.SelectedItem, SecureBootNavigationItem))
        {
            page = WorkspacePage.SecureBoot;
        }
        else if (ReferenceEquals(args.SelectedItem, DriversNavigationItem))
        {
            page = WorkspacePage.Drivers;
        }
        else if (ReferenceEquals(args.SelectedItem, DriveNavigationItem))
        {
            page = WorkspacePage.Drive;
        }
        else if (ReferenceEquals(args.SelectedItem, ReBarNavigationItem))
        {
            page = WorkspacePage.ReBar;
        }
        else if (ReferenceEquals(args.SelectedItem, TurboBoostNavigationItem))
        {
            page = WorkspacePage.TurboBoost;
        }
        else if (ReferenceEquals(args.SelectedItem, RamNavigationItem))
        {
            page = WorkspacePage.Ram;
        }
        else if (ReferenceEquals(args.SelectedItem, PersonalizationNavigationItem))
        {
            page = WorkspacePage.Personalization;
        }
        else if (ReferenceEquals(args.SelectedItem, IntelMeNavigationItem))
        {
            page = WorkspacePage.IntelMe;
        }
        else if (ReferenceEquals(args.SelectedItem, TpmNavigationItem))
        {
            page = WorkspacePage.Tpm;
        }
        else if (ReferenceEquals(args.SelectedItem, SaveNavigationItem))
        {
            page = WorkspacePage.Save;
        }
        else
        {
            page = WorkspacePage.Source;
        }
        NavigateTo(page);
    }

    private void ShellNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        _ = sender;
        if (operation is not null || navigationSync || !args.IsSettingsInvoked || currentPage != WorkspacePage.Settings)
        {
            return;
        }

        CloseSettings();
    }

    private void CloseSettings() => NavigateTo(pageBeforeSettings);

    private void ContentScrollerSizeChanged(object sender, SizeChangedEventArgs args)
    {
        _ = sender;
        ApplyResponsiveLayout(args.NewSize.Width);
    }

    // Independent of ScrollViewer's own SizeChanged so the busy/status panel keeps following
    // the window while an operation has the scroller disabled.
    private void ContentHostSizeChanged(object sender, SizeChangedEventArgs args)
    {
        _ = sender;
        ApplyResponsiveLayout(args.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double viewportWidth)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0)
        {
            return;
        }

        bool useFullViewport = currentPage == WorkspacePage.Analysis;
        double scrollerViewportWidth = ContentScroller.ViewportWidth;
        double contentViewportWidth = useFullViewport && double.IsFinite(scrollerViewportWidth) && scrollerViewportWidth > 0
            ? scrollerViewportWidth
            : viewportWidth;
        double maxContentWidth = UiResources.Get<double>(UiResourceKeys.LayoutContentMaxWidth);
        ResponsiveLayoutState layout = ResponsiveLayout.Calculate(
            contentViewportWidth,
            maxContentWidth,
            UiResources.Get<double>(UiResourceKeys.LayoutMediumBreakpoint),
            UiResources.Get<double>(UiResourceKeys.LayoutActionCardsTwoColumnMinWidth),
            useFullViewport);
        ContentPanel.MaxWidth = useFullViewport ? double.PositiveInfinity : maxContentWidth;
        ContentPanel.Width = layout.ContentWidth;
        // The busy/status strip spans the whole content viewport; only page content is capped.
        StatusHost.Width = viewportWidth;

        ContentPanel.Padding = UiResources.Get<Thickness>(layout.UseTwoColumnActions
            ? UiResourceKeys.LayoutContentPaddingWide
            : layout.UseNarrowPadding
                ? UiResourceKeys.LayoutContentPaddingNarrow
                : UiResourceKeys.LayoutContentPaddingMedium);
        StatusHost.Padding = UiResources.Get<Thickness>(layout.UseTwoColumnActions
            ? UiResourceKeys.LayoutStatusPaddingWide
            : layout.UseNarrowPadding
                ? UiResourceKeys.LayoutStatusPaddingNarrow
                : UiResourceKeys.LayoutStatusPaddingMedium);

        ActionCards.ColumnSpacing = layout.UseTwoColumnActions
            ? UiResources.Get<double>(UiResourceKeys.LayoutWideActionSpacing)
            : 0;
        ActionCards.RowSpacing = layout.UseTwoColumnActions
            ? 0
            : UiResources.Get<double>(UiResourceKeys.LayoutStackedActionSpacing);
        PrimaryActionColumn.Width = new GridLength(1, GridUnitType.Star);
        SecondaryActionColumn.Width = layout.UseTwoColumnActions
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        Grid.SetRow(SystemCard, layout.UseTwoColumnActions ? 0 : 1);
        Grid.SetColumn(SystemCard, layout.UseTwoColumnActions ? 1 : 0);
    }

    private void ShowSecureBootPage(object sender, RoutedEventArgs e) => NavigateTo(WorkspacePage.SecureBoot);

    private void ShowDriversPage(object sender, RoutedEventArgs e) => NavigateTo(WorkspacePage.Drivers);

    private void ShowTpmPage(object sender, RoutedEventArgs e) => NavigateTo(WorkspacePage.Tpm);

    private void ShowTurboBoostPage(object sender, RoutedEventArgs e) => NavigateTo(WorkspacePage.TurboBoost);

    private void ShowStructureDetailsPage(object sender, RoutedEventArgs e)
    {
        if (currentPage != WorkspacePage.Analysis) NavigateTo(WorkspacePage.Analysis);
        Expander? details = Results.Children.OfType<Expander>().FirstOrDefault(item =>
            Equals(item.Header, text["AnalysisStructureDetails"]));
        if (details is null) return;
        details.IsExpanded = true;
        details.IsTabStop = true;
        details.StartBringIntoView();
        details.Focus(FocusState.Programmatic);
    }

    private void NavigateTo(WorkspacePage page)
    {
        if (page == WorkspacePage.Tpm && !TpmUiEnabled)
        {
            page = activeImage is null ? WorkspacePage.Source : WorkspacePage.Analysis;
        }

        if ((page is WorkspacePage.Analysis or WorkspacePage.SecureBoot or WorkspacePage.Drivers or WorkspacePage.Drive or
            WorkspacePage.ReBar or WorkspacePage.TurboBoost or WorkspacePage.Ram or WorkspacePage.Personalization or
            WorkspacePage.IntelMe or WorkspacePage.Tpm or WorkspacePage.Save) && activeImage is null)
        {
            page = WorkspacePage.Source;
        }

        if (page == WorkspacePage.Settings && currentPage != WorkspacePage.Settings)
        {
            pageBeforeSettings = currentPage;
        }

        if (currentPage != page)
        {
            pageScrollOffsets[currentPage] = ContentScroller.VerticalOffset;
        }

        if (page == WorkspacePage.Tpm && activeImage is { } image &&
            (currentPage != page || TpmResults.Children.Count == 0))
        {
            ShowTpmDetails(image.TpmFirmware);
        }

        if (page == WorkspacePage.Ram && activeImage is { } ramImage &&
            (currentPage != page || RamResults.Children.Count == 0))
        {
            ShowRamDetails(ramImage);
        }

        currentPage = page;
        SourcePage.Visibility = page == WorkspacePage.Source ? Visibility.Visible : Visibility.Collapsed;
        AnalysisPage.Visibility = page == WorkspacePage.Analysis ? Visibility.Visible : Visibility.Collapsed;
        SecureBootPage.Visibility = page == WorkspacePage.SecureBoot ? Visibility.Visible : Visibility.Collapsed;
        DriversPage.Visibility = page == WorkspacePage.Drivers ? Visibility.Visible : Visibility.Collapsed;
        DrivePage.Visibility = page == WorkspacePage.Drive ? Visibility.Visible : Visibility.Collapsed;
        ReBarPage.Visibility = page == WorkspacePage.ReBar ? Visibility.Visible : Visibility.Collapsed;
        TurboBoostPage.Visibility = page == WorkspacePage.TurboBoost ? Visibility.Visible : Visibility.Collapsed;
        RamPage.Visibility = page == WorkspacePage.Ram ? Visibility.Visible : Visibility.Collapsed;
        PersonalizationPage.Visibility = page == WorkspacePage.Personalization ? Visibility.Visible : Visibility.Collapsed;
        IntelMePage.Visibility = page == WorkspacePage.IntelMe ? Visibility.Visible : Visibility.Collapsed;
        TpmPage.Visibility = page == WorkspacePage.Tpm ? Visibility.Visible : Visibility.Collapsed;
        SavePage.Visibility = page == WorkspacePage.Save ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == WorkspacePage.Settings ? Visibility.Visible : Visibility.Collapsed;

        ApplyResponsiveLayout(ContentScroller.ActualWidth);
        SynchronizeNavigationSelection();

        double targetOffset = pageScrollOffsets.TryGetValue(page, out double savedOffset) ? savedOffset : 0d;
        ContentScroller.ChangeView(null, targetOffset, null, true);
        UpdateCurrentFileLabelVisibility();
        UpdateFileDropAvailability();
    }

    private void SynchronizeNavigationSelection()
    {
        navigationSync = true;
        try
        {
            ShellNavigation.SelectedItem = currentPage switch
            {
                WorkspacePage.Analysis => AnalysisNavigationItem,
                WorkspacePage.SecureBoot => SecureBootNavigationItem,
                WorkspacePage.Drivers => DriversNavigationItem,
                WorkspacePage.Drive => DriveNavigationItem,
                WorkspacePage.ReBar => ReBarNavigationItem,
                WorkspacePage.TurboBoost => TurboBoostNavigationItem,
                WorkspacePage.Ram => RamNavigationItem,
                WorkspacePage.Personalization => PersonalizationNavigationItem,
                WorkspacePage.IntelMe => IntelMeNavigationItem,
                WorkspacePage.Tpm => TpmNavigationItem,
                WorkspacePage.Save => SaveNavigationItem,
                WorkspacePage.Settings => ShellNavigation.SettingsItem,
                _ => SourceNavigationItem
            };
        }
        finally
        {
            navigationSync = false;
        }
    }

    private void UpdateCurrentFileLabelVisibility()
    {
        bool hasImage = activeImage is not null;
        bool expanded = ShellNavigation.DisplayMode == NavigationViewDisplayMode.Expanded;
        Visibility fileStatusVisibility = hasImage && expanded
            ? Visibility.Visible
            : Visibility.Collapsed;
        CurrentFileLabel.Visibility = fileStatusVisibility;
        CurrentFileDot.Visibility = fileStatusVisibility;
        CurrentImageContextLabel.Visibility = hasImage && !expanded &&
            currentPage is not WorkspacePage.Source and not WorkspacePage.Settings
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateFileDropAvailability()
    {
        bool enabled = operation is null;
        // The XAML handlers live on the source page; the shell drop target is window-wide.
        SourcePage.AllowDrop = enabled && currentPage == WorkspacePage.Source;
        elevatedFileDropTarget?.SetEnabled(enabled);
    }

    private void ApplyImageAvailabilityState()
    {
        bool available = activeImage is not null && activeSource is not null;
        Visibility imageNavigationVisibility = available ? Visibility.Visible : Visibility.Collapsed;

        AnalysisNavigationItem.Visibility = imageNavigationVisibility;
        SecureBootNavigationItem.Visibility = imageNavigationVisibility;
        DriversNavigationItem.Visibility = imageNavigationVisibility;
        DriveNavigationItem.Visibility = imageNavigationVisibility;
        ReBarNavigationItem.Visibility = imageNavigationVisibility;
        TurboBoostNavigationItem.Visibility = imageNavigationVisibility;
        RamNavigationItem.Visibility = imageNavigationVisibility;
        PersonalizationNavigationItem.Visibility = imageNavigationVisibility;
        IntelMeNavigationItem.Visibility = imageNavigationVisibility;
        TpmNavigationItem.Visibility = TpmUiEnabled ? imageNavigationVisibility : Visibility.Collapsed;
        SaveNavigationItem.Visibility = imageNavigationVisibility;
        SecurityGroupSeparator.Visibility = imageNavigationVisibility;
        ModificationGroupSeparator.Visibility = imageNavigationVisibility;
        EmptyPanel.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        // The empty state carries the drag-and-drop instruction itself; the standalone
        // hint is only useful once an image is loaded and can be replaced by dropping.
        DropHint.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateInteractionState();

        if (activeImage is BiosImage image && activeSource is ImageSourceKind source)
        {
            // An UpdatedImage source means the active image was modified in-session and is not
            // saved/flashed yet: mark it on the status chip and the compact context label, and
            // turn the dot to the caution colour so unsaved work is unmistakable.
            bool modified = source is ImageSourceKind.UpdatedImage;
            string displayName = ImageDisplayName(image, source);
            string suffix = modified ? " · " + text["CurrentImageModified"] : string.Empty;
            string tooltip = source == ImageSourceKind.File ? ActiveFileTooltip(image) : displayName;
            CurrentFileLabel.Text = displayName + suffix;
            CurrentImageContextLabel.Text = displayName + suffix;
            CurrentFileDot.Fill = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
                modified ? "SystemFillColorCautionBrush" : "AccentTextFillColorPrimaryBrush"];
            UpdateCurrentFileLabelVisibility();
            ToolTipService.SetToolTip(CurrentFileLabel, tooltip + suffix);
            ToolTipService.SetToolTip(CurrentImageContextLabel, tooltip);
        }
        else
        {
            CurrentFileLabel.Text = string.Empty;
            CurrentImageContextLabel.Text = string.Empty;
            CurrentFileLabel.Visibility = Visibility.Collapsed;
            CurrentFileDot.Visibility = Visibility.Collapsed;
            CurrentImageContextLabel.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(CurrentFileLabel, null);
            ToolTipService.SetToolTip(CurrentImageContextLabel, null);
        }
    }

    private void UpdateInteractionState()
    {
        bool idle = operation is null;
        bool imageAvailable = activeImage is not null && activeSource is not null;

        ContentScroller.IsEnabled = idle;
        SourceNavigationItem.IsEnabled = idle;
        AnalysisNavigationItem.IsEnabled = idle && imageAvailable;
        SecureBootNavigationItem.IsEnabled = idle && imageAvailable;
        DriversNavigationItem.IsEnabled = idle && imageAvailable;
        DriveNavigationItem.IsEnabled = idle && imageAvailable;
        ReBarNavigationItem.IsEnabled = idle && imageAvailable;
        TurboBoostNavigationItem.IsEnabled = idle && imageAvailable;
        RamNavigationItem.IsEnabled = idle && imageAvailable;
        PersonalizationNavigationItem.IsEnabled = idle && imageAvailable;
        IntelMeNavigationItem.IsEnabled = idle && imageAvailable;
        TpmNavigationItem.IsEnabled = TpmUiEnabled && idle && imageAvailable;
        SaveNavigationItem.IsEnabled = idle && imageAvailable;
        if (ShellNavigation.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.IsEnabled = idle;
        }

        OpenButton.IsEnabled = idle;
        ReadButton.IsEnabled = idle;
        CancelButton.IsEnabled = !idle;
    }

    private void ResetActiveImageState()
    {
        activeImage = null;
        originalEngineReport = null;
        activeSource = null;
        activeOriginalSource = null;
        activeDumpRegions = [];
        activeInputPath = null;
        activePackageEntry = null;
        pageScrollOffsets.Clear();
        Results.Children.Clear();
        SecureBootResults.Children.Clear();
        DriversResults.Children.Clear();
        DriveResults.Children.Clear();
        DriveNoticeBar.IsOpen = false;
        ReBarResults.Children.Clear();
        ReBarNoticeBar.IsOpen = false;
        ClearTurboBoostDetails();
        PersonalizationResults.Children.Clear();
        IntelMeResults.Children.Clear();
        TpmResults.Children.Clear();
        SaveResults.Children.Clear();
        RamResults.Children.Clear();
        SecureBootIssueHost.Children.Clear();
        SecureBootNoticeBar.IsOpen = false;
        TurboBoostNoticeBar.IsOpen = false;
        PersonalizationNoticeBar.IsOpen = false;
        IntelMeNoticeBar.IsOpen = false;
        RamNoticeBar.IsOpen = false;
        NavigateTo(WorkspacePage.Source);
        ApplyImageAvailabilityState();
        StatusBar.IsOpen = false;
        StatusHost.Visibility = Visibility.Collapsed;
    }

    internal async Task NotifyAlreadyRunningAsync()
    {
        await EnqueueOnUiThreadAsync(async () =>
        {
            BringToForeground();
            if (alreadyRunningDialogOpen)
            {
                return;
            }

            alreadyRunningDialogOpen = true;
            try
            {
                var dialog = new ContentDialog
                {
                    Title = string.Format(text.Culture, text["AlreadyRunningTitleFormat"], ApplicationIdentity.DisplayName),
                    Content = new TextBlock
                    {
                        Text = text["AlreadyRunningMessage"],
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    CloseButtonText = text["Close"],
                    DefaultButton = ContentDialogButton.Close
                };
                await ShowDialogAsync(dialog);
            }
            finally
            {
                alreadyRunningDialogOpen = false;
            }
        });
    }

    private void ResizeWindow(SizeInt32 logicalSize)
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 0d;
        if (!double.IsFinite(scale) || scale <= 0d)
        {
            nint windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            scale = UiDesign.GetRasterizationScale(windowHandle);
        }

        AppWindow.Resize(UiDesign.GetWindowSize(AppWindow.Id, logicalSize, scale));
    }

    private void BringToForeground()
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Activate();
        ForegroundActivationInterop.RestoreAndRequestForeground(hwnd);
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            return await EnqueueOnUiThreadAsync(() => ShowDialogAsync(dialog));
        }

        await dialogGate.WaitAsync();
        try
        {
            if (Root.XamlRoot is null)
            {
                await WaitForRootLoadedAsync();
            }
            dialog.XamlRoot = Root.XamlRoot;
            dialog.RequestedTheme = Root.ActualTheme;
            return await dialog.ShowAsync();
        }
        finally
        {
            dialogGate.Release();
        }
    }


    private Task EnqueueOnUiThreadAsync(Func<Task> action) =>
        EnqueueOnUiThreadAsync(async () =>
        {
            await action();
            return true;
        });

    private Task<T> EnqueueOnUiThreadAsync<T>(Func<Task<T>> action)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            return action();
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() => _ = ExecuteEnqueuedActionAsync(action, completion)))
        {
            completion.TrySetException(new InvalidOperationException(OperationError.UiDispatcherUnavailable));
        }
        return completion.Task;
    }

    private static async Task ExecuteEnqueuedActionAsync<T>(Func<Task<T>> action, TaskCompletionSource<T> completion)
    {
        try
        {
            completion.TrySetResult(await action());
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    private Task WaitForRootLoadedAsync()
    {
        if (Root.XamlRoot is not null)
        {
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler? loaded = null;
        loaded = (_, _) =>
        {
            Root.Loaded -= loaded;
            completion.TrySetResult(true);
        };
        Root.Loaded += loaded;
        return completion.Task;
    }

    private IReadOnlyList<SystemFileOpenDialog.Filter> OpenFileFilters() =>
    [
        new(
            text["FileTypeAllSupported"],
            FirmwarePackageLoader.SupportedInputExtensions),
        new(
            text["FileTypeBiosImages"],
            BiosImageLoader.SupportedFileExtensions),
        new(
            text["FileTypeArchives"],
            FirmwarePackageLoader.SupportedPackageExtensions
                .Where(extension => !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                .ToArray()),
        new(
            text["FileTypeManufacturerPackages"],
            [".exe"])
    ];

    private void ApplyWindowIcon()
    {
        try
        {
            AppWindow.SetIcon(MaterializeWindowIcon());
        }
        catch (Exception error)
        {
            // The executable still carries ApplicationIcon metadata. A cosmetic icon refresh must never break startup/theme changes.
            AppLog.Error(error);
        }
    }

    private string MaterializeWindowIcon()
    {
        if (materializedWindowIconPath is not null)
        {
            return materializedWindowIconPath;
        }

        string iconPath = temporary.WindowIconPath;
        using Stream resource = typeof(MainWindow).Assembly.GetManifestResourceStream("XeonV3Control.window-icon")
            ?? throw new InvalidDataException("Embedded application icon resource is missing.");
        if (resource.CanSeek && resource.Length <= 0)
        {
            throw new InvalidDataException("Embedded application icon resource is empty.");
        }

        try
        {
            using (var output = new FileStream(iconPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                       bufferSize: 16 * 1024, FileOptions.WriteThrough))
            {
                resource.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
        }
        catch
        {
            try
            {
                File.Delete(iconPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                AppLog.Error(cleanupError);
            }
            throw;
        }

        materializedWindowIconPath = iconPath;
        return iconPath;
    }

    private Microsoft.UI.System.ThemeSettings? captionThemeSettings;

    private void ConfigureCaptionButtons()
    {
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        captionThemeSettings = Microsoft.UI.System.ThemeSettings.CreateForWindowId(AppWindow.Id);
        captionThemeSettings.Changed += CaptionSystemThemeChanged;
        Root.ActualThemeChanged += (_, _) => UpdateCaptionButtonColors();
        Closed += (_, _) => captionThemeSettings.Changed -= CaptionSystemThemeChanged;
        UpdateCaptionButtonColors();
    }

    private void CaptionSystemThemeChanged(Microsoft.UI.System.ThemeSettings sender, object args) =>
        UpdateCaptionButtonColors();

    private void UpdateCaptionButtonColors()
    {
        bool highContrast = captionThemeSettings?.HighContrast == true;
        bool light = Root.ActualTheme == ElementTheme.Light;
        Windows.UI.Color? foreground = highContrast ? null : light ? Colors.Black : Colors.White;
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = highContrast ? null : Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = highContrast ? null : Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = highContrast ? null : light ? Colors.DimGray : Colors.Silver;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = highContrast ? null : light ? Colors.Gainsboro : ColorHelper.FromArgb(255, 56, 56, 56);
        titleBar.ButtonPressedBackgroundColor = highContrast ? null : light ? Colors.LightGray : Colors.DimGray;
    }

    private void VerifyCaptionTheme(Windows.UI.Color foreground)
    {
        if (captionThemeSettings is null) return;
        Windows.UI.Color? expected = captionThemeSettings.HighContrast ? null : foreground;
        Windows.UI.Color? inactive = captionThemeSettings.HighContrast ? null :
            Root.ActualTheme == ElementTheme.Light ? Colors.DimGray : Colors.Silver;
        var titleBar = AppWindow.TitleBar;
        if (titleBar.ButtonForegroundColor != expected || titleBar.ButtonInactiveForegroundColor != inactive)
        {
            throw new IOException("Native caption button colors do not match the theme.");
        }
    }

    private async void OpenFile(object sender, RoutedEventArgs e)
    {
        if (operation is not null)
        {
            return;
        }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? path = SystemFileOpenDialog.PickSingleFile(hwnd, OpenFileFilters());
            if (path is not null)
            {
                await LoadFileAsync(path);
            }
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private Microsoft.UI.Xaml.Media.Brush? dragDropHighlight;

    private void SourceDragOver(object sender, DragEventArgs e)
    {
        if (currentPage != WorkspacePage.Source || operation is not null || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = text["DropBiosHere"];
        e.DragUIOverride.IsCaptionVisible = true;
        // Transient drag feedback: a subtle accent wash over the drop area. The drag is
        // momentary, so a resolved theme brush is fine here.
        dragDropHighlight ??= (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        SourcePage.Background = dragDropHighlight;
        e.Handled = true;
    }

    private void SourceDragLeave(object sender, DragEventArgs e)
    {
        SourcePage.Background = null;
    }

    private async void SourceDrop(object sender, DragEventArgs e)
    {
        AppLog.Info($"WinUI drop: page={currentPage} busy={operation is not null}.");
        if (currentPage != WorkspacePage.Source || operation is not null)
        {
            return;
        }

        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            IReadOnlyList<string> paths = items.Count == 1 && items[0] is StorageFile file && !string.IsNullOrWhiteSpace(file.Path)
                ? [file.Path]
                : [];
            AppLog.Info($"WinUI drop: items={items.Count} paths={paths.Count}.");
            await ProcessDroppedFilesAsync(paths);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void InitializeElevatedFileDrop()
    {
        if (elevatedFileDropTarget is not null)
        {
            return;
        }

        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            elevatedFileDropTarget = new ElevatedFileDropTarget(
                hwnd,
                IsSourcePageDropPoint,
                paths => _ = ObserveDetachedAsync(ProcessDroppedFilesAsync(paths)),
                OnPowerTransition);
            UpdateFileDropAvailability();
        }
        catch (Exception error)
        {
            // The regular WinUI drag-and-drop path remains available for equal-integrity sources.
            AppLog.Error(error);
        }
    }


    private bool IsSourcePageDropPoint(int x, int y)
    {
        if (operation is not null)
        {
            return false;
        }

        double scale = Root.XamlRoot?.RasterizationScale ?? 0d;
        if (!double.IsFinite(scale) || scale <= 0)
        {
            return false;
        }

        // Any content page accepts the drop; the navigation pane does not.
        Windows.Foundation.Point viewportOrigin = ContentScroller.TransformToVisual(Root)
            .TransformPoint(new Windows.Foundation.Point());
        double leftDip = viewportOrigin.X;
        double topDip = viewportOrigin.Y;
        double rightDip = viewportOrigin.X + ContentScroller.ActualWidth;
        double bottomDip = viewportOrigin.Y + ContentScroller.ActualHeight;
        if (rightDip <= leftDip || bottomDip <= topDip)
        {
            AppLog.Info($"Drop bounds empty: viewport={viewportOrigin.X},{viewportOrigin.Y} " +
                $"{ContentScroller.ActualWidth}x{ContentScroller.ActualHeight}");
            return false;
        }

        double left = leftDip * scale;
        double top = topDip * scale;
        double right = rightDip * scale;
        double bottom = bottomDip * scale;
        bool accepted = x >= left && y >= top && x < right && y < bottom;
        AppLog.Info($"Drop point check {x},{y} scale={scale} bounds={left:F1},{top:F1},{right:F1},{bottom:F1} accepted={accepted}");
        return accepted;
    }

    private static async Task ObserveDetachedAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception error)
        {
            AppLog.Error(error);
        }
    }

    private async Task ProcessDroppedFilesAsync(IReadOnlyList<string> paths)
    {
        await EnqueueOnUiThreadAsync(async () =>
        {
            if (operation is not null)
            {
                return;
            }

            try
            {
                if (paths.Count != 1 || string.IsNullOrWhiteSpace(paths[0]))
                {
                    throw new InvalidDataException(OperationError.DropSingleFile);
                }
                if (currentPage == WorkspacePage.TurboBoost &&
                    ReferenceEquals(TurboTabs.SelectedItem, TurboDiagnosticsTab))
                {
                    await LoadDiagnosticsQrFileAsync(paths[0]);
                    return;
                }
                if (activeImage is not null)
                {
                    var dialog = new ContentDialog
                    {
                        Title = text["DropReplaceTitle"],
                        Content = Label(text["DropReplaceImage"]),
                        PrimaryButtonText = text["Yes"],
                        CloseButtonText = text["Cancel"],
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || operation is not null)
                    {
                        return;
                    }
                }

                await LoadFileAsync(paths[0]);
            }
            catch (Exception error)
            {
                ShowError(error);
            }
        });
    }

    private async Task LoadFileAsync(string path)
    {
        if (operation is not null)
        {
            return;
        }
        await RunOperation(async token =>
        {
            if (!FirmwarePackageLoader.HasSupportedInputExtension(path))
            {
                throw new InvalidDataException(OperationError.UnsupportedFileType);
            }

            try
            {
                if (FirmwarePackageLoader.IsPackagePath(path))
                {
                    FirmwarePackageInspection package = await FirmwarePackageLoader.InspectAsync(path, token);
                    if (package.Candidates.Count == 0)
                    {
                        throw new InvalidDataException(OperationError.PackageNoBiosImage);
                    }

                    FirmwarePackageCandidate? selected = await SelectPackageCandidateAsync(package.Candidates);
                    if (selected is null)
                    {
                        return;
                    }

                    BiosImage image = await MaterializePackageCandidateAsync(selected, token);
                    ShowImage(
                        image,
                        ImageSourceKind.File,
                        displayPath: Path.GetFullPath(path),
                        packageEntry: selected.LogicalPath);
                    return;
                }

                BiosImage rawImage = await BiosImageLoader.LoadValidatedAsync(path, token);
                ShowImage(rawImage, ImageSourceKind.File, displayPath: Path.GetFullPath(path));
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new IOException(OperationError.ImageUnavailable, error);
            }
        }, UiOperationKind.Loading);
    }

    private async Task<FirmwarePackageCandidate?> SelectPackageCandidateAsync(
        IReadOnlyList<FirmwarePackageCandidate> candidates)
    {
        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        string[] labels = candidates.Select(candidate => string.Format(
            text.Culture,
            text["PackageCandidateFormat"],
            candidate.LogicalPath,
            candidate.Data.Length / (double)UiDesign.BytesPerMebibyte,
            text[candidate.Image.Kind.ToString()])).ToArray();
        var selector = new ComboBox
        {
            ItemsSource = labels,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var content = new StackPanel
        {
            Spacing = UiDesign.DialogContentSpacing
        };
        content.Children.Add(new TextBlock
        {
            Text = text["PackageSelectionHint"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        content.Children.Add(selector);

        var dialog = new ContentDialog
        {
            Title = text["PackageSelectionTitle"],
            Content = content,
            PrimaryButtonText = text["Open"],
            CloseButtonText = text["Cancel"],
            DefaultButton = ContentDialogButton.Primary
        };
        ContentDialogResult result = await ShowDialogAsync(dialog);
        return result == ContentDialogResult.Primary && selector.SelectedIndex >= 0
            ? candidates[selector.SelectedIndex]
            : null;
    }

    private async Task<BiosImage> MaterializePackageCandidateAsync(
        FirmwarePackageCandidate candidate,
        CancellationToken cancellationToken)
    {
        string target = temporary.NewBiosPath(TemporaryBiosArtifact.PackageImport);
        try
        {
            await using (var output = new FileStream(target, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            }))
            {
                await output.WriteAsync(candidate.Data, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            BiosImage image = await BiosImageLoader.LoadValidatedAsync(target, cancellationToken);
            if (!string.Equals(image.Sha256, candidate.Image.Sha256, StringComparison.Ordinal))
            {
                throw new IOException(OperationError.OutputVerification);
            }
            return image;
        }
        catch
        {
            try
            {
                File.Delete(target);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                AppLog.Error(cleanupError);
            }
            throw;
        }
    }

    private async void ReadSystem(object sender, RoutedEventArgs e)
    {
        if (operation is not null)
        {
            return;
        }
        try
        {
            ResetActiveImageState();
            await RunOperation(async token =>
            {
                string destination = temporary.NewBiosPath(TemporaryBiosArtifact.SystemDump);
                var reporter = new Progress<double>(value => Progress.Value = value * UiDesign.ProgressPercentageScale);
                VerifiedFirmwareDump dump = await Task.Run(async () =>
                {
                    using var gate = new Semaphore(1, 1, ApplicationIdentity.SpiReadSemaphoreName);
                    if (!gate.WaitOne(0))
                    {
                        throw new IOException(OperationError.SpiBusy);
                    }
                    try
                    {
                        using var driver = ThrottleStopDriver.OpenForSpiDump(token);
                        return await VerifiedDump.CreateAsync(new X99SpiReader(driver), destination, reporter, token);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, token);
                ImageSourceKind source = dump.Scope switch
                {
                    FirmwareReadScope.FullSpi => ImageSourceKind.FullSpi,
                    FirmwareReadScope.PartialSpi => ImageSourceKind.PartialSpi,
                    _ => ImageSourceKind.BiosRegion
                };
                ShowImage(dump.Image, source, dumpRegions: dump.Regions);
            }, UiOperationKind.Dumping);
        }
        catch (Exception error)
        {
            ShowError(error);
        }
    }

    private async Task RunOperation(Func<CancellationToken, Task> action, UiOperationKind operationKind)
    {
        if (operation is not null)
        {
            return;
        }

        using var currentOperation = new CancellationTokenSource();
        operation = currentOperation;
        currentOperationKind = operationKind;
        UpdateInteractionState();
        UpdateFileDropAvailability();
        StatusHost.Visibility = Visibility.Visible;
        BusyPanel.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = operationKind is not (
            UiOperationKind.Dumping or UiOperationKind.FlashingImage or
            UiOperationKind.MeasuringTurboBoostComparison);
        Progress.Value = 0;
        BusyLabel.Text = text[operationKind.ToString()];
        StatusBar.IsOpen = false;

        try
        {
            // Return control to the dispatcher once so the busy indicator can be composed
            // before any operation-specific work begins. CPU-heavy mutation paths then run off the UI thread.
            await Task.Yield();
            currentOperation.Token.ThrowIfCancellationRequested();
            await action(currentOperation.Token);
        }
        catch (OperationCanceledException) when (currentOperation.IsCancellationRequested)
        {
            ShowOperationNotice(operationKind, string.Empty, text["Cancelled"], InfoBarSeverity.Informational);
        }
        catch (Exception error)
        {
            ShowOperationError(operationKind, error);
        }
        finally
        {
            if (ReferenceEquals(operation, currentOperation))
            {
                operation = null;
            }
            currentOperationKind = null;
            UpdateInteractionState();
            UpdateFileDropAvailability();
            BusyPanel.Visibility = Visibility.Collapsed;
            if (!StatusBar.IsOpen)
            {
                StatusHost.Visibility = Visibility.Collapsed;
            }
            if (closing)
            {
                Close();
            }
        }
    }

    private void CancelOperation(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void OnPowerTransition(bool resumed)
    {
        if (resumed && systemSuspending)
        {
            completedSleepCycles++;
            refreshCpuStateReadings?.Invoke();
        }
        systemSuspending = !resumed;

        // Sleep freezes the workloads used for voltage screening and benchmark scoring.
        if (currentOperationKind is UiOperationKind.TuningUndervolt or UiOperationKind.MeasuringTurboBoostComparison)
        {
            operation?.Cancel();
        }
    }

    private void StatusBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (operation is null)
        {
            StatusHost.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowError(Exception error)
    {
        AppLog.ReportError(error, "UI error");
        ShowStatus(text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
    }

    private void ShowOperationError(UiOperationKind operationKind, Exception error)
    {
        AppLog.ReportError(error, "Operation: " + operationKind);
        ShowOperationNotice(operationKind, text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
    }

    private void ShowOperationNotice(
        UiOperationKind operationKind,
        string title,
        string message,
        InfoBarSeverity severity)
    {
        if (operationKind == UiOperationKind.UpdatingCertificates)
        {
            SetNotice(SecureBootNoticeBar, title, message, severity);
            return;
        }
        if (operationKind == UiOperationKind.UpdatingUefiDriver && currentPage == WorkspacePage.ReBar)
        {
            SetNotice(ReBarNoticeBar, title, message, severity);
            return;
        }
        if (operationKind == UiOperationKind.UpdatingNvmeDriver)
        {
            SetNotice(DriveNoticeBar, title, message, severity);
            return;
        }
        if (operationKind is UiOperationKind.RemovingForeignUnlock or
            UiOperationKind.PreparingTurboBoost or
            UiOperationKind.PreparingNumaTopology or
            UiOperationKind.InstallingTurboBoostUnlock or
            UiOperationKind.MeasuringTurboBoostComparison or
            UiOperationKind.TuningUndervolt or
            UiOperationKind.UpdatingTurboCheckDriver)
        {
            SetNotice(TurboBoostNoticeBar, title, message, severity);
            return;
        }
        if (operationKind is UiOperationKind.UpdatingBeeper or UiOperationKind.UpdatingLogo or
            UiOperationKind.UpdatingSmartFan)
        {
            SetNotice(PersonalizationNoticeBar, title, message, severity);
            return;
        }
        if (operationKind == UiOperationKind.PreparingIntelEngineImage)
        {
            SetNotice(IntelMeNoticeBar, title, message, severity);
            return;
        }
        if (operationKind is UiOperationKind.PreparingRamTimingUnlock or UiOperationKind.ReadingMemorySpd)
        {
            SetNotice(RamNoticeBar, title, message, severity);
            return;
        }
        if (operationKind is UiOperationKind.SavingImage or UiOperationKind.FlashingImage)
        {
            SetNotice(SaveNoticeBar, title, message, severity);
            return;
        }

        ShowStatus(title, message, severity);
    }

    private string LocalizedErrorMessage(Exception error) =>
        error is Win32Exception win32 && WindowsErrorCodes.IsDriverLoadBlocked(win32.NativeErrorCode)
            ? text["DriverBlocked"]
            : text.Keys.Contains(error.Message)
                ? text[error.Message]
                : error is Win32Exception
                    ? error.Message
                    : text["UnexpectedError"];

    private void ShowStatus(string title, string message, InfoBarSeverity severity)
    {
        SetNotice(StatusBar, title, message, severity);
        StatusHost.Visibility = Visibility.Visible;
    }

    private void ShowImage(
        BiosImage image,
        ImageSourceKind source,
        WorkspacePage destination = WorkspacePage.Analysis,
        IReadOnlyList<FirmwareRegionReadStatus>? dumpRegions = null,
        string? displayPath = null,
        string? packageEntry = null)
    {
        IReadOnlyList<FirmwareRegionReadStatus> previousDumpRegions = activeDumpRegions;
        string? previousInputPath = activeInputPath;
        string? previousPackageEntry = activePackageEntry;

        activeImage = image;
        activeSource = source;
        if (source != ImageSourceKind.UpdatedImage)
        {
            activeOriginalSource = source;
            originalEngineReport = image.IntelEngineFirmware;
        }
        activeDumpRegions = source == ImageSourceKind.UpdatedImage
            ? previousDumpRegions
            : dumpRegions?.ToArray() ?? [];
        activeInputPath = source switch
        {
            ImageSourceKind.File => displayPath ?? image.FilePath,
            ImageSourceKind.UpdatedImage => previousInputPath,
            _ => null
        };
        activePackageEntry = source switch
        {
            ImageSourceKind.File => packageEntry,
            ImageSourceKind.UpdatedImage => previousPackageEntry,
            _ => null
        };
        pageScrollOffsets.Clear();
        ContentScroller.ChangeView(null, 0d, null, true);
        RenderActiveImageViews();
        ApplyImageAvailabilityState();
        NavigateTo(destination);
        if (destination == WorkspacePage.Analysis)
        {
            AnimateResults();
        }
        StatusBar.IsOpen = false;
        StatusHost.Visibility = Visibility.Collapsed;
    }

    private void AddFirmwareVolumePager(StackPanel host, IReadOnlyList<FirmwareVolume> volumes)
    {
        int shown = Math.Min(UiDesign.MaximumDisplayedFirmwareVolumes, volumes.Count);
        AddFirmwareVolumeRows(host, volumes, 0, shown);
        if (shown >= volumes.Count)
        {
            return;
        }

        int nextInsertionIndex = host.Children.Count;
        var progress = Label(string.Format(
            text.Culture,
            text["FirmwareVolumeDisplayProgress"],
            shown,
            volumes.Count));
        progress.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        host.Children.Add(progress);

        var more = new Button
        {
            Content = text["ShowMore"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, text["ShowMoreFirmwareVolumes"]);
        more.Click += (_, _) =>
        {
            int remaining = volumes.Count - shown;
            int pageSize = Math.Min(UiDesign.MaximumDisplayedFirmwareVolumes, remaining);
            AddFirmwareVolumeRows(host, volumes, shown, pageSize, insertionIndex: nextInsertionIndex);
            shown += pageSize;
            nextInsertionIndex += pageSize;
            progress.Text = string.Format(
                text.Culture,
                text["FirmwareVolumeDisplayProgress"],
                shown,
                volumes.Count);
            if (shown >= volumes.Count)
            {
                more.Visibility = Visibility.Collapsed;
            }
        };
        host.Children.Add(more);
    }

    private void AddFirmwareVolumeRows(
        StackPanel host,
        IReadOnlyList<FirmwareVolume> volumes,
        int start,
        int count,
        int? insertionIndex = null)
    {
        if (start < 0 || count < 0 || start > volumes.Count || count > volumes.Count - start)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        int end = start + count;
        int insertAt = insertionIndex ?? host.Children.Count;
        if (insertAt < 0 || insertAt > host.Children.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(insertionIndex));
        }
        for (int index = start; index < end; index++)
        {
            FirmwareVolume volume = volumes[index];
            Grid row = CreateRow(
                string.Format(text.Culture, text["OffsetHexFormat"], text["Offset"], volume.Offset),
                string.Format(text.Culture, text["VolumeValueFormat"],
                    volume.Length / (double)UiDesign.BytesPerKibibyte, text["Checksum"],
                    text[volume.HeaderChecksumValid ? "Valid" : "Invalid"], volume.FileSystem));
            host.Children.Insert(insertAt++, row);
        }
    }

    private string ImageDisplayName(BiosImage image, ImageSourceKind source) =>
        source == ImageSourceKind.File
            ? Path.GetFileName(activeInputPath ?? image.FilePath)
            : ImageSourceDisplayName(source);

    private string ActiveFileTooltip(BiosImage image)
    {
        string path = activeInputPath ?? image.FilePath;
        return string.IsNullOrWhiteSpace(activePackageEntry)
            ? path
            : string.Join(Environment.NewLine, path, activePackageEntry);
    }

    private string ImageSourceDisplayName(ImageSourceKind source) => source switch
    {
        ImageSourceKind.File => text["SourceFileName"],
        ImageSourceKind.UpdatedImage => text["SourceModifiedName"],
        ImageSourceKind.FullSpi or ImageSourceKind.PartialSpi or ImageSourceKind.BiosRegion => text["SourceSystemName"],
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private void RenderActiveImageViews()
    {
        if (activeImage is null || activeSource is null)
        {
            return;
        }

        BiosImage image = activeImage;
        Results.Children.Clear();
        SecureBootResults.Children.Clear();
        DriversResults.Children.Clear();
        DriveResults.Children.Clear();
        DriveNoticeBar.IsOpen = false;
        ReBarResults.Children.Clear();
        ReBarNoticeBar.IsOpen = false;
        ClearTurboBoostDetails();
        PersonalizationResults.Children.Clear();
        IntelMeResults.Children.Clear();
        TpmResults.Children.Clear();
        SaveResults.Children.Clear();
        RamResults.Children.Clear();
        SecureBootIssueHost.Children.Clear();
        SecureBootNoticeBar.IsOpen = false;
        TurboBoostNoticeBar.IsOpen = false;
        PersonalizationNoticeBar.IsOpen = false;
        SaveNoticeBar.IsOpen = false;
        RamNoticeBar.IsOpen = false;

        SecureBootReport secureBootReport = image.ManagedSecureBoot ?? image.SecureBoot;
        Results.Children.Add(BuildAnalysisStatusSummary(image));

        ShowFirmwareImageIdentity(image, activeSource.Value);

        if (activeSource == ImageSourceKind.PartialSpi)
        {
            FirmwareRegionReadStatus[] unreadableRegions = activeDumpRegions
                .Where(region => !region.Readable)
                .ToArray();
            FirmwareRegionReadStatus[] relevantUnreadableRegions = unreadableRegions
                .Where(region => region.Kind != FlashRegionKind.ME)
                .ToArray();

            // Keep PartialSpi metadata truthful. Explain unreadable Engine on its own page
            // and surface other unreadable regions here when they affect BIOS analysis/modification.
            bool managementEngineIsTheOnlyUnreadableRegion =
                unreadableRegions.Length > 0 && relevantUnreadableRegions.Length == 0;
            if (!managementEngineIsTheOnlyUnreadableRegion)
            {
                string unavailable = string.Join(
                    text["InlineListSeparator"],
                    relevantUnreadableRegions.Select(region => text["Region" + region.Kind]));
                string details = string.IsNullOrWhiteSpace(unavailable)
                    ? text["PartialSpiWarning"]
                    : string.Format(text.Culture, text["PartialSpiWarningWithRegions"], unavailable);
                Results.Children.Add(Notice(text["PartialSpiTitle"], details, InfoBarSeverity.Warning));
            }
        }

        var features = new Grid { Name = "AnalysisImageFeatures" };
        ShowTurboBoostOverview(image, features);
        if (TpmUiEnabled)
        {
            ShowTpmOverview(image.TpmFirmware, features);
        }
        ShowPersonalizationOverview(image.Personalization, features);
        UseResponsiveCards(features, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 3);
        Results.Children.Add(new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutResultsSpacing),
            Children =
            {
                new TextBlock
                {
                    Text = text["AnalysisImageFeatures"],
                    Style = UiResources.Get<Style>(UiResourceKeys.SectionTitleTextStyle)
                },
                features
            }
        });

        var securityCards = new Grid { Name = "AnalysisSecurityCards" };
        ShowSecureBootOverview(secureBootReport, securityCards);
        ShowDriverOverview(image.UefiDrivers, securityCards);
        UseResponsiveCards(securityCards, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 2);
        Results.Children.Add(securityCards);
        RenderIntelMePage();
        ShowPersonalizationDetails(image.Personalization);
        if (TpmUiEnabled)
        {
            if (currentPage == WorkspacePage.Tpm)
            {
                ShowTpmDetails(image.TpmFirmware);
            }
        }
        ShowSaveDetails(image);

        var structure = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutResultsSpacing) };
        Results.Children.Add(new Expander
        {
            Header = text["AnalysisStructureDetails"],
            Content = structure,
            IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });

        var volumes = Card(structure, string.Format(text.Culture, text["CountTitleFormat"],
            text["Volumes"], image.Volumes.Count));
        if (image.Volumes.Count == 0)
        {
            volumes.Children.Add(Label(text["NoVolumes"]));
        }
        else
        {
            AddFirmwareVolumePager(volumes, image.Volumes);
        }

        var regions = Card(structure, text["Regions"]);
        foreach (var region in image.Regions)
        {
            string formatKey = region.WithinImage ? "RegionValueFormat" : "RegionInvalidValueFormat";
            AddRow(regions, text["Region" + region.Kind], string.Format(text.Culture, text[formatKey],
                region.Offset, region.Length / (double)UiDesign.BytesPerKibibyte, text["Invalid"]));
        }
        if (image.Regions.Count == 0)
        {
            string noRegionsKey = activeSource == ImageSourceKind.BiosRegion
                ? "NoRegionsBiosRegion"
                : "NoRegions";
            regions.Children.Add(Label(text[noRegionsKey]));
        }

        var markers = Card(structure, text["Markers"]);
        markers.Children.Add(Label(image.Markers.Count == 0 ? text["NoMarkers"] : string.Join(text["InlineListSeparator"], image.Markers)));
        var hint = Label(text["MarkerHint"]);
        hint.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        markers.Children.Add(hint);

        ShowSecureBootDetails(secureBootReport, image.ManagedSecureBoot is not null);
        ShowDriverDetails(image.UefiDrivers);
        ShowDriveDetails(image);
        ShowReBarDetails(image);
        ShowTurboBoostDetails(image);
    }

    private InfoBar BuildAnalysisStatusSummary(BiosImage image)
    {
        SecureBootReport secureBootReport = image.ManagedSecureBoot ?? image.SecureBoot;
        UefiDriverReport driverReport = image.UefiDrivers;
        IReadOnlyList<string> structureIssues = image.Issues;
        IReadOnlyList<SecureBootNoticeItem> secureBootNotices =
            BuildSecureBootNotices(secureBootReport, includeMissingCertificates: false, includeUpdateBlocked: false);
        int secureBootErrors = secureBootNotices.Count(notice => notice.Severity == InfoBarSeverity.Error);
        int secureBootWarnings = secureBootNotices.Count(notice => notice.Severity == InfoBarSeverity.Warning);
        bool secureBootUnknown = secureBootReport.Certificates.Count == 0;

        int vulnerable = driverReport.Drivers.Count(driver =>
            driver.SecurityStatus == UefiDriverSecurityStatus.KnownVulnerable);
        int review = driverReport.Drivers.Count(driver =>
            driver.SecurityStatus == UefiDriverSecurityStatus.ReviewRecommended);
        int unknown = driverReport.Drivers.Count(driver =>
            driver.SecurityStatus == UefiDriverSecurityStatus.Unknown);
        int driverAttention = vulnerable + review + unknown;

        InfoBarSeverity secureBootSeverity = AnalysisGroupSeverity(
            secureBootErrors > 0, secureBootWarnings > 0 || secureBootReport.Incomplete, secureBootUnknown);
        InfoBarSeverity driverSeverity = AnalysisGroupSeverity(
            vulnerable > 0, driverAttention > 0 || driverReport.Incomplete, driverReport.Drivers.Count == 0);
        InfoBarSeverity structureSeverity = structureIssues.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        TpmFirmwareReport tpmReport = image.TpmFirmware;
        InfoBarSeverity tpmSeverity = tpmReport.Status switch
        {
            TpmFirmwareSupportStatus.SupportPresent => InfoBarSeverity.Success,
            TpmFirmwareSupportStatus.Inconclusive => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational
        };
        SmartFanStatus smartFanStatus = image.Personalization.SmartFan;
        bool smartFanS3Warning = SmartFanNeedsS3InstallWarning(image);
        InfoBarSeverity smartFanSeverity = smartFanStatus switch
        {
            SmartFanStatus.Installed => InfoBarSeverity.Success,
            SmartFanStatus.Available => smartFanS3Warning ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
            SmartFanStatus.Conflict => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational
        };
        TurboBoostUnlockStatus turboStatus = GetTurboBoostImageStatus(image);
        InfoBarSeverity turboSeverity = turboStatus switch
        {
            TurboBoostUnlockStatus.Detected => InfoBarSeverity.Success,
            TurboBoostUnlockStatus.Inconclusive => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational
        };
        InfoBarSeverity[] groupSeverities =
            [secureBootSeverity, driverSeverity, structureSeverity, tpmSeverity, smartFanSeverity, turboSeverity];
        InfoBarSeverity severity = AnalysisGroupSeverity(
            groupSeverities.Any(group => group == InfoBarSeverity.Error),
            groupSeverities.Any(group => group == InfoBarSeverity.Warning),
            groupSeverities.Any(group => group == InfoBarSeverity.Informational));
        string secureBootSummary;
        if (secureBootErrors > 0 && secureBootWarnings > 0)
        {
            secureBootSummary = string.Format(
                text.Culture,
                text["AnalysisSecureBootErrorsAndWarningsFormat"],
                secureBootErrors,
                secureBootWarnings);
        }
        else if (secureBootErrors > 0)
        {
            secureBootSummary = string.Format(
                text.Culture,
                text["AnalysisSecureBootErrorsFormat"],
                secureBootErrors);
        }
        else if (secureBootWarnings > 0)
        {
            secureBootSummary = string.Format(
                text.Culture,
                text["AnalysisSecureBootWarningsFormat"],
                secureBootWarnings);
        }
        else
        {
            secureBootSummary = secureBootUnknown
                ? text["AnalysisSecureBootUnknown"]
                : text["AnalysisSecureBootNoWarnings"];
        }

        var driverSummaries = new List<string>();
        if (driverAttention > 0)
        {
            driverSummaries.Add(string.Format(
                text.Culture,
                text["AnalysisUefiAttentionFormat"],
                driverAttention));
        }
        else if (!driverReport.Incomplete)
        {
            driverSummaries.Add(driverReport.Drivers.Count == 0
                ? text["AnalysisUefiNoDrivers"]
                : text["UefiDriverNoKnownIssuesNoticeTitle"]);
        }
        if (driverReport.Incomplete)
        {
            driverSummaries.Add(text["AnalysisUefiIncomplete"]);
        }

        Grid groups = new()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 8)
        };
        groups.Children.Add(AnalysisStatusGroup(
            text["SecureBootSummary"], secureBootSeverity, [secureBootSummary], ShowSecureBootPage));
        groups.Children.Add(AnalysisStatusGroup(
            text["UefiDriversSummary"], driverSeverity, driverSummaries, ShowDriversPage));
        groups.Children.Add(AnalysisStatusGroup(
            text["Checks"], structureSeverity,
            structureIssues.Count == 0 ? [text["AnalysisStructureNoKnownIssues"]] :
                structureIssues.Select(key => text[key]), ShowStructureDetailsPage));
        groups.Children.Add(AnalysisStatusGroup(
            text["AnalysisTpmSummary"], tpmSeverity, [TpmFirmwareStatusText(tpmReport.Status)], ShowTpmPage));
        groups.Children.Add(AnalysisStatusGroup(
            text["AnalysisSmartFanSummary"], smartFanSeverity,
            smartFanS3Warning
                ? [SmartFanStatusText(smartFanStatus), text["SmartFanS3NotInstalledWarning"]]
                : [SmartFanStatusText(smartFanStatus)],
            ShowPersonalizationPage));
        groups.Children.Add(AnalysisStatusGroup(
            text["AnalysisTurboBoostSummary"], turboSeverity, [TurboBoostStatusText(turboStatus)],
            ShowTurboBoostPage));
        UseResponsiveCards(groups, 240, maxColumns: 3);
        double maxWidth = UiResources.Get<double>(UiResourceKeys.LayoutAnalysisStatusMaxWidth);
        var content = new Grid { Children = { groups } };
        content.SizeChanged += (_, args) => groups.Width = Math.Min(args.NewSize.Width, maxWidth);

        return new InfoBar
        {
            Style = UiResources.Get<Style>(UiResourceKeys.AnalysisSummaryInfoBarStyle),
            IsOpen = true,
            IsClosable = false,
            IsIconVisible = false,
            Severity = severity,
            Title = text["AnalysisSecuritySummary"],
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
    }

    private static InfoBarSeverity AnalysisGroupSeverity(bool hasErrors, bool hasWarnings, bool unavailable) =>
        hasErrors ? InfoBarSeverity.Error :
        hasWarnings ? InfoBarSeverity.Warning :
        unavailable ? InfoBarSeverity.Informational :
        InfoBarSeverity.Success;

    private static (string Glyph, string StyleKey) AnalysisStatusIcon(InfoBarSeverity severity) => severity switch
    {
        InfoBarSeverity.Error => (UiGlyphs.Error, UiResourceKeys.AnalysisStatusErrorIconStyle),
        InfoBarSeverity.Warning => (UiGlyphs.Warning, UiResourceKeys.AnalysisStatusWarningIconStyle),
        InfoBarSeverity.Informational => (UiGlyphs.Info, UiResourceKeys.AnalysisStatusInformationIconStyle),
        _ => (UiGlyphs.CheckMark, UiResourceKeys.AnalysisStatusSuccessIconStyle)
    };

    private Grid AnalysisStatusGroup(
        string title, InfoBarSeverity severity, IEnumerable<string> statuses, RoutedEventHandler? showDetails)
    {
        var group = new Grid { ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing) };
        group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        group.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        (string glyph, string styleKey) = AnalysisStatusIcon(severity);
        var icon = new FontIcon
        {
            Glyph = glyph,
            Style = UiResources.Get<Style>(styleKey),
            FontSize = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconFontSize),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(icon,
            Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        group.Children.Add(icon);

        var content = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutNoticeSpacing)
        };
        Grid.SetColumn(content, 1);
        group.Children.Add(content);
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        foreach (string status in statuses)
        {
            TextBlock body = Label(status);
            body.Style = UiResources.Get<Style>(UiResourceKeys.AnalysisStatusTextStyle);
            content.Children.Add(body);
        }

        if (showDetails is null)
        {
            return group;
        }
        string caption = text["ShowDetails"];
        var details = new HyperlinkButton
        {
            Content = caption,
            Padding = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        details.Click += showDetails;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(details,
            string.Format(text.Culture, text["InlinePairFormat"], caption, title));
        content.Children.Add(details);
        return group;
    }

    private static Grid AdaptiveAnalysisColumns(
        FrameworkElement first, FrameworkElement second, GridLength secondColumnWidth,
        double minWideWidth, double wideSpacing, double stackedSpacing)
    {
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RowSpacing = stackedSpacing
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var secondColumn = new ColumnDefinition { Width = new GridLength(0) };
        grid.ColumnDefinitions.Add(secondColumn);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(first);
        Grid.SetRow(second, 1);
        grid.Children.Add(second);

        // Use the actual width inside the InfoBar, which includes its own insets.
        grid.SizeChanged += (_, args) =>
        {
            bool wide = args.NewSize.Width >= minWideWidth;
            if (Grid.GetColumn(second) == (wide ? 1 : 0))
            {
                return;
            }

            grid.ColumnSpacing = wide ? wideSpacing : 0;
            grid.RowSpacing = wide ? 0 : stackedSpacing;
            secondColumn.Width = wide ? secondColumnWidth : new GridLength(0);
            Grid.SetRow(second, wide ? 0 : 1);
            Grid.SetColumn(second, wide ? 1 : 0);
        };
        return grid;
    }

    private void ShowFirmwareImageIdentity(BiosImage image, ImageSourceKind source)
    {
        FirmwareImageIdentity identity = image.FirmwareIdentity;
        Results.Children.Add(IdentityScopeNote());
        var grid = new Grid { Name = "AnalysisIdentityCards" };
        StackPanel summary = Card(grid, text["Summary"]);
        AddRow(summary, text["Source"], ImageSourceDisplayName(source));
        AddRow(summary, text["Size"], string.Format(text.Culture, text["ByteSizeFormat"],
            image.Size, image.Size / (double)UiDesign.BytesPerMebibyte));
        AddRow(summary, text["Format"], text[image.Kind.ToString()]);
        if (source == ImageSourceKind.File ||
            (source == ImageSourceKind.UpdatedImage && !string.IsNullOrWhiteSpace(activeInputPath)))
        {
            AddImageActionButtons(summary, activeInputPath ?? image.FilePath, image.Sha256);
            if (!string.IsNullOrWhiteSpace(activePackageEntry))
            {
                AddRow(summary, text["PackageEntry"], activePackageEntry);
            }
        }
        else
        {
            AddImageActionButtons(summary, null, image.Sha256);
        }

        StackPanel bios = Card(grid, text["BiosInformation"]);
        AddRow(bios, text["Manufacturer"], IdentityValue(identity.BiosManufacturer, false, false));
        AddRow(bios, text["Version"], IdentityValue(identity.BiosVersion, identity.BiosMessageUnreadable, false));
        AddRow(bios, text["ReleaseDate"], IdentityReleaseDate(identity));

        StackPanel board = Card(grid, text["SystemBoard"]);
        AddRow(board, text["Manufacturer"], IdentityValue(
            identity.BoardManufacturer,
            identity.BoardCatalogUnavailable,
            identity.BoardMatched));
        AddRow(board, text["BoardModel"], IdentityValue(
            identity.BoardName,
            identity.BoardCatalogUnavailable,
            identity.BoardMatched));
        AddRow(board, text["Version"], IdentityValue(
            identity.BoardVersion,
            identity.BoardCatalogUnavailable,
            identity.BoardMatched));
        AddRow(board, text["SerialNumber"], IdentityValue(identity.BoardSerialNumber, false, true));

        UseResponsiveCards(grid, UiResources.Get<double>(UiResourceKeys.LayoutOverviewCardMinWidth), maxColumns: 3);
        Results.Children.Add(grid);
    }

    private FrameworkElement IdentityScopeNote()
    {
        var note = new Grid
        {
            ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        note.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        note.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        note.Children.Add(new FontIcon
        {
            Glyph = UiGlyphs.Info,
            FontSize = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconFontSize),
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        });
        var body = Label(text["IdentityImageScope"]);
        body.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        Grid.SetColumn(body, 1);
        note.Children.Add(body);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(note, text["IdentityImageScope"]);
        return note;
    }

    private void AddImageActionButtons(StackPanel panel, string? path, string sha256)
    {
        var buttons = new List<Button>();
        if (path is not null)
        {
            buttons.Add(CreateImageActionButton(
                text["ImageOpenFolder"], text["ImageOpenFolderTooltip"], text["Completed"],
                text["ImageOpenFolderFailed"], async () =>
                {
                    string? directory = Path.GetDirectoryName(path);
                    return directory is not null && Directory.Exists(directory) &&
                        await Windows.System.Launcher.LaunchFolderAsync(
                            await StorageFolder.GetFolderFromPathAsync(directory));
                }));
            buttons.Add(CreateImageActionButton(
                text["ImageCopyPath"], text["ImageCopyPathTooltip"], text["ImagePathCopied"],
                text["ImageCopyPathFailed"], () =>
                {
                    var data = new DataPackage();
                    data.SetText(path);
                    return Task.FromResult(Clipboard.SetContentWithOptions(data, null));
                }));
        }
        buttons.Add(CreateImageActionButton(
            text["Sha256Copy"], text["Sha256CopyTooltip"], text["Sha256Copied"],
            text["Sha256CopyFailed"], () =>
            {
                DataPackage data = Sha256ClipboardData(sha256);
                return Task.FromResult(Clipboard.SetContentWithOptions(data, null));
            }, sha256));

        var row = new Grid
        {
            Name = "AnalysisImageActions",
            ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        for (int index = 0; index < buttons.Count; index++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(buttons[index], index);
            row.Children.Add(buttons[index]);
        }
        panel.Children.Add(row);
    }

    private Button CreateImageActionButton(string caption, string tooltip, string successText, string errorText,
        Func<Task<bool>> action, string? tag = null)
    {
        var label = new TextBlock
        {
            Text = caption,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var check = new FontIcon
        {
            Glyph = UiGlyphs.CheckMark,
            Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 53, 153, 83)),
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = new Grid { MinHeight = 32, Children = { label, check } },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(6, 8, 6, 8),
            Tag = tag
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, caption);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(button,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += async (_, _) =>
        {
            try
            {
                if (await action())
                {
                    ShowActionButtonSuccess(button, successText);
                }
                else
                {
                    ShowStatus(text["Error"], errorText, InfoBarSeverity.Error);
                }
            }
            catch (Exception error)
            {
                AppLog.Error(error);
                ShowStatus(text["Error"], errorText, InfoBarSeverity.Error);
            }
        };
        return button;
    }

    private void ShowActionButtonSuccess(Button button, string successText)
    {
        SetActionButtonFeedback(button, copied: true, successText);
        int revision = actionFeedbackRevisions.TryGetValue(button, out int previous) ? previous + 1 : 1;
        actionFeedbackRevisions[button] = revision;
        _ = ResetActionButtonFeedbackAsync(button, revision);
    }

    private void SetActionButtonFeedback(Button button, bool copied, string successText)
    {
        if (button.Content is not Grid { Children.Count: 2 } content ||
            content.Children[0] is not TextBlock label || content.Children[1] is not FontIcon check)
        {
            return;
        }
        label.Opacity = copied ? 0 : 1;
        check.Visibility = copied ? Visibility.Visible : Visibility.Collapsed;
        string caption = label.Text;
        string normalTooltip = Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(button);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, copied ? successText : caption);
        ToolTipService.SetToolTip(button, copied ? successText : normalTooltip);
        if (copied)
        {
            FrameworkElementAutomationPeer.CreatePeerForElement(button)
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private async Task ResetActionButtonFeedbackAsync(Button button, int revision)
    {
        await Task.Delay(1800);
        if (!actionFeedbackRevisions.TryGetValue(button, out int current) || current != revision)
        {
            return;
        }
        SetActionButtonFeedback(button, copied: false, string.Empty);
    }

    private static DataPackage Sha256ClipboardData(string sha256)
    {
        var package = new DataPackage();
        package.SetText(sha256);
        return package;
    }

    private string IdentityValue(string? value, bool readError, bool notSpecified)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }
        if (readError)
        {
            return text["IdentityReadError"];
        }
        return notSpecified ? text["IdentityNotSpecified"] : text["IdentityNotPresent"];
    }

    private string IdentityReleaseDate(FirmwareImageIdentity identity)
    {
        if (!string.IsNullOrWhiteSpace(identity.BiosReleaseDate))
        {
            return FirmwareImageIdentity.TryParseBiosReleaseDate(identity.BiosReleaseDate, out DateOnly date)
                ? date.ToString(text["BiosReleaseDateFormat"], text.Culture)
                : string.Format(
                    text.Culture,
                    text["IdentityUnrecognizedValueFormat"],
                    identity.BiosReleaseDate);
        }
        if (identity.BiosMessageUnreadable)
        {
            return text["IdentityReadError"];
        }
        return identity.BiosMessagePresent ? text["IdentityNotSpecified"] : text["IdentityNotPresent"];
    }

    private static Border CreateCard(string title, out StackPanel panel)
    {
        panel = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutDynamicCardSpacing) };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Style = UiResources.Get<Style>(UiResourceKeys.SectionTitleTextStyle),
            TextWrapping = TextWrapping.Wrap
        });

        return new Border
        {
            Style = UiResources.Get<Style>(UiResourceKeys.CardBorderStyle),
            Child = panel
        };
    }

    private static StackPanel Card(Panel host, string title)
    {
        host.Children.Add(CreateCard(title, out StackPanel panel));
        return panel;
    }

    private static void UseResponsiveCards(Grid grid, double minCardWidth, int maxColumns)
    {
        double spacing = UiResources.Get<double>(UiResourceKeys.LayoutResultsSpacing);
        grid.RowSpacing = spacing;
        grid.ColumnSpacing = spacing;
        int columnLimit = Math.Clamp(grid.Children.Count, 1, maxColumns);
        Arrange(1);
        grid.SizeChanged += (_, args) =>
        {
            int columns = ResponsiveLayout.CardColumns(args.NewSize.Width, minCardWidth, spacing, columnLimit);
            if (columns != grid.ColumnDefinitions.Count)
            {
                Arrange(columns);
            }
        };

        void Arrange(int columns)
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (int column = 0; column < columns; column++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star)
                });
            }

            for (int index = 0; index < grid.Children.Count; index++)
            {
                if (index % columns == 0)
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                }
                var card = (FrameworkElement)grid.Children[index];
                Grid.SetRow(card, index / columns);
                Grid.SetColumn(card, index % columns);
            }
        }
    }

    private static Grid OverviewActionContent(string caption)
    {
        var content = new Grid { ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(new FontIcon
        {
            Glyph = UiGlyphs.Navigate,
            FontSize = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconFontSize)
        });
        var label = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        return content;
    }

    private static void SetHelpTooltip(TextBlock target, string explanation)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(target, explanation);
        if (ToolTipService.GetToolTip(target) is ToolTip { Content: TextBlock existing })
        {
            existing.Text = explanation;
            return;
        }

        var tooltip = new ToolTip
        {
            Content = new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 },
            PlacementTarget = target,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom
        };
        ToolTipService.SetToolTip(target, tooltip);
        target.IsTabStop = true;
        target.UseSystemFocusVisuals = true;
        bool keyboardFocus = false;
        target.GettingFocus += (_, args) => keyboardFocus = args.FocusState == FocusState.Keyboard;
        target.GotFocus += (_, _) =>
        {
            if (keyboardFocus)
            {
                tooltip.IsOpen = true;
            }
        };
        target.LostFocus += (_, _) => tooltip.IsOpen = false;
        target.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape && tooltip.IsOpen)
            {
                tooltip.IsOpen = false;
                args.Handled = true;
            }
        };
    }

    private static void AddRowWithHelp(StackPanel panel, string name, string value, string explanation)
    {
        Grid row = CreateRow(name, value);
        SetHelpTooltip((TextBlock)row.Children[0], explanation);
        panel.Children.Add(row);
    }

    private static TextBlock Label(string value) => new()
    {
        Text = value,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };

    private static FrameworkElement NoticeContent(string title, string message)
    {
        var content = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutNoticeSpacing) };
        if (!string.IsNullOrWhiteSpace(title))
        {
            content.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }

        content.Children.Add(Label(message));
        return content;
    }

    private InfoBar Notice(string title, string message, InfoBarSeverity severity, bool isClosable = false)
    {
        var bar = new InfoBar
        {
            IsOpen = true,
            IsClosable = isClosable,
            Content = NoticeContent(title, message),
            Severity = severity,
            Tag = message
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bar, AccessibleNoticeName(title, message));
        return bar;
    }

    private void SetNotice(InfoBar bar, string title, string message, InfoBarSeverity severity)
    {
        bar.Title = string.Empty;
        bar.Message = string.Empty;
        bar.Content = NoticeContent(title, message);
        bar.Tag = message;
        bar.Severity = severity;
        bar.IsOpen = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(bar, AccessibleNoticeName(title, message));
    }

    private string AccessibleNoticeName(string title, string message) =>
        string.IsNullOrWhiteSpace(title)
            ? message
            : string.Format(text.Culture, text["NoticeAutomationNameFormat"], title, message);

    private static string NoticeMessage(InfoBar bar) => bar.Tag as string ?? string.Empty;

    private static void AddRow(StackPanel panel, string name, string value) =>
        panel.Children.Add(CreateRow(name, value));

    private static Grid CreateRow(string name, string value) => CreateRow(name, Label(value));

    private static Grid CreateRow(string name, FrameworkElement value)
    {
        var row = new Grid { ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutRowColumnSpacing) };
        row.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(UiResources.Get<double>(UiResourceKeys.LayoutRowLabelWidth))
        });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var title = Label(name);
        title.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity);
        Grid.SetColumn(value, 1);
        row.Children.Add(title);
        row.Children.Add(value);
        return row;
    }

}
