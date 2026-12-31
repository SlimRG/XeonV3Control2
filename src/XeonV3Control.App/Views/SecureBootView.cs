using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using XeonV3Control.Core;

namespace XeonV3Control.App;

public sealed partial class MainWindow
{
    /// <summary>
    /// PKCS#8 private key of the self-signed Platform Key created by the last Secure Boot
    /// repair, kept for the session so the user can persist it. Null when the repair did
    /// not create a new Platform Key.
    /// </summary>
    private byte[]? platformKeyPrivateKey;

    private static StackPanel IconText(string glyph, string caption)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconSpacing)
        };
        panel.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = UiResources.Get<double>(UiResourceKeys.LayoutInlineIconFontSize)
        });
        panel.Children.Add(new TextBlock { Text = caption });
        return panel;
    }

    private void DecorateButtons()
    {
        OpenButton.Content = IconText(UiGlyphs.OpenFile, text["Open"]);
        ReadButton.Content = IconText(UiGlyphs.ReadFirmware, text["Read"]);
        CancelButton.Content = IconText(UiGlyphs.Cancel, text["Cancel"]);
        ToolTipService.SetToolTip(OpenButton, text["FileTip"]);
        ToolTipService.SetToolTip(ReadButton, text["ReadTip"]);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OpenButton, text["Open"]);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ReadButton, text["Read"]);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CancelButton, text["Cancel"]);
    }

    private void ShowSecureBootOverview(SecureBootReport report, Panel host)
    {
        StackPanel card = Card(host, text["SecureBootSummary"]);
        var noticeHost = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutNoticeStackSpacing)
        };
        AddSecureBootNotices(
            noticeHost,
            report,
            includeMissingCertificates: false,
            includeUpdateBlocked: false);
        card.Children.Add(noticeHost);

        int presentModern = report.Certificates.Count(certificate => certificate.Modern);
        var metrics = new Grid
        {
            ColumnSpacing = UiResources.Get<double>(UiResourceKeys.LayoutSecureBootMetricsColumnSpacing)
        };
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metrics.Children.Add(Metric(text["Certificates"], report.Certificates.Count.ToString(text.Culture)));
        FrameworkElement modern = Metric(text["Microsoft2023"], presentModern.ToString(text.Culture));
        Grid.SetColumn(modern, 1);
        metrics.Children.Add(modern);
        card.Children.Add(metrics);

        var detailsButton = new Button
        {
            Content = IconText(UiGlyphs.Navigate, text["OpenSecureBoot"]),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        detailsButton.Click += ShowSecureBootPage;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(detailsButton, text["OpenSecureBoot"]);
        card.Children.Add(detailsButton);
    }

    private void AddSecureBootNotices(
        StackPanel host,
        SecureBootReport report,
        bool includeMissingCertificates,
        bool includeUpdateBlocked)
    {
        foreach (SecureBootNoticeItem notice in BuildSecureBootNotices(
                     report,
                     includeMissingCertificates,
                     includeUpdateBlocked))
        {
            host.Children.Add(CreateSecureBootNotice(notice));
        }
    }

    private IReadOnlyList<SecureBootNoticeItem> BuildSecureBootNotices(
        SecureBootReport report,
        bool includeMissingCertificates,
        bool includeUpdateBlocked)
    {
        var notices = new List<SecureBootNoticeItem>();

        if (report.Certificates.Count == 0)
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeUnknownTitle"],
                text["CertUnknown"],
                InfoBarSeverity.Informational));
        }
        else
        {
            // Retained Microsoft 2011 db CAs are intentional compatibility anchors after repair.
            // Only report legacy certificates that still need attention.
            if (report.HasUnretainedLegacy)
            {
                notices.Add(new SecureBootNoticeItem(
                    text["CertNoticeLegacyTitle"],
                    text["CertLegacy"],
                    report.HasRemovableLegacyCertificates ? InfoBarSeverity.Warning : InfoBarSeverity.Informational));
            }

            if (report.Missing2023.Count > 0)
            {
                string message = text["CertMissing"];
                if (includeMissingCertificates)
                {
                    string missing = string.Join(Environment.NewLine, report.Missing2023.Select(certificate =>
                        string.Format(text.Culture, text["InlinePairFormat"], certificate.Role, certificate.DisplayName)));
                    message = string.Join(
                        Environment.NewLine,
                        message,
                        text["CertMissingNames"],
                        missing);
                }

                notices.Add(new SecureBootNoticeItem(
                    text["CertNoticeMissingTitle"],
                    message,
                    InfoBarSeverity.Warning));
            }

            if (!report.HasRemovableLegacyCertificates && report.Missing2023.Count == 0 && !report.HasDangerousCertificate)
            {
                notices.Add(new SecureBootNoticeItem(
                    text["CertNoticeModernTitle"],
                    text["CertModern"],
                    InfoBarSeverity.Success));
            }
        }

        if (report.HasTestKey)
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeTestKeyTitle"],
                text["CertTestKey"],
                InfoBarSeverity.Warning));
        }
        if (report.HasDangerousNonTestCertificate)
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeDangerousTitle"],
                text["CertDangerous"],
                InfoBarSeverity.Warning));
        }
        if (report.Incomplete)
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeIncompleteTitle"],
                text["CertIncomplete"],
                InfoBarSeverity.Warning));
        }
        if (report.HasCertificateIntegrityFailure)
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeIntegrityTitle"],
                text["CertIntegrityWarning"],
                InfoBarSeverity.Error));
        }
        if (report.HasCertificateCryptographicWarning)
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeCryptoTitle"],
                text["CertCryptoWarning"],
                InfoBarSeverity.Warning));
        }

        bool maintenanceRequired = report.Missing2023.Count > 0 ||
            report.HasRemovableLegacyCertificates || report.HasDangerousCertificate;
        if (includeUpdateBlocked && maintenanceRequired && !SecureBootMutationPolicy.CanModify(report))
        {
            notices.Add(new SecureBootNoticeItem(
                text["CertNoticeUpdateBlockedTitle"],
                text["CertUpdateBlocked"],
                InfoBarSeverity.Warning));
        }

        return notices
            .DistinctBy(notice => (notice.Title, notice.Message, notice.Severity))
            .ToArray();
    }

    private InfoBar CreateSecureBootNotice(SecureBootNoticeItem notice)
    {
        var bar = new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Title = notice.Title,
            Message = notice.Message,
            Severity = notice.Severity
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            bar,
            AccessibleNoticeName(notice.Title, notice.Message));
        return bar;
    }

    private sealed record SecureBootNoticeItem(string Title, string Message, InfoBarSeverity Severity);

    private static Grid Metric(string name, string value)
    {
        var panel = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutMetricSpacing) };
        TextBlock caption = Label(name);
        caption.Opacity = UiResources.Get<double>(UiResourceKeys.LayoutMetricCaptionOpacity);
        panel.Children.Add(caption);
        panel.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = UiResources.Get<double>(UiResourceKeys.LayoutMetricValueFontSize),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            IsTextSelectionEnabled = true
        });
        var host = new Grid();
        host.Children.Add(panel);
        return host;
    }

    private void ShowSecureBootDetails(SecureBootReport report, bool managedLayoutAvailable)
    {
        SecureBootIssueHost.Children.Clear();
        AddSecureBootNotices(
            SecureBootIssueHost,
            report,
            includeMissingCertificates: true,
            includeUpdateBlocked: true);

        StackPanel card = Card(SecureBootResults, text["SecureBootStatus"]);
        card.Children.Add(Label(text["CertScope"]));

        bool maintenanceRequired = report.Missing2023.Count > 0 ||
            report.HasRemovableLegacyCertificates || report.HasDangerousCertificate;
        bool mutationBlocked = !SecureBootMutationPolicy.CanModify(report);
        if (managedLayoutAvailable && maintenanceRequired && !mutationBlocked)
        {
            var repairButton = new Button
            {
                Content = IconText(UiGlyphs.UpdateCertificate, text["CertUpdate"]),
                HorizontalAlignment = HorizontalAlignment.Left,
                Style = UiResources.Get<Style>(UiResourceKeys.PrimaryActionButtonStyle)
            };
            ToolTipService.SetToolTip(repairButton, text["CertUpdateHint"]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(repairButton, text["CertUpdate"]);
            repairButton.Click += RepairSecureBoot;
            card.Children.Add(repairButton);
        }

        if (platformKeyPrivateKey is not null)
        {
            var saveKeyButton = new Button
            {
                Content = IconText(UiGlyphs.SaveKey, text["SecureBootSavePrivateKey"]),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            ToolTipService.SetToolTip(saveKeyButton, text["SecureBootPrivateKeyHint"]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(saveKeyButton, text["SecureBootSavePrivateKey"]);
            saveKeyButton.Click += SavePlatformKeyPrivateKey;
            card.Children.Add(saveKeyButton);
        }

        var list = new StackPanel { Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateListSpacing) };
        DateTime now = DateTime.UtcNow;
        foreach (FirmwareCertificate certificate in report.Certificates)
        {
            bool retainedCompatibility = report.IsRetainedCompatibility(certificate);
            string dateState = retainedCompatibility ? text["CertRetainedCompatibility"] :
                certificate.NotBeforeUtc > now ? text["CertNotYetValid"] :
                certificate.ExpiresUtc <= now ? text["CertExpired"] :
                certificate.ExpiresUtc <= now.AddMonths(SecureBootCertificatePolicy.ExpiryWarningMonths)
                    ? string.Format(text.Culture, text["CertExpiresSoonFormat"], SecureBootCertificatePolicy.ExpiryWarningMonths)
                    : text["CertValidDate"];
            string verification = CertificateVerificationText(certificate);
            string keyInfo = string.Format(text.Culture, text["CertKeyInfo"], certificate.PublicKeyAlgorithm,
                certificate.PublicKeyBits, certificate.SignatureAlgorithm);
            if (!certificate.StrongPublicKey)
            {
                keyInfo = string.Format(text.Culture, text["InlinePairFormat"], keyInfo, text["CertWeakKey"]);
            }
            keyInfo = certificate.SignatureAlgorithmStatus switch
            {
                CertificateSignatureAlgorithmStatus.Weak => string.Format(
                    text.Culture, text["InlinePairFormat"], keyInfo, text["CertWeakSignatureAlgorithm"]),
                CertificateSignatureAlgorithmStatus.Unsupported => string.Format(
                    text.Culture, text["InlinePairFormat"], keyInfo, text["CertUnsupportedSignatureAlgorithm"]),
                _ => keyInfo
            };

            list.Children.Add(CertificateItem(certificate, dateState, verification, keyInfo, now, retainedCompatibility));
        }

        if (report.InvalidCertificateCount > 0)
        {
            TextBlock invalidCount = Label(string.Format(
                text.Culture,
                text["CertInvalidCount"],
                report.InvalidCertificateCount));
            invalidCount.Style = UiResources.Get<Style>(UiResourceKeys.CertificateErrorTextStyle);
            list.Children.Add(invalidCount);
        }

        card.Children.Add(new Expander
        {
            Header = Label(string.Format(text.Culture, text["CountTitleFormat"],
                text["CertDetails"], report.Certificates.Count)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = list
        });
    }

    private FrameworkElement CertificateItem(
        FirmwareCertificate certificate,
        string dateState,
        string verification,
        string keyInfo,
        DateTime now,
        bool retainedCompatibility)
    {
        var content = new StackPanel
        {
            Spacing = UiResources.Get<double>(UiResourceKeys.LayoutCertificateItemSpacing)
        };
        content.Children.Add(new TextBlock
        {
            Text = certificate.Name,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        string details = string.Format(
            text.Culture,
            text["CertificateDetailsFormat"],
            dateState,
            certificate.ExpiresUtc,
            verification,
            keyInfo,
            certificate.Sha256,
            certificate.Location);
        foreach (string line in details.Split('\n'))
        {
            content.Children.Add(Label(line));
        }

        string style = CertificateSeverity(certificate, now, retainedCompatibility) switch
        {
            InfoBarSeverity.Error => UiResourceKeys.CertificateErrorBorderStyle,
            InfoBarSeverity.Warning => UiResourceKeys.CertificateWarningBorderStyle,
            _ => UiResourceKeys.CertificateBorderStyle
        };
        return new Border
        {
            Child = content,
            Style = UiResources.Get<Style>(style)
        };
    }

    private static InfoBarSeverity? CertificateSeverity(
        FirmwareCertificate certificate,
        DateTime now,
        bool retainedCompatibility)
    {
        if (certificate.SignatureStatus == CertificateSignatureStatus.Invalid)
        {
            return InfoBarSeverity.Error;
        }
        if (certificate.Dangerous || !certificate.StrongPublicKey ||
            certificate.SignatureAlgorithmStatus != CertificateSignatureAlgorithmStatus.Strong)
        {
            return InfoBarSeverity.Warning;
        }
        // Retained Microsoft 2011 db CAs are expired by design but remain valid trust anchors;
        // do not mark them as a warning after Secure Boot repair.
        if (!retainedCompatibility &&
            (certificate.NotBeforeUtc > now || certificate.ExpiresUtc <= now ||
             certificate.ExpiresUtc <= now.AddMonths(SecureBootCertificatePolicy.ExpiryWarningMonths)))
        {
            return InfoBarSeverity.Warning;
        }
        return null;
    }

    private string CertificateVerificationText(FirmwareCertificate certificate)
    {
        if (certificate.OfficialMicrosoft)
        {
            return text["CertReferenceVerified"];
        }

        return certificate.SignatureStatus switch
        {
            CertificateSignatureStatus.Verified => text["CertSelfSignatureVerified"],
            CertificateSignatureStatus.Invalid => text["CertSignatureInvalid"],
            CertificateSignatureStatus.UnsupportedAlgorithm => text["CertSignatureUnsupported"],
            _ => text["CertIssuerUnavailable"]
        };
    }

    private async Task VerifyCertificateDetailsThemeAsync(string smokeDirectory)
    {
        if (SecureBootPage.Visibility != Visibility.Visible || activeImage is not BiosImage image)
        {
            throw new IOException("The Secure Boot page must be active for the certificate smoke check.");
        }

        Expander expander = SecureBootResults.Children.OfType<Border>()
            .Select(item => item.Child).OfType<StackPanel>()
            .SelectMany(item => item.Children.OfType<Expander>()).Single();
        var list = (StackPanel)expander.Content;
        Border[] cards = list.Children.OfType<Border>().ToArray();
        SecureBootReport secureBootReport = image.ManagedSecureBoot ?? image.SecureBoot;
        IReadOnlyList<FirmwareCertificate> certificates = secureBootReport.Certificates;
        if (cards.Length != certificates.Count)
        {
            throw new IOException("The certificate list does not match the Secure Boot report.");
        }

        // Reuse the driver's standard theme tokens as independent brush references in the same visual tree.
        var probes = new Grid { Height = 0, Opacity = 0, IsHitTestVisible = false };
        Border neutral = ThemeProbe(UiResourceKeys.UefiDriverBorderStyle);
        Border warning = ThemeProbe(UiResourceKeys.UefiDriverWarningBorderStyle);
        Border error = ThemeProbe(UiResourceKeys.UefiDriverErrorBorderStyle);
        Border ThemeProbe(string style)
        {
            var probe = new Border { Style = UiResources.Get<Style>(style) };
            probes.Children.Add(probe);
            return probe;
        }

        ElementTheme previousTheme = Root.RequestedTheme;
        bool wasExpanded = expander.IsExpanded;
        double previousOffset = ContentScroller.VerticalOffset;
        DateTime now = DateTime.UtcNow;
        TextBlock? copyTarget = null;
        try
        {
            expander.IsExpanded = true;
            list.Children.Add(probes);
            foreach (ElementTheme theme in new[] { ElementTheme.Dark, ElementTheme.Light })
            {
                Root.RequestedTheme = theme;
                await Task.Delay(UiDesign.ThemeChangeSettleMilliseconds);
                Root.UpdateLayout();
                if (expander.ActualTheme != theme)
                {
                    throw new IOException($"Certificate details did not switch to {theme}.");
                }

                for (int index = 0; index < cards.Length; index++)
                {
                    Border card = cards[index];
                    FirmwareCertificate certificate = certificates[index];
                    Border reference = CertificateSeverity(certificate, now,
                        secureBootReport.IsRetainedCompatibility(certificate)) switch
                    {
                        InfoBarSeverity.Error => error,
                        InfoBarSeverity.Warning => warning,
                        _ => neutral
                    };
                    if (!SameBrushColor(card.Background, neutral.Background) ||
                        !SameBrushColor(card.BorderBrush, reference.BorderBrush))
                    {
                        throw new IOException($"Certificate background or severity border is incorrect in {theme}.");
                    }

                    TextBlock[] rows = ((StackPanel)card.Child).Children.OfType<TextBlock>().ToArray();
                    if (rows.Length < 6 ||
                        rows.Any(row => !row.IsTextSelectionEnabled || row.TextWrapping != TextWrapping.Wrap) ||
                        !rows.Any(row => row.Text.Contains(certificate.Sha256, StringComparison.Ordinal)))
                    {
                        throw new IOException("Certificate rows are not separately selectable or the hash is missing.");
                    }
                    copyTarget ??= rows[1];
                }
                if (copyTarget is not null)
                {
                    copyTarget.StartBringIntoView();
                    await Task.Delay(UiDesign.AdaptiveLayoutSettleMilliseconds);
                    await VerifyCopyMenuAsync(copyTarget, smokeDirectory);
                }
            }

            list.Children.Remove(probes);
            Root.UpdateLayout();
            double top = expander.TransformToVisual(ContentPanel).TransformPoint(new Windows.Foundation.Point()).Y;
            ContentScroller.ChangeView(null, Math.Clamp(top, 0d, ContentScroller.ScrollableHeight), null, true);
            string screenshot = Path.Combine(smokeDirectory, "certificates-light.png");
            File.WriteAllBytes(screenshot, []);
            await UiSmoke.CaptureAsync(Root, screenshot);
        }
        finally
        {
            list.Children.Remove(probes);
            Root.RequestedTheme = previousTheme;
            expander.IsExpanded = wasExpanded;
            Root.UpdateLayout();
            ContentScroller.ChangeView(null, previousOffset, null, true);
        }

        static bool SameBrushColor(Brush actual, Brush expected) =>
            actual is SolidColorBrush actualColor && expected is SolidColorBrush expectedColor &&
            actualColor.Color.Equals(expectedColor.Color) && actualColor.Opacity == expectedColor.Opacity;
    }


    private async void RepairSecureBoot(object sender, RoutedEventArgs args)
    {
        try
        {
            if (operation is not null || activeImage is null)
            {
                return;
            }
            string target = temporary.NewBiosPath(TemporaryBiosArtifact.SecureBootRepair);
            BiosImage sourceImage = activeImage;
            await RunOperation(async token =>
            {
                BiosImage updatedImage = await Task.Run(async () =>
                {
                    platformKeyPrivateKey = await SecureBootImageUpdater.UpdateFileAsync(sourceImage, target, token)
                        .ConfigureAwait(false);
                    return await BiosImageLoader.LoadValidatedAsync(target, token)
                        .ConfigureAwait(false);
                }, token);
                ShowImage(updatedImage, ImageSourceKind.UpdatedImage, WorkspacePage.SecureBoot);
                SetNotice(
                    SecureBootNoticeBar,
                    text["CertUpdated"],
                    text["CertUpdateCompleted"],
                    InfoBarSeverity.Success);
            }, UiOperationKind.UpdatingCertificates);
        }
        catch (Exception error)
        {
            ShowOperationError(UiOperationKind.UpdatingCertificates, error);
        }
    }


    private async void SavePlatformKeyPrivateKey(object sender, RoutedEventArgs args)
    {
        if (platformKeyPrivateKey is null)
        {
            return;
        }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            string? destination = SystemFileSaveDialog.PickFile(
                hwnd, "platform-key.pem", text["SecureBootPrivateKeyFilter"], ".pem");
            if (destination is null)
            {
                return;
            }
            await File.WriteAllTextAsync(destination, PemEncoding.Write("PRIVATE KEY", platformKeyPrivateKey));
            SetNotice(SecureBootNoticeBar, text["SecureBootPrivateKeySaved"],
                text["SecureBootPrivateKeySavedMessage"], InfoBarSeverity.Success);
        }
        catch (Exception error)
        {
            SetNotice(SecureBootNoticeBar, text["Error"], LocalizedErrorMessage(error), InfoBarSeverity.Error);
        }
    }


    private void AnimateResults()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            return;
        }
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(UiDesign.ResultFadeDurationMilliseconds))
        };
        Storyboard.SetTarget(fade, Results);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }
}
