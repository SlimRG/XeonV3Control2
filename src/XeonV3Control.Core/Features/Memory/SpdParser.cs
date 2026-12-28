namespace XeonV3Control.Core;

/// <summary>Identity and factory timings decoded from a DDR3 or DDR4 SPD EEPROM dump.</summary>
public sealed record SpdModule(string Standard, byte ModuleTypeCode, int CapacityMb, int Ranks,
    string Manufacturer, string DramManufacturer, string PartNumber,
    int CasLatency, int Trcd, int Trp, int Tras, int Trc, int Trfc,
    int Twr = 0, int Tfaw = 0, bool Ecc = false, string ModuleType = "")
{
    public string TimingText
    {
        get
        {
            string text = $"CL{CasLatency} tRCD {Trcd} tRP {Trp} tRAS {Tras} tRC {Trc} tRFC {Trfc}";
            if (Twr > 0) text += $" tWR {Twr}";
            if (Tfaw > 0) text += $" tFAW {Tfaw}";
            return text;
        }
    }
}

/// <summary>
/// Decodes DDR3 (256-byte) and DDR4 (512-byte) SPD dumps. Timings are reported in
/// memory clock cycles, which cancels the medium timebase and is what BIOS menus show.
/// </summary>
public static class SpdParser
{
    private const byte Ddr3Key = 0x0B;
    private const byte Ddr4Key = 0x0C;

    public static SpdModule? Parse(ReadOnlySpan<byte> spd, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (spd.Length < 256) return null;
        return spd[2] switch
        {
            Ddr3Key => ParseDdr3(spd),
            Ddr4Key when spd.Length >= 384 => ParseDdr4(spd),
            _ => null
        };
    }

    private static SpdModule ParseDdr4(ReadOnlySpan<byte> spd)
    {
        int ranks = ((spd[12] >> 3) & 0x7) + 1;
        int deviceWidth = 8 << (spd[12] & 0x7);
        int busWidth = 8 << (spd[13] & 0x7);
        int tck = spd[18];
        int tras = ((spd[27] & 0xF) << 8) | spd[28];
        int trc = ((spd[27] >> 4) << 8) | spd[29];
        int tfaw = ((spd[36] & 0xF) << 8) | spd[37];
        int twr = ((spd[41] & 0xF) << 8) | spd[42];
        int moduleType = spd[3] & 0xF;
        bool ecc = (spd[13] & 0x18) != 0;
        return new("DDR4", spd[3], Capacity(spd[4], ranks, busWidth, deviceWidth), ranks,
            JedecName(spd[321]), JedecName(spd[351]), Ascii(spd.Slice(329, 20)),
            Cycles(spd[24], tck), Cycles(spd[25], tck), Cycles(spd[26], tck),
            Cycles(tras, tck), Cycles(trc, tck), Cycles(spd[30] | spd[31] << 8, tck),
            Cycles(twr, tck), Cycles(tfaw, tck), ecc, ModuleTypeName("DDR4", moduleType));
    }

    private static SpdModule ParseDdr3(ReadOnlySpan<byte> spd)
    {
        int ranks = ((spd[7] >> 3) & 0x7) + 1;
        int deviceWidth = 8 << (spd[7] & 0x7);
        int busWidth = 8 << (spd[8] & 0x7);
        int tck = spd[12];
        int tras = ((spd[21] & 0xF) << 8) | spd[22];
        int trc = ((spd[21] >> 4) << 8) | spd[23];
        int tfaw = ((spd[28] & 0xF) << 8) | spd[29];
        int moduleType = spd[3] & 0xF;
        bool ecc = (spd[11] & 0x03) != 0;
        return new("DDR3", spd[3], Capacity(spd[4], ranks, busWidth, deviceWidth), ranks,
            JedecName(spd[118]), JedecName(spd[149]), Ascii(spd.Slice(128, 18)),
            Cycles(spd[16], tck), Cycles(spd[18], tck), Cycles(spd[20], tck),
            Cycles(tras, tck), Cycles(trc, tck), Cycles(spd[24] | spd[25] << 8, tck),
            Cycles(spd[17], tck), Cycles(tfaw, tck), ecc, ModuleTypeName("DDR3", moduleType));
    }

    private static string ModuleTypeName(string standard, int code) => (standard, code) switch
    {
        ("DDR4", 1) => "RDIMM", ("DDR4", 2) => "UDIMM", ("DDR4", 3) => "SODIMM",
        ("DDR4", 4) => "LRDIMM", ("DDR4", 5) => "Mini-RDIMM", ("DDR4", 6) => "Mini-UDIMM",
        ("DDR4", 8) => "72b SO-RDIMM", ("DDR4", 9) => "72b SO-UDIMM",
        ("DDR4", 12) => "16b SO-DIMM", ("DDR4", 13) => "32b SO-DIMM",
        ("DDR3", 1) => "RDIMM", ("DDR3", 2) => "UDIMM", ("DDR3", 3) => "SODIMM",
        ("DDR3", 4) => "Micro-DIMM", ("DDR3", 5) => "Mini-RDIMM", ("DDR3", 6) => "Mini-UDIMM",
        ("DDR3", 7) => "Mini-CDIMM", ("DDR3", 8) => "72b SO-RDIMM", ("DDR3", 9) => "72b SO-UDIMM",
        ("DDR3", 10) => "72b SO-CDIMM", ("DDR3", 11) => "LRDIMM", ("DDR3", 12) => "16b SO-DIMM",
        ("DDR3", 13) => "32b SO-DIMM", _ => $"0x{code:X2}"
    };

    /// <summary>Density code 0 means 256 Mb per die, each step doubles it.</summary>
    private static int Capacity(byte densityAndBanks, int ranks, int busWidth, int deviceWidth)
    {
        long densityMb = 256L << (densityAndBanks & 0xF);
        return checked((int)(densityMb * ranks * busWidth / deviceWidth / 8));
    }

    private static int Cycles(int timebase, int tck) =>
        tck == 0 || timebase == 0 ? 0 : Math.Max(1, (int)Math.Round(timebase / (double)tck));

    private static string Ascii(ReadOnlySpan<byte> value)
    {
        Span<char> chars = stackalloc char[value.Length];
        int length = 0;
        foreach (byte b in value)
        {
            if (b < 0x20 || b > 0x7E) continue;
            chars[length++] = (char)b;
        }
        return new string(chars[..length]).Trim();
    }

    private static string JedecName(byte id) => id switch
    {
        0x2C => "Micron",
        0x98 => "Kingston",
        0xAD => "SK hynix",
        0xCE => "Samsung",
        0xFE => "Elpida",
        0x0B => "Nanya",
        _ => $"JEDEC 0x{id:X2}"
    };
}
