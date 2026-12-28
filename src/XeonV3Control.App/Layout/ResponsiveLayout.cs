namespace XeonV3Control.App;

internal readonly record struct ResponsiveLayoutState(
    double ContentWidth,
    bool UseNarrowPadding,
    bool UseTwoColumnActions);

internal static class ResponsiveLayout
{
    internal static ResponsiveLayoutState Calculate(
        double viewportWidth,
        double maxContentWidth,
        double mediumBreakpoint,
        double twoColumnActionsBreakpoint,
        bool useFullViewport = false)
    {
        ValidatePositiveFinite(viewportWidth, nameof(viewportWidth));
        ValidatePositiveFinite(maxContentWidth, nameof(maxContentWidth));
        ValidateNonNegativeFinite(mediumBreakpoint, nameof(mediumBreakpoint));
        ValidatePositiveFinite(twoColumnActionsBreakpoint, nameof(twoColumnActionsBreakpoint));

        if (twoColumnActionsBreakpoint < mediumBreakpoint)
        {
            throw new ArgumentOutOfRangeException(
                nameof(twoColumnActionsBreakpoint),
                twoColumnActionsBreakpoint,
                "The two-column breakpoint cannot be smaller than the medium breakpoint.");
        }

        double contentWidth = useFullViewport ? viewportWidth : Math.Min(viewportWidth, maxContentWidth);
        return new ResponsiveLayoutState(
            contentWidth,
            contentWidth < mediumBreakpoint,
            contentWidth >= twoColumnActionsBreakpoint);
    }

    internal static int CardColumns(double width, double minimumCardWidth, double spacing, int maximumColumns)
    {
        ValidateNonNegativeFinite(width, nameof(width));
        ValidatePositiveFinite(minimumCardWidth, nameof(minimumCardWidth));
        ValidateNonNegativeFinite(spacing, nameof(spacing));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumColumns, 1);

        double fittingColumns = Math.Floor((width + spacing) / (minimumCardWidth + spacing));
        return (int)Math.Clamp(fittingColumns, 1, maximumColumns);
    }

    private static void ValidatePositiveFinite(double value, string parameterName)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "Value must be finite and greater than zero.");
        }
    }

    private static void ValidateNonNegativeFinite(double value, string parameterName)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "Value must be finite and non-negative.");
        }
    }
}
