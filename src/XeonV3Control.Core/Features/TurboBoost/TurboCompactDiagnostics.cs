using System.Globalization;
using System.Text;

namespace XeonV3Control.Core;

/// <summary>
/// Decodes the versioned compact boot diagnostics payload (XV3D2:) emitted by
/// TurboUnlock DXE and expands it into the readable report shown in the UI.
/// Old verbose reports remain valid and are passed through unchanged.
/// </summary>
public static class TurboCompactDiagnostics
{
    public const string Prefix = "XV3D2:";
    public const string InvalidLine = "Compact diagnostics: invalid or truncated payload";
    public const string InvalidCode = "invalid compact payload";
    private const byte FormatVersion = 2;
    private const int MaxBinaryLength = 768;
    private const int MaxPayloadLength = 1100;
    private const int MaxTokenLength = 63;

    private const int StageNotRun = 0;
    private const int StageUnsupportedCpu = 1;
    private const int StageMicrocodeLoaded = 2;
    private const int StageOcLocked = 3;
    private const int StageTurboUnavailable = 4;
    private const int StageRatioReadOnly = 5;
    private const int StageMailboxBusy = 6;
    private const int StageMailboxError = 7;
    private const int StageInvalidRatio = 8;
    private const int StageReady = 9;
    private const int StageDispatchFailed = 10;
    private const int StageStateChanged = 11;
    private const int StageReadbackFailed = 12;
    private const int StageUvReadFailed = 13;
    private const int StageUvModeUnsupported = 14;
    private const int StageUvWriteFailed = 15;
    private const int StageUvReadbackFailed = 16;
    private const int StageFivrWriteFailed = 17;
    private const int StageApplied = 18;
    private const int StageRestored = 19;
    private const int StageRestoreFailed = 20;

    private const int CommandOk = 0;
    private const int CommandBusyBefore = 1;
    private const int CommandBusyAfter = 2;
    private const int CommandRejected = 3;

    private const int SourceImage = 0;
    private const int SourceNvram = 1;
    private const int SourceInvalid = 2;
    private const int ModeImage = 0;
    private const int ModeOff = 1;
    private const int ModeAll = 2;
    private const int ModePerSocket = 3;
    private const int SetupCoreLimit = 120;
    private const int SetupCacheLimit = 150;
    private const int SetupSaLimit = 60;
    private const int SetupPowerLimit = 4095;
    private const int SetupIccLimit = 8191;

    private static readonly string[] ErrorTokens =
    [
        "MP Services unavailable", "invalid MP topology", "cannot read MP topology",
        "invalid BSP topology", "more than four CPU sockets", "more than 18 cores in a socket",
        "inconsistent MP topology", "disabled"
    ];

    private static readonly string[] S3Tokens =
    [
        "EndOfDxe not seen", "variable error", "event error", "CPU topology",
        "CPU data missing", "memory map", "CPU data range", "CPU count",
        "CPU table range", "APIC mismatch", "MSR row conflict", "MSR table full",
        "NVS page allocation", "socket setup", "incomplete", "multiple CPU tables",
        "configured", "skipped"
    ];

    private static readonly string[] TimingLabels = ["CL", "tRCD", "tRP", "tRAS", "tRFC", "tWR", "CMD", "REF"];
    private static readonly string[] StageNames =
    [
        "NotRun", "UnsupportedCpu", "MicrocodeLoaded", "OcLocked", "TurboUnavailable",
        "RatioReadOnly", "MailboxBusy", "MailboxError", "InvalidRatio", "Ready",
        "DispatchFailed", "StateChanged", "ReadbackFailed", "UvReadFailed",
        "UvModeUnsupported", "UvWriteFailed", "UvReadbackFailed", "FivrWriteFailed",
        "Applied", "Restored", "RestoreFailed"
    ];

    private sealed class Reader(byte[] data)
    {
        private int offset;
        public bool Failed { get; private set; }
        public bool Complete => !Failed && offset == data.Length;

        public bool TryU8(out byte value)
        {
            value = 0;
            if (Failed || offset >= data.Length) { Failed = true; return false; }
            value = data[offset++];
            return true;
        }

        public bool TryU16(out ushort value)
        {
            value = 0;
            if (!TryU8(out byte low) || !TryU8(out byte high)) return false;
            value = (ushort)(low | (high << 8));
            return true;
        }

        public bool TryU32(out uint value)
        {
            value = 0;
            for (int i = 0; i < 4; i++)
            {
                if (!TryU8(out byte next)) return false;
                value |= (uint)next << (i * 8);
            }
            return true;
        }

        public bool TryVar(int bits, out ulong value)
        {
            value = 0;
            int shift = 0;
            int maxBytes = bits == 32 ? 5 : 10;
            for (int i = 0; i < maxBytes; i++)
            {
                if (!TryU8(out byte next)) return false;
                if (shift >= 64 || (shift == 63 && (next & 0x7E) != 0)) { Failed = true; return false; }
                value |= (ulong)(next & 0x7F) << shift;
                shift += 7;
                if ((next & 0x80) == 0)
                {
                    if (bits == 32 && value > uint.MaxValue) { Failed = true; return false; }
                    return true;
                }
            }
            Failed = true;
            return false;
        }

        public bool TryVarU32(out uint value)
        {
            value = 0;
            if (!TryVar(32, out ulong raw)) return false;
            value = (uint)raw;
            return true;
        }

        public bool TryVarU64(out ulong value) => TryVar(64, out value);

        public bool TryI16(out short value)
        {
            value = 0;
            if (!TryU16(out ushort raw)) return false;
            value = unchecked((short)raw);
            return true;
        }

        public bool TryRapl(out ulong packed)
        {
            packed = 0;
            for (int i = 0; i < 5; i++)
            {
                if (!TryU8(out byte next)) return false;
                packed |= (ulong)next << (i * 8);
            }
            return true;
        }

        public bool TryToken(string[] table, out string? value)
        {
            value = null;
            if (!TryU8(out byte code)) return false;
            if (code >= 1 && code <= table.Length)
            {
                value = table[code - 1];
                return true;
            }
            if (code != 0xFF) { Failed = true; return false; }
            if (!TryU8(out byte length) || length > MaxTokenLength) { Failed = true; return false; }
            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                if (!TryU8(out byte next) || next < 0x20 || next > 0x7E) { Failed = true; return false; }
                bytes[i] = next;
            }
            value = Encoding.ASCII.GetString(bytes);
            return true;
        }
    }

    private sealed class SocketData
    {
        public byte Flags1, Flags2, Stage, Apply, Restore, FivrStage;
        public uint Package, Processor, UvPackageId, Signature, Microcode;
        public byte CoreCount, Ratio;
        public short UvRequestedCore, UvRequestedCache, UvRequestedSa;
        public short PreviousCoreTicks, PreviousCacheTicks, PreviousSaTicks;
        public byte UvFailure, UvFailureDomain, UvFailureCommand, UvCompletion;
        public byte FivrFailure, FivrFailureCommand, FivrCompletion, FivrDetail;
        public ushort UvVccin;
        public ulong Rapl, RaplPrevious, RaplTarget;
        public ulong Uncore, UncoreTarget, IccPrevious, IccTarget;
        public uint[] FivrPrevious = new uint[3];
        public byte C1ePrevious, C1eTarget;
        public ulong PmA01Previous, PmA01Target, PmEpbPrevious;

        public bool ChecksRead => (Flags1 & 1) != 0;
        public bool Locked => (Flags1 & 2) != 0;
        public bool UvBugFivr => (Flags1 & 4) != 0;
        public bool SvidAttempted => (Flags1 & 8) != 0;
        public bool SvidResetRequested => (Flags1 & 16) != 0;
        public bool UvSaChanged => (Flags1 & 32) != 0;
        public bool UvFivrChanged => (Flags1 & 64) != 0;
        public bool UvUncoreChanged => (Flags1 & 128) != 0;
        public bool Changed => (Flags2 & 1) != 0;
        public bool PowerChanged => (Flags2 & 2) != 0;
        public bool IccChanged => (Flags2 & 4) != 0;
        public bool C1eChanged => (Flags2 & 8) != 0;
        public bool PmA01Changed => (Flags2 & 16) != 0;
        public bool PmEpbChanged => (Flags2 & 32) != 0;
        public int UvChanged => Flags2 >> 6;
    }

    private sealed class ReportData
    {
        public byte Flags1, Flags2, DiagFlags, Count, VersionMajor, VersionMinor;
        public string? Error, S3;
        public uint SetupVccin, Pl1, Pl2, IccMax;
        public byte SetupFlags, Tau, Epb, Workload, Policy, Sa, RaplExponent;
        public bool MemoryPresent;
        public byte MemoryMask;
        public uint[] MemoryValues = new uint[8];
        public List<SocketData> Sockets = [];
        public bool Applied => (Flags1 & 1) != 0;
        public bool SocketMismatch => (Flags1 & 16) != 0;
        public bool Enabled => (Flags1 & 32) != 0;
        public int Source => (Flags1 >> 2) & 3;
        public int UndervoltMode => Flags1 >> 6;
        public bool ReportUv => (DiagFlags & 1) != 0;
        public bool S3Armed => (Flags2 & 2) != 0;
    }

    public static bool LooksCompact(string? report) =>
        report is not null && report.TrimStart().StartsWith("XV3D", StringComparison.Ordinal);

    public static bool HasPrefix(string? report) =>
        report is not null && report.TrimStart().StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryExpand(string? report, out string expanded)
    {
        expanded = string.Empty;
        if (report is null) return false;
        string trimmed = report.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        string payload = trimmed[Prefix.Length..];
        if (!TryDecodeBase64Url(payload, out byte[] binary)) return false;
        if (!TryParse(binary, out ReportData data) || !TryExpand(data, out expanded))
        {
            expanded = string.Empty;
            return false;
        }
        return true;
    }

    private static bool TryDecodeBase64Url(string payload, out byte[] binary)
    {
        binary = [];
        if (payload.Length == 0 || payload.Length % 4 == 1 || payload.Length > MaxPayloadLength) return false;
        int remainder = payload.Length % 4;
        int byteCount = payload.Length / 4 * 3 + remainder switch { 2 => 1, 3 => 2, _ => 0 };
        if (byteCount == 0 || byteCount > MaxBinaryLength) return false;
        byte[] output = new byte[byteCount];
        int written = 0;
        for (int i = 0; i < payload.Length; i += 4)
        {
            int count = Math.Min(4, payload.Length - i);
            int[] values = new int[4];
            for (int j = 0; j < count; j++)
            {
                int value = Base64Value(payload[i + j]);
                if (value < 0) return false;
                values[j] = value;
            }
            output[written++] = (byte)((values[0] << 2) | (values[1] >> 4));
            if (count >= 3)
            {
                output[written++] = (byte)(((values[1] & 15) << 4) | (values[2] >> 2));
            }
            else if ((values[1] & 15) != 0) return false;
            if (count == 4)
            {
                output[written++] = (byte)(((values[2] & 3) << 6) | values[3]);
            }
            else if (count == 3 && (values[2] & 3) != 0) return false;
        }
        if (written != byteCount) return false;
        binary = output;
        return true;
    }

    private static int Base64Value(char character)
    {
        if (character is >= 'A' and <= 'Z') return character - 'A';
        if (character is >= 'a' and <= 'z') return character - 'a' + 26;
        if (character is >= '0' and <= '9') return character - '0' + 52;
        if (character == '-') return 62;
        if (character == '_') return 63;
        return -1;
    }

    private static bool TryParse(byte[] binary, out ReportData data)
    {
        data = new ReportData();
        var reader = new Reader(binary);
        if (!reader.TryU8(out byte format) || format != FormatVersion) return false;
        if (!reader.TryU8(out data.Flags1) || !reader.TryU8(out data.Flags2) ||
            !reader.TryU8(out data.DiagFlags) || !reader.TryU8(out data.Count) ||
            !reader.TryU8(out data.VersionMajor) || !reader.TryU8(out data.VersionMinor)) return false;
        if (data.Source > SourceInvalid || data.Count > 4 || (data.Flags2 & ~7) != 0 ||
            (data.DiagFlags & ~1) != 0) return false;
        if ((data.Flags1 & 2) != 0)
        {
            if (!reader.TryToken(ErrorTokens, out data.Error) || data.Error is null) return false;
        }
        if ((data.Flags2 & 1) != 0)
        {
            if (!reader.TryToken(S3Tokens, out data.S3) || data.S3 is null) return false;
        }
        if (!reader.TryVarU32(out data.SetupVccin) || !reader.TryU8(out data.SetupFlags) ||
            !reader.TryU8(out data.Tau) || !reader.TryU8(out data.Epb) ||
            !reader.TryU8(out data.Workload) || !reader.TryU8(out data.Policy) ||
            !reader.TryU8(out data.Sa) || !reader.TryU16(out ushort pl1) ||
            !reader.TryU16(out ushort pl2) || !reader.TryU16(out ushort iccMax) ||
            !reader.TryU8(out data.RaplExponent)) return false;
        data.Pl1 = pl1;
        data.Pl2 = pl2;
        data.IccMax = iccMax;
        if ((data.SetupFlags & 0x80) != 0 || ((data.SetupFlags >> 3) & 3) > 2 ||
            data.Tau > 127 || data.Epb > 16 || data.Workload > 8 ||
            (data.Policy & 0xC0) != 0 || (data.Policy & 3) > 2 ||
            ((data.Policy >> 2) & 3) > 3 || ((data.Policy >> 4) & 3) > 2 ||
            data.Sa > SetupSaLimit || data.Pl1 > SetupPowerLimit || data.Pl2 > SetupPowerLimit ||
            data.IccMax > SetupIccLimit || data.RaplExponent > 15) return false;
        if ((data.Flags2 & 4) != 0)
        {
            if (!reader.TryU8(out data.MemoryMask) || data.MemoryMask == 0) return false;
            data.MemoryPresent = true;
            for (int i = 0; i < 8; i++)
            {
                if ((data.MemoryMask & (1 << i)) == 0) continue;
                if (!reader.TryVarU32(out data.MemoryValues[i]) || data.MemoryValues[i] == 0) return false;
            }
        }
        for (int i = 0; i < data.Count; i++)
        {
            var socket = new SocketData();
            if (!reader.TryU8(out socket.Flags1) || !reader.TryU8(out socket.Flags2) ||
                !reader.TryU8(out socket.Stage) || !reader.TryU8(out socket.Apply) ||
                !reader.TryU8(out socket.Restore) || !reader.TryU8(out socket.FivrStage) ||
                !reader.TryVarU32(out socket.Package) || !reader.TryVarU32(out socket.Processor) ||
                !reader.TryU8(out socket.CoreCount) || !reader.TryVarU32(out socket.UvPackageId) ||
                !reader.TryU32(out socket.Signature) || !reader.TryU32(out socket.Microcode) ||
                !reader.TryU8(out socket.Ratio) ||
                !reader.TryI16(out socket.UvRequestedCore) ||
                !reader.TryI16(out socket.UvRequestedCache) ||
                !reader.TryI16(out socket.UvRequestedSa) ||
                !reader.TryI16(out socket.PreviousCoreTicks) ||
                !reader.TryI16(out socket.PreviousCacheTicks) ||
                !reader.TryI16(out socket.PreviousSaTicks) ||
                !reader.TryU8(out socket.UvFailure) || !reader.TryU8(out socket.UvFailureDomain) ||
                !reader.TryU8(out socket.UvFailureCommand) || !reader.TryU8(out socket.UvCompletion) ||
                !reader.TryU8(out socket.FivrFailure) || !reader.TryU8(out socket.FivrFailureCommand) ||
                !reader.TryU8(out socket.FivrCompletion) || !reader.TryU8(out socket.FivrDetail) ||
                !reader.TryU16(out socket.UvVccin) || !reader.TryRapl(out socket.Rapl)) return false;
            if (socket.Stage > StageRestoreFailed || socket.Apply > StageRestoreFailed ||
                socket.Restore > StageRestoreFailed || socket.FivrStage > StageRestoreFailed ||
                socket.CoreCount > 18 || socket.UvFailure > CommandRejected ||
                socket.FivrFailure > CommandRejected || socket.UvFailureDomain > 3 ||
                (socket.UvVccin != 0 && (socket.UvVccin < 0x667 || socket.UvVccin > 0x867))) return false;
            socket.RaplPrevious = socket.Rapl;
            socket.RaplTarget = socket.Rapl;
            if ((socket.Flags2 & 2) != 0)
            {
                if (!reader.TryRapl(out socket.RaplPrevious) || !reader.TryRapl(out socket.RaplTarget)) return false;
            }
            if ((socket.Flags1 & 128) != 0)
            {
                if (!reader.TryVarU64(out socket.Uncore) || !reader.TryVarU64(out socket.UncoreTarget)) return false;
            }
            if ((socket.Flags2 & 4) != 0)
            {
                if (!reader.TryVarU64(out socket.IccPrevious) || !reader.TryVarU64(out socket.IccTarget)) return false;
            }
            else if (data.IccMax != 0)
            {
                if (!reader.TryVarU64(out socket.IccPrevious)) return false;
            }
            if ((socket.Flags1 & 64) != 0)
            {
                for (int domain = 0; domain < 3; domain++)
                    if (!reader.TryU32(out socket.FivrPrevious[domain])) return false;
            }
            if ((socket.Flags2 & 8) != 0)
            {
                if (!reader.TryU8(out socket.C1ePrevious) || !reader.TryU8(out socket.C1eTarget) ||
                    (socket.C1ePrevious & 0xE0) != 0 || (socket.C1eTarget & 0xE0) != 0) return false;
            }
            if ((socket.Flags2 & 16) != 0)
            {
                if (!reader.TryVarU64(out socket.PmA01Previous) || !reader.TryVarU64(out socket.PmA01Target)) return false;
            }
            if ((socket.Flags2 & 32) != 0)
            {
                if (!reader.TryVarU64(out socket.PmEpbPrevious)) return false;
            }
            data.Sockets.Add(socket);
        }
        return reader.Complete;
    }

    private static bool TryExpand(ReportData data, out string expanded)
    {
        var lines = new List<string>();
        string newLine = "\n";
        lines.Add($"TurboBoost Unlock v{data.VersionMajor}.{data.VersionMinor} by SlimRG");
        if (data.Error is not null)
        {
            lines.Add("Check CPU: n/a");
            lines.Add("Check microcode: n/a");
            lines.Add("Check OC Lock: n/a");
            lines.Add("Check MAX_RATIO: n/a");
            lines.Add("Activate TurboBoost: " + data.Error);
        }
        else
        {
            lines.Add("Check CPU: " + string.Join(" / ", data.Sockets.Select(socket =>
                socket.Signature != 0 ? Hex(socket.Signature, 8) : "n/a")));
            lines.Add("Check microcode: " + string.Join(" / ", data.Sockets.Select(socket =>
                socket.ChecksRead ? Hex(socket.Microcode, 8) : "n/a")));
            lines.Add("Check OC Lock: " + string.Join(" / ", data.Sockets.Select(socket =>
                socket.ChecksRead ? (socket.Locked ? "locked" : "clear") : "n/a")));
            lines.Add("Check MAX_RATIO: " + string.Join(" / ", data.Sockets.Select(socket =>
                socket.Ratio != 0 ? "x" + socket.Ratio.ToString(CultureInfo.InvariantCulture) : "n/a")));
            lines.Add("Activate TurboBoost: " + string.Join(" / ", data.Sockets.Select((socket, index) =>
            {
                string text = $"CPU{index} " + AppendActivation(socket, socket.Stage);
                if (socket.Stage == StageRestoreFailed && socket.Apply != StageNotRun)
                    text += " after " + AppendActivation(socket, socket.Apply);
                return text;
            })));
        }
        if (data.S3 is not null) lines.Add("S3: " + data.S3);

        int failed = data.Applied || data.Error is not null ? 0 : FailedSocket(data.Sockets);
        SocketData? failure = !data.Applied && data.Error is null && failed < data.Sockets.Count
            ? data.Sockets[failed] : null;
        if (data.Source == SourceInvalid || data.SocketMismatch)
        {
            lines.Add(data.SocketMismatch
                ? "Undervolt: skipped (socket profile mismatch)"
                : "Settings: invalid or unreadable UEFI variable");
        }
        else if (failure is not null && failure.Stage == StageFivrWriteFailed)
        {
            lines.Add(data.ReportUv
                ? $"Undervolt: CPU{failed} profile skipped, state unverified"
                : $"CPU{failed} state unverified");
        }
        else if (data.ReportUv && data.Enabled)
        {
            string line = "Undervolt: ";
            if (!data.Applied)
            {
                line += "failed";
                if (failure is not null)
                    line += $"; CPU{failed} " + AppendActivation(failure, failure.Stage);
            }
            if (data.Applied)
            {
                bool uniform = true;
                for (int i = 1; i < data.Sockets.Count; i++)
                {
                    SocketData first = data.Sockets[0], other = data.Sockets[i];
                    if (first.UvRequestedSa != other.UvRequestedSa ||
                        first.UvRequestedCore != other.UvRequestedCore ||
                        first.UvRequestedCache != other.UvRequestedCache) uniform = false;
                }
                bool firstPart = true;
                for (int i = 0; i < data.Sockets.Count; i++)
                {
                    if (uniform && i != 0) break;
                    if (!uniform)
                    {
                        if (!firstPart) line += " | ";
                        line += $"CPU{i} ";
                    }
                    firstPart = false;
                    SocketData socket = data.Sockets[i];
                    line += Signed(socket.UvRequestedCore) + "/" + Signed(socket.UvRequestedCache);
                    if (socket.UvRequestedSa != 0) line += "/" + Signed(socket.UvRequestedSa);
                }
            }
            lines.Add(line);
        }

        bool showFivr = false;
        for (int i = 0; data.Error is null && i < data.Sockets.Count; i++)
        {
            SocketData socket = data.Sockets[i];
            if (socket.UvBugFivr || socket.FivrStage == StageFivrWriteFailed ||
                socket.FivrStage == StageMailboxError || socket.Stage == StageFivrWriteFailed ||
                socket.Stage == StageMailboxError) showFivr = true;
        }
        if (showFivr)
        {
            var parts = new List<string>();
            for (int i = 0; i < data.Sockets.Count; i++)
            {
                SocketData socket = data.Sockets[i];
                int fivr = socket.FivrStage != StageNotRun ? socket.FivrStage : socket.Stage;
                if (!socket.UvBugFivr && fivr != StageFivrWriteFailed && fivr != StageMailboxError) continue;
                string part = $"CPU{i} ";
                if (fivr == StageFivrWriteFailed || fivr == StageMailboxError)
                {
                    bool inFivr = socket.FivrStage != StageNotRun;
                    int failureStatus = inFivr ? socket.FivrFailure : socket.UvFailure;
                    int failureCommand = inFivr ? socket.FivrFailureCommand : socket.UvFailureCommand;
                    int completion = inFivr ? socket.FivrCompletion : socket.UvCompletion;
                    part += failureStatus switch
                    {
                        CommandOk => "step 0x" + Hex(socket.FivrDetail, 2),
                        CommandRejected => "0x" + Hex((uint)failureCommand, 2) + " -> 0x" + Hex((uint)completion, 2),
                        CommandBusyBefore => "mailbox busy",
                        CommandBusyAfter => "timeout",
                        _ => ActivationStatus(socket.Stage)
                    };
                }
                else if (fivr == StageApplied)
                {
                    part += "set " + VccinMillivolts(socket.UvVccin) + " mV (0x" + Hex(socket.UvVccin, 3) + ")";
                }
                else
                {
                    part += AppendActivation(socket, fivr);
                }
                parts.Add(part);
            }
            lines.Add("Bug FIVR: " + string.Join(" / ", parts));
        }

        if (data.Error is null && data.Sockets.Count != 0)
        {
            var parts = new List<string>();
            for (int i = 0; i < data.Sockets.Count; i++)
            {
                SocketData socket = data.Sockets[i];
                string part = "";
                if (data.Sockets.Count > 1) part += $"CPU{i} ";
                part += socket.UvUncoreChanged
                    ? "x" + (socket.UncoreTarget & 0x7F).ToString(CultureInfo.InvariantCulture)
                    : "n/a";
                part += " / PL1 " + Watts(RaplPl1(socket.Rapl), data.RaplExponent) + " W" +
                    " / PL2 " + Watts(RaplPl2(socket.Rapl), data.RaplExponent) + " W";
                parts.Add(part);
            }
            lines.Add("Ring: " + string.Join(" | ", parts));
        }
        if (data.MemoryPresent)
        {
            lines.Add("RAM: " + string.Join(" ", Enumerable.Range(0, 8)
                .Where(i => (data.MemoryMask & (1 << i)) != 0)
                .Select(i => TimingLabels[i] + "=" + data.MemoryValues[i].ToString(CultureInfo.InvariantCulture))));
        }

        AppendDetails(data, lines);
        expanded = string.Join(newLine, lines);
        return true;
    }

    private static void AppendDetails(ReportData data, List<string> lines)
    {
        lines.Add(Inv($"Setup: source {SourceName(data.Source)}, {(data.Enabled ? "enabled" : "disabled")}, undervolt {ModeName(data.UndervoltMode)}, socket profile {(data.SocketMismatch ? "mismatch" : "match")}, UV report {(data.ReportUv ? "on" : "off")}"));
        string vccin = data.SetupVccin == 0
            ? "not configured"
            : $"{VccinMillivolts(data.SetupVccin)} mV (0x{Hex(data.SetupVccin, 3)})";
        lines.Add(Inv($"Setup limits: VCCIN {vccin}, BugFIVR {((data.SetupFlags & 1) != 0 ? "on" : "off")}, PL1 {data.Pl1} W, PL2 {data.Pl2} W, mask {(data.SetupFlags >> 1) & 3}, tau {data.Tau}, IccMax {data.IccMax}, RAPL exponent {data.RaplExponent}"));
        int c1e = (data.SetupFlags >> 3) & 3;
        int powerCtl = (data.SetupFlags >> 5) & 1;
        int fivrEfficiency = (data.SetupFlags >> 6) & 1;
        int tStates = data.Policy & 3;
        int powerTechnology = (data.Policy >> 2) & 3;
        int perfPLimit = (data.Policy >> 4) & 3;
        lines.Add(Inv($"Setup policy: C1e {C1eName(c1e)} ({c1e}), PowerCtl {powerCtl}, EPB {data.Epb}, Workload {data.Workload}, TStates {TStatesName(tStates)} ({tStates}), PowerTechnology {PowerTechnologyName(powerTechnology)} ({powerTechnology}), PerfPLimit {PerfPLimitName(perfPLimit)} ({perfPLimit}), FivrEfficiency {(fivrEfficiency == 0 ? "unchanged" : "disable")} ({fivrEfficiency}), SA {data.Sa} mV"));
        lines.Add($"S3 diag: {(data.S3Armed ? "armed" : "not armed")}");
        for (int i = 0; i < data.Sockets.Count; i++)
        {
            SocketData s = data.Sockets[i];
            string signature = s.Signature != 0 ? Hex(s.Signature, 8) : "n/a";
            string microcode = s.ChecksRead ? Hex(s.Microcode, 8) : "n/a";
            string ratio = s.Ratio != 0 ? "x" + s.Ratio.ToString(CultureInfo.InvariantCulture) : "n/a";
            string ocLock = s.ChecksRead ? (s.Locked ? "locked" : "clear") : "n/a";
            lines.Add(Inv($"CPU{i} checks: package {s.Package}, processor {s.Processor}, cores {s.CoreCount}, uvPackage 0x{s.UvPackageId:X}, signature {signature}, microcode {microcode}, ratio {ratio}, OC lock {ocLock}"));
            lines.Add(Inv($"CPU{i} stages: activate {StageName(s.Stage)}, apply {StageName(s.Apply)}, restore {StageName(s.Restore)}, FIVR {StageName(s.FivrStage)}"));
            lines.Add(Inv($"CPU{i} offsets: requested Core {Signed(s.UvRequestedCore)} mV, Cache {Signed(s.UvRequestedCache)} mV, SA {Signed(s.UvRequestedSa)} mV; changed Core {((s.UvChanged & 1) != 0 ? "yes" : "no")}, Cache {((s.UvChanged & 2) != 0 ? "yes" : "no")}, SA {(s.UvSaChanged ? "yes" : "no")}, FIVR {(s.UvFivrChanged ? "yes" : "no")}; previous Core {Signed(TicksToMillivolts(s.PreviousCoreTicks))} mV ({Signed(s.PreviousCoreTicks)} ticks), Cache {Signed(TicksToMillivolts(s.PreviousCacheTicks))} mV ({Signed(s.PreviousCacheTicks)} ticks), SA {Signed(TicksToMillivolts(s.PreviousSaTicks))} mV ({Signed(s.PreviousSaTicks)} ticks)"));
            lines.Add(Inv($"CPU{i} UV: status {StatusName(s.UvFailure)}, domain {DomainName(s.UvFailureDomain)} ({s.UvFailureDomain}), command 0x{Hex(s.UvFailureCommand, 2)}, completion 0x{Hex(s.UvCompletion, 2)}"));
            string vccinSocket = s.UvVccin == 0
                ? "not set (0x000)"
                : $"{VccinMillivolts(s.UvVccin)} mV (0x{Hex(s.UvVccin, 3)})";
            string fivrPrevious = s.UvFivrChanged
                ? $"0x{Hex(s.FivrPrevious[0], 8)} / 0x{Hex(s.FivrPrevious[1], 8)} / 0x{Hex(s.FivrPrevious[2], 8)}"
                : "n/a";
            lines.Add(Inv($"CPU{i} FIVR: status {StatusName(s.FivrFailure)}, command 0x{Hex(s.FivrFailureCommand, 2)}, completion 0x{Hex(s.FivrCompletion, 2)}, detail 0x{Hex(s.FivrDetail, 2)}, BugFIVR {(s.UvBugFivr ? "on" : "off")}, VCCIN {vccinSocket}, SVID attempted {(s.SvidAttempted ? "yes" : "no")}, reset requested {(s.SvidResetRequested ? "yes" : "no")}, changed {(s.UvFivrChanged ? "yes" : "no")}, previous {fivrPrevious}"));
            ulong pl1 = RaplPl1(s.Rapl), pl2 = RaplPl2(s.Rapl);
            int tau = (int)RaplTau(s.Rapl);
            lines.Add(Inv($"CPU{i} power: ratio changed {(s.Changed ? "yes" : "no")}, PL1 {Watts(pl1, data.RaplExponent)} W (raw {pl1}), PL2 {Watts(pl2, data.RaplExponent)} W (raw {pl2}), tau {tau}, PL1 enabled {(RaplEnablePl1(s.Rapl) ? "yes" : "no")}, PL2 enabled {(RaplEnablePl2(s.Rapl) ? "yes" : "no")}, RAPL locked {(RaplLocked(s.Rapl) ? "yes" : "no")}, RAPL changed {(s.PowerChanged ? "yes" : "no")}"));
            ulong previousPl1 = RaplPl1(s.RaplPrevious), previousPl2 = RaplPl2(s.RaplPrevious);
            ulong targetPl1 = RaplPl1(s.RaplTarget), targetPl2 = RaplPl2(s.RaplTarget);
            lines.Add(Inv($"CPU{i} power change: previous PL1 {Watts(previousPl1, data.RaplExponent)} W (raw {previousPl1}), previous PL2 {Watts(previousPl2, data.RaplExponent)} W (raw {previousPl2}); target PL1 {Watts(targetPl1, data.RaplExponent)} W (raw {targetPl1}), target PL2 {Watts(targetPl2, data.RaplExponent)} W (raw {targetPl2})"));
            lines.Add(Inv($"CPU{i} ring: changed {(s.UvUncoreChanged ? "yes" : "no")}, uncore 0x{s.Uncore:X}, target 0x{s.UncoreTarget:X} (x{s.UncoreTarget & 0x7F})"));
            lines.Add(Inv($"CPU{i} icc: changed {(s.IccChanged ? "yes" : "no")}, previous 0x{s.IccPrevious:X}, target 0x{s.IccTarget:X}"));
            lines.Add(Inv($"CPU{i} policy: C1e changed {(s.C1eChanged ? "yes" : "no")}, previous 0x{Hex(s.C1ePrevious, 2)}, target 0x{Hex(s.C1eTarget, 2)}; A01 changed {(s.PmA01Changed ? "yes" : "no")}, previous 0x{s.PmA01Previous:X}, target 0x{s.PmA01Target:X}; EPB changed {(s.PmEpbChanged ? "yes" : "no")}, previous 0x{s.PmEpbPrevious:X}"));
        }
    }

    private static string AppendActivation(SocketData socket, int stage)
    {
        if (stage == StageApplied) return "x" + socket.Ratio.ToString(CultureInfo.InvariantCulture);
        if (stage == StageRestored && socket.SvidAttempted) return "VCCIN unverified";
        if (stage == StageUnsupportedCpu && IsBroadwellE(socket.Signature)) return "v4 - unlock not applied";
        string text = ActivationStatus(stage);
        if ((stage != StageUvWriteFailed && stage != StageUvReadFailed && stage != StageUvReadbackFailed) ||
            socket.UvFailure == CommandOk) return text;
        string domain = socket.UvFailureDomain == 0 ? "Core" : socket.UvFailureDomain == 3 ? "SA" : "Cache";
        text += " (" + domain + ", ";
        if (socket.UvFailure == CommandRejected)
            text += "OC 0x" + Hex(socket.UvCompletion, 2);
        else
            text += socket.UvFailure == CommandBusyBefore ? "mailbox busy" : "timeout";
        return text + ")";
    }

    private static bool IsBroadwellE(uint signature)
    {
        uint family = (signature >> 8) & 0xFU;
        uint model = (((signature >> 16) & 0xFU) << 4) | ((signature >> 4) & 0xFU);
        return family == 6U && model == 0x4FU;
    }

    private static int FailedSocket(List<SocketData> sockets)
    {
        for (int i = 0; i < sockets.Count; i++)
            if (IsFailureStage(sockets[i].Stage) && sockets[i].Stage != StageRestoreFailed) return i;
        for (int i = 0; i < sockets.Count; i++)
            if (IsFailureStage(sockets[i].Stage)) return i;
        for (int i = 0; i < sockets.Count; i++)
        {
            int stage = sockets[i].Stage;
            if (stage != StageApplied && stage != StageRestored) return i;
        }
        int index = 0;
        while (index < sockets.Count && sockets[index].Stage == StageApplied) index++;
        return index;
    }

    private static bool IsFailureStage(int stage) =>
        stage != StageReady && stage != StageNotRun && stage != StageApplied && stage != StageRestored;

    private static string ActivationStatus(int stage) => stage switch
    {
        StageUnsupportedCpu => "unsupported",
        StageMicrocodeLoaded => "microcode",
        StageOcLocked => "OC locked",
        StageTurboUnavailable => "Turbo off",
        StageRatioReadOnly => "ratio R/O",
        StageMailboxBusy => "mailbox busy",
        StageMailboxError => "mailbox err",
        StageInvalidRatio => "bad ratio",
        StageDispatchFailed => "AP failed",
        StageStateChanged => "changed",
        StageReadbackFailed => "verify fail",
        StageUvReadFailed => "UV read failed",
        StageUvModeUnsupported => "UV override mode",
        StageUvWriteFailed => "UV write failed",
        StageUvReadbackFailed => "UV verify failed",
        StageFivrWriteFailed => "Bug FIVR write failed",
        StageRestored => "rolled back",
        StageRestoreFailed => "rollback err",
        _ => "skipped"
    };

    private static string StageName(byte stage) =>
        stage < StageNames.Length ? StageNames[stage] : "Unknown" + stage.ToString(CultureInfo.InvariantCulture);

    private static string StatusName(byte status) => status switch
    {
        CommandOk => "ok",
        CommandBusyBefore => "busy-before",
        CommandBusyAfter => "busy-after",
        CommandRejected => "rejected",
        _ => "unknown" + status.ToString(CultureInfo.InvariantCulture)
    };

    private static string DomainName(byte domain) => domain switch
    {
        0 => "Core",
        3 => "SA",
        _ => "Cache"
    };

    private static string SourceName(int source) => source switch
    {
        SourceImage => "BIOS image",
        SourceNvram => "UEFI",
        _ => "invalid"
    };

    private static string ModeName(int mode) => mode switch
    {
        ModeImage => "image",
        ModeOff => "off",
        ModeAll => "all",
        _ => "per-socket"
    };

    private static string C1eName(int value) => value switch { 1 => "enable", 2 => "disable", _ => "unchanged" };
    private static string TStatesName(int value) => value switch { 1 => "disable", 2 => "enable", _ => "unchanged" };
    private static string PowerTechnologyName(int value) => value switch
    { 1 => "disable", 2 => "energy efficient", 3 => "custom", _ => "unchanged" };
    private static string PerfPLimitName(int value) => value switch { 1 => "disable", 2 => "enable", _ => "unchanged" };

    private static ulong RaplPl1(ulong packed) => packed & 0x7FFFUL;
    private static ulong RaplPl2(ulong packed) => (packed >> 15) & 0x7FFFUL;
    private static uint RaplTau(ulong packed) => (uint)((packed >> 30) & 0x7FUL);
    private static bool RaplEnablePl1(ulong packed) => ((packed >> 37) & 1UL) != 0;
    private static bool RaplEnablePl2(ulong packed) => ((packed >> 38) & 1UL) != 0;
    private static bool RaplLocked(ulong packed) => ((packed >> 39) & 1UL) != 0;

    private static string Watts(ulong raw, int exponent)
    {
        ulong milli = ((raw & 0x7FFFUL) * 1000UL) >> exponent;
        ulong whole = milli / 1000UL;
        ulong fraction = (milli % 1000UL) / 100UL;
        return fraction != 0
            ? whole.ToString(CultureInfo.InvariantCulture) + "." + fraction.ToString(CultureInfo.InvariantCulture)
            : whole.ToString(CultureInfo.InvariantCulture);
    }

    private static string Hex(uint value, int digits) =>
        value.ToString(digits == 8 ? "X8" : digits == 3 ? "X3" : "X2", CultureInfo.InvariantCulture);

    private static string Signed(int value) =>
        value > 0 ? "+" + value.ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);

    private static uint VccinMillivolts(ulong setpoint) => (uint)((setpoint * 1000UL + 512UL) / 1024UL);

    private static int TicksToMillivolts(short ticks)
    {
        int value = ticks * 1000;
        return (value + (value >= 0 ? 512 : -512)) / 1024;
    }

    private static string Inv(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
