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
}
