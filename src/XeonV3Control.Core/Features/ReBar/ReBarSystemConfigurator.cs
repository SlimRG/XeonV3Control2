namespace XeonV3Control.Core;

public sealed record ReBarVariableWrite(string Name, string Guid, byte[] Data, uint Attributes);

public sealed record ReBarRuntimeState(bool Present, bool Enabled, int? ReBarState, string? RawSummary);

public sealed record ReBarSystemReport(
    ReBarModule? Module,
    string? Project,
    string? Version,
    bool LiveDump,
    bool CanConfigure,
    string? Reason,
    ReBarRuntimeState State)
{
    public bool IsAvailable => Module is not null;
}

/// <summary>In-system activation of a ReBAR library that is already present in a live firmware dump.</summary>
public static class ReBarSystemConfigurator
{
    public const string ReBarStateVariable = "ReBarState";
    public const string ReBarStateGuid = "a3c5b77a-c88f-4a93-bf1c-4a92a32c65ce";
    public const string NvStrapsVariable = "NvStrapsReBar";
    public const string NvStrapsGuid = "e3ee4a27-e2a2-4435-bba3-184ccad935a8";
    public const uint VariableAttributes = 0x7;

    public static IReadOnlyList<int> ReBarStateValues { get; } = [0, 8, 9, 10, 11, 12, 13, 14, 15, 32];

    public static ReBarSystemReport Inspect(BiosImage image, bool liveDump,
        Func<string, string, byte[]?> readVariable)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(readVariable);

        ReBarReport report = ReBarImageUpdater.Inspect(image);
        ReBarInstallation? installed = report.Modules.Count == 1 ? report.Modules[0] : null;
        ReBarModule? module = installed?.Package?.Module;
        string? project = installed?.Package?.Project;
        string? version = installed?.Version;

        string? reason = null;
        if (!liveDump)
            reason = "ReBarSystemNeedsDump";
        else if (report.BlockReason is not null)
            reason = report.BlockReason;
        else if (installed is null)
            reason = "ReBarSystemNotFound";
        else if (installed.Package is null || installed.Version is null)
            reason = "ReBarUnknown";

        ReBarRuntimeState state = (liveDump, module) switch
        {
            (true, ReBarModule.ReBarUefi) => ReadReBarUefiState(readVariable),
            (true, ReBarModule.NvStrapsReBar) => ReadNvStrapsState(readVariable),
            _ => new ReBarRuntimeState(false, false, null, null)
        };

        return new(module, project, version, liveDump, reason is null, reason, state);
    }

    public static byte[] BuildWritePayload(ReBarModule module, int stateValue)
    {
        if (module == ReBarModule.NvStrapsReBar)
            return BuildNvStrapsPayload(stateValue != 0);
        if (module != ReBarModule.ReBarUefi)
            throw new InvalidDataException("ReBarSystemUnsupportedModule");
        if (!ReBarStateValues.Contains(stateValue))
            throw new ArgumentOutOfRangeException(nameof(stateValue));
        return [(byte)stateValue];
    }

    /// <summary>
    /// Minimal NvStrapsConfig (header + three zero counts = 14 bytes):
    /// nPciBarSize u8, nOptionFlags u16, nSetupVarCRC u64, then selector counts.
    /// Enabling writes the vendor "E" (globalEnable=2, Turing BAR 2 GiB) plus the
    /// recommended "P" PCI selector 64 (configure PCI BAR for selected GPUs only).
    /// Disabling writes an all-zero configuration; the driver then stays unconfigured.
    /// </summary>
    public static byte[] BuildNvStrapsPayload(bool enabled)
    {
        byte[] data = new byte[14];
        if (enabled)
        {
            data[0] = 64; // TARGET_PCI_BAR_SIZE_GPU_ONLY
            data[1] = 2;  // nOptionFlags low bits: globalEnable = 2 (enable auto for Turing)
        }
        return data;
    }

    public static ReBarVariableWrite BuildWrite(ReBarModule module, int stateValue)
    {
        if (module == ReBarModule.NvStrapsReBar)
        {
            return new ReBarVariableWrite(NvStrapsVariable, "{" + NvStrapsGuid.ToUpperInvariant() + "}",
                BuildNvStrapsPayload(stateValue != 0), VariableAttributes);
        }
        if (module == ReBarModule.ReBarUefi)
        {
            return new ReBarVariableWrite(ReBarStateVariable, "{" + ReBarStateGuid.ToUpperInvariant() + "}",
                BuildWritePayload(module, stateValue), VariableAttributes);
        }
        throw new InvalidDataException("ReBarSystemUnsupportedModule");
    }

    public static string ReBarStateDescription(int state) => state switch
    {
        0 => "Disabled",
        8 => "256 MiB",
        9 => "512 MiB",
        10 => "1 GiB",
        11 => "2 GiB",
        12 => "4 GiB",
        13 => "8 GiB",
        14 => "16 GiB",
        15 => "32 GiB",
        32 => "Maximum (unlimited)",
        _ => state.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    private static ReBarRuntimeState ReadReBarUefiState(Func<string, string, byte[]?> readVariable)
    {
        byte[]? bytes = readVariable(ReBarStateVariable, "{" + ReBarStateGuid.ToUpperInvariant() + "}");
        if (bytes is null)
            return new(false, false, 0, null);
        if (bytes.Length != 1)
            return new(true, false, null, null);
        int value = bytes[0];
        return new(true, value != 0, value, ReBarStateDescription(value));
    }

    private static ReBarRuntimeState ReadNvStrapsState(Func<string, string, byte[]?> readVariable)
    {
        byte[]? bytes = readVariable(NvStrapsVariable, "{" + NvStrapsGuid.ToUpperInvariant() + "}");
        if (bytes is null)
            return new(false, false, null, null);
        // NvStrapsConfig header: nPciBarSize(u8), nOptionFlags(u16), nSetupVarCRC(u64).
        if (bytes.Length < 11)
            return new(true, false, null, null);
        int pciBar = bytes[0];
        int flags = bytes[1] | (bytes[2] << 8);
        bool gpuConfigured = (flags & 0x3) != 0;
        bool enabled = pciBar != 0 || gpuConfigured;
        return new(true, enabled, pciBar == 0 ? null : pciBar,
            $"pci={pciBar}; flags=0x{flags:X4}");
    }
}
