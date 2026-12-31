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

        ReBarRuntimeState state = module switch
        {
            ReBarModule.ReBarUefi => ReadReBarUefiState(readVariable),
            ReBarModule.NvStrapsReBar => ReadNvStrapsState(readVariable),
            _ => new ReBarRuntimeState(false, false, null, null)
        };

        if (reason is null && module == ReBarModule.NvStrapsReBar)
            reason = "ReBarSystemNvStrapsReadOnly";

        return new(module, project, version, liveDump, reason is null, reason, state);
    }

    public static byte[] BuildWritePayload(ReBarModule module, int stateValue)
    {
        if (module != ReBarModule.ReBarUefi)
            throw new InvalidDataException("ReBarSystemNvStrapsReadOnly");
        if (!ReBarStateValues.Contains(stateValue))
            throw new ArgumentOutOfRangeException(nameof(stateValue));
        return [(byte)stateValue];
    }

    public static ReBarVariableWrite BuildWrite(ReBarModule module, int stateValue) =>
        module == ReBarModule.ReBarUefi
            ? new ReBarVariableWrite(ReBarStateVariable, "{" + ReBarStateGuid.ToUpperInvariant() + "}",
                BuildWritePayload(module, stateValue), VariableAttributes)
            : throw new InvalidDataException("ReBarSystemNvStrapsReadOnly");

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
