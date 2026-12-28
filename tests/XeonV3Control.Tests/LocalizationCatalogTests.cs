using System.Globalization;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class LocalizationCatalogTests
{
    [TestMethod]
    public void ResolveLanguageFallsBackForUnsupportedOrUnknownCultures()
    {
        Assert.AreEqual(LocalizationCatalog.DefaultCulture, new LocalizationCatalog("de-DE").Language);
        Assert.AreEqual("ru-RU", new LocalizationCatalog("ru-UA").Language);
        Assert.AreEqual("uk-UA", new LocalizationCatalog("uk-RU").Language);
        Assert.AreEqual("zh-CN", new LocalizationCatalog("zh-Hant").Language);
        Assert.AreEqual(LocalizationCatalog.DefaultCulture, new LocalizationCatalog("xx-XX").Language);
    }

    [TestMethod]
    [DataRow("en-US", "System BIOS", "Model", "Copied")]
    [DataRow("ru-RU", "Системный BIOS", "Модель", "Скопировано")]
    [DataRow("uk-UA", "Системний BIOS", "Модель", "Скопійовано")]
    [DataRow("zh-CN", "系统 BIOS", "型号", "已复制")]
    public void AnalysisAndIdentityTerminologyUsesAgreedUserFacingCopy(
        string culture, string sourceSystemName, string boardModel, string copied)
    {
        var catalog = new LocalizationCatalog(culture);
        Assert.AreEqual("Secure Boot", catalog["SecureBootSummary"], culture);
        Assert.AreEqual(sourceSystemName, catalog["SourceSystemName"], culture);
        Assert.AreEqual(boardModel, catalog["BoardModel"], culture);
        Assert.AreNotEqual(catalog["Name"], catalog["BoardModel"], culture);
        Assert.AreEqual(copied, catalog["Sha256Copied"], culture);
        StringAssert.Contains(catalog["IdentityImageScope"], "BIOS", culture);
    }

    [TestMethod]
    [DataRow("en-US", "April 7, 2025")]
    [DataRow("ru-RU", "7 апреля 2025 г.")]
    [DataRow("uk-UA", "7 квітня 2025 р.")]
    [DataRow("zh-CN", "2025年4月7日")]
    public void BiosReleaseDateUsesAnUnambiguousDateWithoutWeekday(string culture, string expected)
    {
        var catalog = new LocalizationCatalog(culture);
        Assert.IsTrue(FirmwareImageIdentity.TryParseBiosReleaseDate("04/07/2025", out DateOnly date));
        Assert.AreEqual(expected, date.ToString(catalog["BiosReleaseDateFormat"], catalog.Culture));
    }

    [TestMethod]
    public void LocalizationCatalogResolvesEveryNetCultureWithoutMissingKeys()
    {
        var baseline = new LocalizationCatalog(LocalizationCatalog.DefaultCulture);
        var cultures = CultureInfo.GetCultures(CultureTypes.AllCultures)
            .Select(culture => culture.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.IsTrue(cultures.Length > 800);
        foreach (string culture in cultures)
        {
            var catalog = new LocalizationCatalog(culture);
            Assert.IsTrue(LocalizationCatalog.SupportedCultures.Contains(catalog.Language),
                $"Unsupported resolved language for {culture}: {catalog.Language}");
            CollectionAssert.AreEquivalent(baseline.Keys.ToArray(), catalog.Keys.ToArray(),
                $"Key parity failed for {culture}.");
            foreach (string key in baseline.Keys)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(catalog[key]),
                    $"Missing localized text for {culture}:{key}.");
            }
        }
    }

    [TestMethod]
    public void CatalogTerminologyIsConsistentAcrossLanguages()
    {
        // Terminology policy (confirmed by a full scan of every catalog key):
        // general terms are translated (region -> регион/регіон/区域, socket -> сокет/插槽,
        // package -> пакет/包), while technical compound nouns keep the English head noun
        // ("BIOS region", "SPI region", "Engine region", "FREG2 region"). This spot-check
        // pins the policy so the UI and the future offline reports (§9) cannot drift apart.
        Dictionary<string, LocalizationCatalog> catalogs = new(StringComparer.Ordinal)
        {
            ["ru-RU"] = new LocalizationCatalog("ru-RU"),
            ["uk-UA"] = new LocalizationCatalog("uk-UA"),
            ["zh-CN"] = new LocalizationCatalog("zh-CN"),
        };

        (string Key, string Lang, string[] Terms)[] expectations =
        [
            // region (general) is translated
            ("Regions", "ru-RU", ["регион"]),
            ("Regions", "uk-UA", ["регіон"]),
            ("Regions", "zh-CN", ["区域"]),
            ("IntelMeRegion", "ru-RU", ["регион"]),
            ("IntelMeRegion", "uk-UA", ["регіон"]),
            ("IntelMeRegion", "zh-CN", ["区域"]),
            // region (technical compound) keeps the English head noun
            ("FlashImage", "ru-RU", ["BIOS region"]),
            ("FlashImage", "uk-UA", ["BIOS region"]),
            ("FlashImage", "zh-CN", ["区域"]),
            // socket
            ("RamChannelGroupFormat", "ru-RU", ["сокет"]),
            ("RamChannelGroupFormat", "uk-UA", ["сокет"]),
            ("RamChannelGroupFormat", "zh-CN", ["插槽"]),
            // package
            ("PackageEntry", "ru-RU", ["пакет"]),
            ("PackageEntry", "uk-UA", ["пакет"]),
            ("PackageEntry", "zh-CN", ["包"]),
        ];

        foreach ((string key, string lang, string[] terms) in expectations)
        {
            string value = catalogs[lang][key];
            Assert.IsTrue(
                terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase)),
                $"Terminology drift for {lang}:{key} = \"{value}\".");
        }
    }

    [TestMethod]
    public void CsmDisableWarningRequiresSwitchingDevicesFromLegacyToUefi()
    {
        foreach (string culture in LocalizationCatalog.SupportedCultures)
        {
            var catalog = new LocalizationCatalog(culture);
            string warning = catalog["TurboCsmDisableWarning"];
            StringAssert.Contains(warning, "Legacy", culture);
            StringAssert.Contains(warning, "UEFI", culture);
            StringAssert.Contains(warning, "Disabled", culture);
        }
    }

    [TestMethod]
    public void ShippedCatalogsAreLeftToRightAndRtlMechanismFollowsCulture()
    {
        foreach (string culture in LocalizationCatalog.SupportedCultures)
        {
            var catalog = new LocalizationCatalog(culture);
            Assert.IsFalse(catalog.IsRightToLeft, $"{culture} should be left-to-right.");
        }

        // The property mirrors CultureInfo.TextInfo.IsRightToLeft, so the "all Windows
        // languages" migration gets mirroring for free once an RTL catalog is added.
        Assert.IsTrue(new CultureInfo("ar-SA", false).TextInfo.IsRightToLeft);
        Assert.IsTrue(new CultureInfo("he-IL", false).TextInfo.IsRightToLeft);
        Assert.IsTrue(new CultureInfo("fa-IR", false).TextInfo.IsRightToLeft);
        Assert.IsTrue(new CultureInfo("ur-PK", false).TextInfo.IsRightToLeft);
    }
}
