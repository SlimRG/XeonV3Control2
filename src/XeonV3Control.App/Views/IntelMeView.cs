using XeonV3Control.App.Hardware;
using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    private enum IntelEngineAvailability
    {
        NoImage,
        Available,
        MissingRegion,
        UnreadableRegion,
        Placeholder,
        NotIntelSpi
    }

    private bool HasUsableIntelEngineRegion() =>
        GetIntelEngineAvailability() == IntelEngineAvailability.Available;

    private IntelEngineAvailability GetIntelEngineAvailability()
    {
        if (activeImage is not BiosImage image || activeSource is null)
        {
            return IntelEngineAvailability.NoImage;
        }

        // ShowImage preserves hardware read status across UpdatedImage mutations.
        // Check it first because an unreadable region is filled with FF by the reader.
        FirmwareRegionReadStatus? status = activeDumpRegions.LastOrDefault(region => region.Kind == FlashRegionKind.ME);
        if (status is { Readable: false })
        {
            return IntelEngineAvailability.UnreadableRegion;
        }

        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is null)
        {
            return activeOriginalSource is ImageSourceKind.BiosRegion or ImageSourceKind.PartialSpi ||
                image.Kind == ImageKind.IntelSpiImage || image.Regions.Count > 0
                ? IntelEngineAvailability.MissingRegion
                : IntelEngineAvailability.NotIntelSpi;
        }

        // A mapped region in a hardware dump must have positive read provenance.
        if (activeDumpRegions.Count > 0 && status is null ||
            activeDumpRegions.Count == 0 && activeSource is not (ImageSourceKind.File or ImageSourceKind.UpdatedImage))
        {
            return IntelEngineAvailability.UnreadableRegion;
        }

        return image.IntelEngineFirmware.RegionPresent
            ? IntelEngineAvailability.Available
            : IntelEngineAvailability.Placeholder;
    }

    private void RenderIntelMePage()
    {
        IntelMeResults.Children.Clear();
        IntelMeNoticeBar.IsOpen = false;
        if (activeImage is not BiosImage image)
        {
            return;
        }

        IntelEngineAvailability availability = GetIntelEngineAvailability();
        SetHelpTooltip(IntelMeHeading, text["IntelMeFirmwareHelp"]);
        if (availability != IntelEngineAvailability.Available)
        {
            string reasonKey = availability switch
            {
                IntelEngineAvailability.MissingRegion => "IntelMeUnavailableMissingRegion",
                IntelEngineAvailability.UnreadableRegion => "IntelMeUnavailableUnreadableRegion",
                IntelEngineAvailability.Placeholder => "IntelMeUnavailablePlaceholder",
                IntelEngineAvailability.NotIntelSpi => "IntelMeUnavailableNotIntelSpi",
                _ => "IntelMeUnavailableMissingRegion"
            };
            SetNotice(IntelMeNoticeBar, text["IntelMeUnavailableTitle"], text[reasonKey], InfoBarSeverity.Warning);
            return;
        }

        StackPanel summary = Card(IntelMeResults, text["IntelMeImageSummary"]);
        AddRow(summary, text["IntelMeFamily"], EngineFamilyText(image.IntelEngineFirmware.Family));
        AddRow(summary, text["IntelMeVersion"], image.IntelEngineFirmware.Version ?? text["NotAvailable"]);
        AddRow(summary, text["IntelMeCatalogProfile"], IntelMeCatalogProfileText(image.IntelEngineFirmware));
        FlashRegion? engine = image.Regions.SingleOrDefault(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage && region.Offset >= 0 && region.Length > 0);
        if (engine is not null)
        {
            AddRow(summary, text["IntelMeRegion"], $"0x{engine.Offset:X8}+0x{engine.Length:X}");
        }
        AddRow(summary, text["IntelMeSha256"], image.IntelEngineFirmware.RegionSha256 ?? text["NotAvailable"]);
        AddRow(summary, text["IntelMePartitions"], image.IntelEngineFirmware.PartitionCount.ToString("N0", text.Culture));
        AddRow(summary, text["IntelMeModules"], image.IntelEngineFirmware.ModuleCount.ToString("N0", text.Culture));
        ShowSpiProtection(summary);
        ShowMeUpdates(summary, image);
        ShowMeCleanPlan(summary, image);
    }

    private string IntelMeCatalogProfileText(IntelEngineFirmwareReport report)
    {
        string family = EngineFamilyText(report.Family);
        IntelEngineCatalogEntry? entry = IntelEngineCatalog.PinnedEntries.FirstOrDefault(candidate =>
            candidate.Family == family && candidate.Version == report.Version && candidate.Size == report.RegionLength &&
            string.Equals(candidate.Sha256, report.RegionSha256, StringComparison.OrdinalIgnoreCase));
        return entry is null ? text["IntelMeCatalogNoMatch"] : $"{entry.Family} {entry.Version}";
    }

    private readonly Dictionary<string, bool> intelMeCleanCache = new(StringComparer.OrdinalIgnoreCase);

    private void ShowMeCleanPlan(StackPanel parent, BiosImage image)
    {
        StackPanel card = Card(parent, text["IntelMeCleanTitle"]);
        card.Children.Add(Label(text["IntelMePrivacyScope"]));
        bool cleaned = IsIntelMeAlreadyCleaned(image);
        AddRow(card, text["Status"], text[cleaned ? "IntelMeCleanApplied" : "IntelMeCleanNotApplied"]);
        var clean = new Button
        {
            Content = text[cleaned ? "IntelMeCleanAlreadyApplied" : "IntelMeCleanFlash"],
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !cleaned
        };
        if (!cleaned) clean.Click += async (_, _) => await ApplyCleanedIntelMeAsync(image);
        card.Children.Add(clean);

        var links = new StackPanel
        {
            Spacing = 2,
            Opacity = UiResources.Get<double>(UiResourceKeys.LayoutSecondaryTextOpacity)
        };
        links.Children.Add(new HyperlinkButton
        {
            Content = text["IntelMePrivacyReference"],
            NavigateUri = new Uri("https://github.com/corna/me_cleaner")
        });
        links.Children.Add(new HyperlinkButton
        {
            Content = text["IntelMePrivacyArticle"],
            NavigateUri = new Uri("https://habr.com/ru/companies/pt/articles/336242/?ysclid=my6ob0vod1251299788")
        });
        card.Children.Add(links);
    }

    private bool IsIntelMeAlreadyCleaned(BiosImage image)
    {
        string? sha = image.IntelEngineFirmware.RegionSha256;
        if (string.IsNullOrWhiteSpace(sha)) return false;
        if (intelMeCleanCache.TryGetValue(sha, out bool cached)) return cached;
        bool cleaned = false;
        try
        {
            (byte[] source, FlashRegion region) = ReadActiveEngineSource(image);
            byte[] current = source.AsSpan((int)region.Offset, (int)region.Length).ToArray();
            IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(current);
            cleaned = plan.Issues.Count == 0 && plan.Target.AsSpan().SequenceEqual(current);
        }
        catch (Exception error)
        {
            AppLog.Error(error);
        }
        intelMeCleanCache[sha] = cleaned;
        return cleaned;
    }

    private void ShowMeUpdates(StackPanel parent, BiosImage image)
    {
        StackPanel card = Card(parent, text["IntelMeUpdateTitle"]);
        EngineUpdateChoices choices = EngineUpdateLibrary.UpgradesFor(image.IntelEngineFirmware);
        if (choices.Sps.Count == 0 && choices.Me.Count == 0)
        {
            card.Children.Add(Label(text["IntelMeUpdateNoNewerEmbedded"]));
        }
        foreach (EngineUpdatePackage package in choices.Sps)
        {
            var embedded = new Button
            {
                Content = string.Format(text.Culture, text["IntelMeUpdateEmbedded"], package.Version),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            embedded.Click += async (_, _) => await UpdateIntelEngineFromEmbeddedAsync(image, package);
            card.Children.Add(embedded);
        }
        foreach (MeUpdatePackage package in choices.Me)
        {
            var embedded = new Button
            {
                Content = string.Format(text.Culture, text["IntelMeUpdateEmbeddedMe"], package.Version),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            embedded.Click += async (_, _) => await UpdateIntelEngineFromEmbeddedMeAsync(image, package);
            card.Children.Add(embedded);
        }
    }

    private async Task UpdateIntelEngineFromEmbeddedMeAsync(BiosImage image, MeUpdatePackage package)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image) || !HasUsableIntelEngineRegion())
            return;
        try
        {
            await RunOperation(async token =>
            {
                (byte[] source, FlashRegion region) = ReadActiveEngineSource(image);
                byte[] target = await Task.Run(() => EngineUpdateLibrary.BuildMeUpdate(
                    source.AsSpan((int)region.Offset, (int)region.Length), package, token), token);
                await ApplyEngineToWorkingImageAsync(image, target, TemporaryBiosArtifact.IntelEngineUpdate,
                    "IntelMeUpdateAppliedMessage", token);
            }, UiOperationKind.PreparingIntelEngineImage);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.PreparingIntelEngineImage, error);
        }
    }

    private async Task UpdateIntelEngineFromEmbeddedAsync(BiosImage image, EngineUpdatePackage package)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image) || !HasUsableIntelEngineRegion())
            return;
        try
        {
            await RunOperation(async token =>
            {
                (byte[] source, FlashRegion region) = ReadActiveEngineSource(image);
                byte[] target = await Task.Run(() => EngineUpdateLibrary.BuildSpsUpdate(
                    source.AsSpan((int)region.Offset, (int)region.Length), package, token), token);
                await ApplyEngineToWorkingImageAsync(image, target, TemporaryBiosArtifact.IntelEngineUpdate,
                    "IntelMeUpdateAppliedMessage", token);
            }, UiOperationKind.PreparingIntelEngineImage);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.PreparingIntelEngineImage, error);
        }
    }

    private async Task ApplyCleanedIntelMeAsync(BiosImage image)
    {
        if (operation is not null || !ReferenceEquals(activeImage, image) || !HasUsableIntelEngineRegion())
            return;
        try
        {
            await RunOperation(async token =>
            {
                (byte[] source, FlashRegion region) = ReadActiveEngineSource(image);
                byte[] target;
                try
                {
                    target = await Task.Run(() =>
                    {
                        IntelEngineWritePlan plan = IntelEngineWritePlanner.PlanCleaned(
                            source.AsSpan((int)region.Offset, (int)region.Length), token);
                        if (!plan.CanWrite)
                        {
                            throw new InvalidDataException(OperationError.IntelMeRegionInvalid,
                                new InvalidDataException(string.Join(Environment.NewLine, plan.Issues)));
                        }
                        return plan.Target;
                    }, token);
                }
                catch (InvalidDataException error) when (error.InnerException is not null)
                {
                    throw error.InnerException;
                }
                await ApplyEngineToWorkingImageAsync(image, target, TemporaryBiosArtifact.IntelEngineClean,
                    "IntelMeCleanAppliedMessage", token);
            }, UiOperationKind.PreparingIntelEngineImage);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.PreparingIntelEngineImage, error);
        }
    }

    private async Task ApplyEngineToWorkingImageAsync(BiosImage image, byte[] targetRegion,
        TemporaryBiosArtifact artifact, string completedKey, CancellationToken token)
    {
        string destination = temporary.NewBiosPath(artifact);
        BiosImage updated = await Task.Run(() => IntelEngineImageUpdater.ReplaceRegionFileAsync(
            image.FilePath, destination, image, targetRegion, token), token);
        if (artifact == TemporaryBiosArtifact.IntelEngineClean &&
            updated.IntelEngineFirmware.RegionSha256 is { Length: > 0 } cleanedSha)
            intelMeCleanCache[cleanedSha] = true;
        ShowImage(updated, ImageSourceKind.UpdatedImage, WorkspacePage.IntelMe);
        SetNotice(IntelMeNoticeBar, text["Completed"], text[completedKey], InfoBarSeverity.Success);
    }

    private static (byte[] Source, FlashRegion Region) ReadActiveEngineSource(BiosImage image)
    {
        FlashRegion? region = image.Regions.SingleOrDefault(item =>
            item.Kind == FlashRegionKind.ME && item.WithinImage && item.Offset >= 0 && item.Length > 0);
        if (region is null || image.FilePath is not { Length: > 0 } path || !File.Exists(path))
        {
            throw new InvalidDataException(OperationError.IntelMeRegionInvalid);
        }
        byte[] source = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(source)), image.Sha256, StringComparison.Ordinal))
        {
            throw new IOException(OperationError.OutputVerification);
        }
        return (source, region);
    }

    private void ShowSpiProtection(StackPanel parent)
    {
        StackPanel card = Card(parent, text["IntelMeSpiProtection"]);
        var values = new StackPanel { Spacing = 4 };
        card.Children.Add(values);
        var read = new Button
        {
            Content = text["IntelMeSpiProtectionRead"],
            HorizontalAlignment = HorizontalAlignment.Left
        };
        read.Click += async (_, _) =>
        {
            read.IsEnabled = false;
            values.Children.Clear();
            try
            {
                X99SpiFlasher.SpiProtectionSnapshot snapshot = await Task.Run(() =>
                {
                    using ThrottleStopDriver driver = ThrottleStopDriver.Open(cancellationToken: CancellationToken.None);
                    return new X99SpiFlasher(driver).ReadProtectionSnapshot();
                });
                AddProtectionDetail(values, "FRAP", FormatFrap(snapshot.Permissions),
                    text["IntelMeSpiFrapExplanation"]);
                for (int index = 0; index < snapshot.ProtectedRanges.Length; ++index)
                {
                    uint range = snapshot.ProtectedRanges[index];
                    bool active = (range & X99Platform.Spi.ProtectedRangeWriteProtection) != 0;
                    string explanation = active && RangeBoundsValid(range)
                        ? text["IntelMeSpiProtectedRangeOnExplanation"]
                        : active ? text["IntelMeSpiProtectedRangeInvalidExplanation"]
                        : text["IntelMeSpiProtectedRangeOffExplanation"];
                    AddProtectionDetail(values, $"PR{index}", FormatProtectedRange(range), explanation);
                }
                AddProtectionDetail(values, "BIOS_CNTL", FormatBiosControl(snapshot.BiosControl),
                    FormatBiosControlExplanation(snapshot.BiosControl));
            }
            catch (Exception error)
            {
                values.Children.Add(Label(error.Message));
            }
            finally
            {
                read.IsEnabled = true;
            }
        };
        card.Children.Add(read);
    }

    private static void AddProtectionDetail(StackPanel values, string name, string summary, string explanation)
    {
        AddRow(values, name, summary + Environment.NewLine + explanation);
    }

    private static bool RangeBoundsValid(uint value)
    {
        uint start = (value & X99Platform.Spi.ProtectedRangeFieldMask) << X99Platform.Spi.RegionAddressShift;
        uint end = ((value >> 16) & X99Platform.Spi.ProtectedRangeFieldMask) << X99Platform.Spi.RegionAddressShift |
            X99Platform.Spi.RegionTailMask;
        return start <= end;
    }

    private string FormatFrap(uint permissions)
    {
        string YesNo(uint bit) => text[((permissions & bit) != 0) ? "IntelMeSpiAllowed" : "IntelMeSpiDenied"];
        return string.Format(text.Culture, text["IntelMeSpiFrapFormat"], permissions,
            YesNo(X99Platform.Spi.BiosRegionReadAccess),
            YesNo(X99Platform.Spi.BiosRegionReadAccess << 8),
            YesNo(X99Platform.Spi.ManagementEngineRegionReadAccess),
            YesNo(X99Platform.Spi.ManagementEngineRegionReadAccess << 8));
    }

    private string FormatProtectedRange(uint value)
    {
        if ((value & X99Platform.Spi.ProtectedRangeWriteProtection) == 0)
            return string.Format(text.Culture, text["IntelMeSpiProtectedRangeOff"], value);
        uint start = (value & X99Platform.Spi.ProtectedRangeFieldMask) << X99Platform.Spi.RegionAddressShift;
        uint end = ((value >> 16) & X99Platform.Spi.ProtectedRangeFieldMask) << X99Platform.Spi.RegionAddressShift |
            X99Platform.Spi.RegionTailMask;
        return start <= end
            ? string.Format(text.Culture, text["IntelMeSpiProtectedRangeOn"], value, start, end)
            : string.Format(text.Culture, text["IntelMeSpiProtectedRangeInvalid"], value);
    }

    private string FormatBiosControl(byte control)
    {
        bool biosWe = (control & X99Platform.BiosWriteEnable) != 0;
        bool ble = (control & X99Platform.BiosLockEnable) != 0;
        bool smmBwp = (control & X99Platform.SmmBiosWriteProtection) != 0;
        string state(bool set) => text[set ? "IntelMeSpiBitOn" : "IntelMeSpiBitOff"];
        string consequence = smmBwp ? text["IntelMeSpiSmmProtected"] :
            text[biosWe ? "IntelMeSpiBiosWriteEnabled" : "IntelMeSpiBiosWriteDisabled"];
        return string.Format(text.Culture, text["IntelMeSpiBiosControlFormat"], control,
            state(biosWe), state(ble), state(smmBwp), consequence);
    }

    private string FormatBiosControlExplanation(byte control)
    {
        string explanation = text["IntelMeSpiBiosControlExplanation"];
        byte other = (byte)(control & ~(X99Platform.BiosWriteEnable | X99Platform.BiosLockEnable |
            X99Platform.SmmBiosWriteProtection));
        if (other != 0)
        {
            explanation += Environment.NewLine + string.Format(text.Culture, text["IntelMeSpiOtherBitsFormat"], other);
        }
        return explanation;
    }

    private async Task VerifyIntelMeCleanupCardAsync(string smokeDirectory)
    {
        string? originalRegion = (activeImage as BiosImage)?.IntelEngineFirmware.RegionSha256;
        Button? clean = FindIntelMeButton("IntelMeCleanFlash");
        if (clean is not { IsEnabled: true })
        {
            throw new IOException("Intel ME cleanup must start from the not-applied state.");
        }
        await InvokeAnalysisControlAsync(clean);
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (operation is not null || activeImage is not BiosImage updated ||
               string.Equals(updated.IntelEngineFirmware.RegionSha256, originalRegion, StringComparison.OrdinalIgnoreCase))
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new IOException("Intel ME cleanup did not finish.");
            }
            await Task.Delay(100);
            Root.UpdateLayout();
        }
        Button? applied = FindIntelMeButton("IntelMeCleanAlreadyApplied");
        if (applied is not { IsEnabled: false } ||
            !IntelMeLabels().Contains(text["IntelMeCleanApplied"]))
        {
            throw new IOException("Intel ME cleanup card did not update after writing the cleaned region.");
        }
        await Task.Delay(UiDesign.SmokeRenderSettleMilliseconds);
        Root.UpdateLayout();
        string screenshot = Path.Combine(smokeDirectory, "intelme-cleaned.png");
        File.WriteAllBytes(screenshot, []);
        await UiSmoke.CaptureAsync(Root, screenshot);
        return;

        Button? FindIntelMeButton(string key)
        {
            string caption = text[key];
            return IntelMeElements().OfType<Button>().SingleOrDefault(button => Equals(button.Content, caption));
        }

        HashSet<string> IntelMeLabels() => IntelMeElements().OfType<TextBlock>()
            .Select(label => label.Text).ToHashSet();
    }

    private IEnumerable<FrameworkElement> IntelMeElements()
    {
        static IEnumerable<FrameworkElement> Visit(FrameworkElement element)
        {
            yield return element;
            IEnumerable<FrameworkElement> children = element switch
            {
                Panel panel => panel.Children.OfType<FrameworkElement>(),
                Border { Child: FrameworkElement child } => [child],
                _ => []
            };
            foreach (FrameworkElement child in children.SelectMany(Visit)) yield return child;
        }
        return IntelMeResults.Children.OfType<FrameworkElement>().SelectMany(Visit);
    }

    private string EngineFamilyText(IntelEngineFirmwareFamily family) => family switch
    {
        IntelEngineFirmwareFamily.ServerPlatformServices => "SPS",
        IntelEngineFirmwareFamily.ManagementEngine => "ME",
        _ => text["NotAvailable"]
    };
}
