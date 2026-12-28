namespace XeonV3Control.App.Hardware;

/// <summary>
/// Board monitor source: the SuperIO board sensor and the fan tachometers.
/// Every value can be null ("unavailable") and the UI shows that state.
/// </summary>
internal interface IMonitorSource
{
    int? BoardTemperatureCelsius { get; }
    int? FanRpm(int channel);
}

/// <summary>No Windows port I/O path is available, so nothing can be read.</summary>
internal sealed class UnavailableMonitorSource : IMonitorSource
{
    public int? BoardTemperatureCelsius => null;
    public int? FanRpm(int channel) => null;
}

/// <summary>
/// Boot-time snapshot published by the SmartFan DXE driver in the
/// XV3FanSensors UEFI variable (NCT5532D reads need port I/O, which the
/// Windows driver does not expose).
/// </summary>
internal sealed class FirmwareMonitorSource : IMonitorSource
{
    private const string VariableName = "XV3FanSensors";
    private const string VariableGuid = "{2F6A1D83-4C57-4E8B-A914-7E6235D8B190}";
    private const uint Magic = 0x53335856; // "XV3S"
    private const int PayloadLength = 20;
    private const int SystemOffset = 9, ValidOffset = 11, CpuRpmOffset = 12, SysRpmOffset = 14,
        CpuTachOffset = 16, SysTachOffset = 18;

    private readonly byte[]? payload;

    public FirmwareMonitorSource() => payload = Read();

    public int? BoardTemperatureCelsius => Field(SystemOffset);

    public int? FanRpm(int channel)
    {
        int? direct = channel switch { 0 => Word(CpuRpmOffset), 1 => Word(SysRpmOffset), _ => null };
        if (direct is > 0) return direct;
        int? tach = channel switch { 0 => Word(CpuTachOffset), 1 => Word(SysTachOffset), _ => null };
        // 0x1FFF means no tach pulses (no fan attached): never derive a fake RPM.
        return tach is > 0 and < 0x1FF8 ? 1350000 / tach : direct;
    }

    private int? Field(int offset) => payload is { } data ? (sbyte)data[offset] : null;

    private int? Word(int offset) => payload is { } data
        ? data[offset] | data[offset + 1] << 8
        : null;

    private static byte[]? Read()
    {
        byte[]? data = FirmwareVariableReader.Read(VariableName, VariableGuid, PayloadLength);
        return data is { Length: PayloadLength } && BitConverter.ToUInt32(data, 0) == Magic &&
            data[ValidOffset] != 0
            ? data
            : null;
    }
}
