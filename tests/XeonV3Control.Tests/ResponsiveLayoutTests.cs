using XeonV3Control.App;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class ResponsiveLayoutTests
{
    private const double MaxContentWidth = 1280;
    private const double MediumBreakpoint = 641;
    private const double TwoColumnActionsBreakpoint = 1120;

    [TestMethod]
    [DataRow(600, 600, true, false)]
    [DataRow(900, 900, false, false)]
    [DataRow(1075, 1075, false, false)]
    [DataRow(1120, 1120, false, true)]
    [DataRow(1440, 1280, false, true)]
    [DataRow(2400, 1280, false, true)]
    public void LayoutUsesAvailableContentWidth(
        double viewportWidth,
        double expectedContentWidth,
        bool expectedNarrowPadding,
        bool expectedTwoColumns)
    {
        ResponsiveLayoutState result = ResponsiveLayout.Calculate(
            viewportWidth,
            MaxContentWidth,
            MediumBreakpoint,
            TwoColumnActionsBreakpoint);

        Assert.AreEqual(expectedContentWidth, result.ContentWidth);
        Assert.AreEqual(expectedNarrowPadding, result.UseNarrowPadding);
        Assert.AreEqual(expectedTwoColumns, result.UseTwoColumnActions);
    }

    [TestMethod]
    [DataRow(1600, 1.5, false)]
    [DataRow(1920, 1.5, false)]
    [DataRow(1920, 1.0, true)]
    [DataRow(2039, 1.5, false)]
    [DataRow(2040, 1.5, true)]
    public void ActionCardsFitAfterDisplayScalingAndExpandedNavigation(
        int workAreaWidthPixels, double scale, bool expectedTwoColumns)
    {
        const double defaultWindowWidth = 1440;
        const double expandedNavigationWidth = 240;
        double windowWidth = Math.Min(defaultWindowWidth, workAreaWidthPixels / scale);
        double viewportWidth = windowWidth - expandedNavigationWidth;

        ResponsiveLayoutState result = ResponsiveLayout.Calculate(
            viewportWidth, MaxContentWidth, MediumBreakpoint, TwoColumnActionsBreakpoint);

        Assert.AreEqual(expectedTwoColumns, result.UseTwoColumnActions);
    }

    [TestMethod]
    [DataRow(600, true, false)]
    [DataRow(1280, false, true)]
    [DataRow(1600, false, true)]
    [DataRow(2400, false, true)]
    public void FullViewportLayoutRetainsPaddingBreakpointsWithoutTheContentCap(
        double viewportWidth, bool expectedNarrowPadding, bool expectedTwoColumns)
    {
        ResponsiveLayoutState result = ResponsiveLayout.Calculate(
            viewportWidth, MaxContentWidth, MediumBreakpoint, TwoColumnActionsBreakpoint, useFullViewport: true);

        Assert.AreEqual(viewportWidth, result.ContentWidth);
        Assert.AreEqual(expectedNarrowPadding, result.UseNarrowPadding);
        Assert.AreEqual(expectedTwoColumns, result.UseTwoColumnActions);
    }

    [TestMethod]
    public void InvalidViewportIsRejected()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ResponsiveLayout.Calculate(
            0,
            MaxContentWidth,
            MediumBreakpoint,
            TwoColumnActionsBreakpoint));
    }

    [TestMethod]
    [DataRow(300, 1)]
    [DataRow(671, 1)]
    [DataRow(672, 2)]
    [DataRow(1015, 2)]
    [DataRow(1016, 3)]
    [DataRow(2300, 3)]
    public void CardsWrapAtTheirMinimumWidthIncludingGaps(double actualWidth, int expectedColumns)
    {
        Assert.AreEqual(expectedColumns, ResponsiveLayout.CardColumns(actualWidth, 328, 16, 3));
    }
}
