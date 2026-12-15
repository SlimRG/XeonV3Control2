namespace XeonV3Control.Core;

/// <summary>
/// Decodes Intel digital thermal sensor MSRs. A core or package temperature is
/// TjMax (from IA32_TEMPERATURE_TARGET) minus the digital readout, and the
/// readout is only meaningful while bit 31 reports a valid reading.
/// </summary>
public static class CpuThermal
{
    public const uint ThermStatus = 0x19C;
    public const uint TemperatureTarget = 0x1A2;
    public const uint PackageThermStatus = 0x1B1;

    private const ulong Valid = 1UL << 31;
    private const int ReadoutShift = 16;
    private const int TargetShift = 16;

    public static int TjMax(ulong temperatureTarget) => (int)((temperatureTarget >> TargetShift) & 0xFF);

    public static int Readout(ulong thermStatus) => (int)((thermStatus >> ReadoutShift) & 0x7F);

    /// <summary>Temperature in degrees Celsius, or null when the MSR carries no valid reading.</summary>
    public static int? Temperature(ulong thermStatus, ulong temperatureTarget)
    {
        int tjMax = TjMax(temperatureTarget);
        if ((thermStatus & Valid) == 0 || tjMax == 0) return null;
        return tjMax - Readout(thermStatus);
    }
}
