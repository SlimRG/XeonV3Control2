using System.Buffers.Binary;
using System.Diagnostics;

sealed class Nct5532PeciReport
{
    public List<Nct5532PeciResponse> Responses { get; } = [];
    public Dictionary<byte, byte> SavedRegisters { get; } = [];
    public bool RestorationVerified { get; set; }
    public bool Executed { get; set; }
    public PeciLtTransactionReport? LtTransaction { get; set; }
    public List<PeciWriteCheck> WriteChecks { get; } = [];
    public Dictionary<byte, ulong> HostWritePermissions { get; } = [];
}

sealed record PeciWriteCheck(byte Client, uint Original, byte FcsStatus, byte? CompletionCode, uint? Readback)
{
    public bool Accepted => FcsStatus == 0 && CompletionCode == 0x40 && Readback == Original;
}

sealed record Nct5532PeciResponse(byte Client, string Command, byte[] Request,
    byte EnableAfter, byte FcsStatus, byte[] Data)
{
    public string DataHex => Convert.ToHexString(Data);
    public byte? CompletionCode => Request[0] is 0x61 or 0x65 or 0xB1 or 0xE1 or 0xE5 ? Data[0] : null;
    // Nuvoton aligns a DWORD response to registers 2F..32, after CC at 2A.
    public uint? ConfigDword => Request[0] is 0x61 or 0xE1 && FcsStatus == 0 && CompletionCode == 0x40
        ? BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(5, 4)) : null;
    public string? ConfigHex => ConfigDword is uint value ? $"0x{value:X8}" : null;
    public ulong? MsrValue => Request[0] == 0xB1 && FcsStatus == 0 && CompletionCode == 0x40
        ? BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(1, 8)) : null;
}

static class Nct5532PeciRead
{
    internal static void ValidateSaved(IReadOnlyDictionary<byte, byte> registers)
    {
        byte[] expected = [1, 5, 6, 7, 8, 0x0B, 0x0C, 0x0D, 0x0E];
        byte[] extended = [0x0F, 0x10, 0x11, 0x12, 0x13];
        if (registers.Count is not (9 or 13 or 14) ||
            expected.Any(index => !registers.ContainsKey(index)) ||
            registers.Keys.Any(index => !expected.Contains(index) && !extended.Contains(index)) ||
            registers.Count >= 13 && extended.Take(4).Any(index => !registers.ContainsKey(index)) ||
            (registers[1] & 0x86) != 0x84)
            throw new InvalidOperationException("Invalid PECI restoration register set.");
    }

    internal static void Restore(Func<byte, byte> read, Action<byte, byte> write, Nct5532PeciReport report)
    {
        ValidateSaved(report.SavedRegisters);
        if ((read(1) & 2) != 0) throw new InvalidOperationException("Cannot restore an active PECI manual command.");
        List<Exception> failures = [];
        foreach (var saved in report.SavedRegisters.Where(item => item.Key != 1))
        {
            try
            {
                write(saved.Key, saved.Value);
                if (read(saved.Key) != saved.Value) throw new InvalidOperationException($"PECI register {saved.Key:X2} restoration mismatch.");
            }
            catch (Exception error) { failures.Add(error); }
        }
        try
        {
            write(1, report.SavedRegisters[1]);
            if (read(1) != report.SavedRegisters[1]) throw new InvalidOperationException("PECI routine restoration mismatch.");
        }
        catch (Exception error) { failures.Add(error); }
        report.RestorationVerified = failures.Count == 0;
        if (failures.Count != 0) throw new AggregateException("PECI restoration failed.", failures);
    }
    // Nuvoton NCT5532D rev0.7, pp148-149: read data is 2A..32,
    // GetDIB occupies 2B..32; PCI DWORD occupies 2F..32.
    internal static void Run(Func<byte, byte> read, Action<byte, byte> write, Nct5532PeciReport report,
        Func<uint>? tpmRead = null, bool writeCheck = false, bool downstreamRead = false, bool downstreamLtTest = false, bool downstreamWriteCheck = false)
    {
        if (writeCheck && tpmRead is not null) throw new ArgumentException("Separate PECI write validation from LT changes.");
        if (downstreamRead && (writeCheck || tpmRead is not null)) throw new ArgumentException("Downstream read cannot perform CPU writes.");
        if (downstreamLtTest && tpmRead is null) throw new ArgumentException("Downstream LT test requires a TPM reader.");
        if (downstreamWriteCheck && (tpmRead is not null || writeCheck || downstreamRead || downstreamLtTest))
            throw new ArgumentException("Separate downstream write validation from other probe modes.");
        foreach (byte register in new byte[] { 1, 5, 6, 7, 8, 0x0B, 0x0C, 0x0D, 0x0E })
            report.SavedRegisters.Add(register, read(register));
        if (tpmRead is not null || writeCheck || downstreamRead || downstreamWriteCheck)
            foreach (byte register in new byte[] { 0x0F, 0x10, 0x11, 0x12 })
                report.SavedRegisters.Add(register, read(register));
        if (downstreamLtTest || downstreamWriteCheck) report.SavedRegisters.Add(0x13, read(0x13));
        byte originalEnable = report.SavedRegisters[1];
        if ((originalEnable & 0x86) != 0x84)
            throw new InvalidOperationException("PECI 3.0 must already be enabled and manual engine idle.");
        var total = Stopwatch.StartNew();
        try
        {
            // Briefly pause routine polling; no timing, pinmux, fan, temperature,
            // or raw sensor configuration is modified.
            write(1, (byte)(originalEnable & ~1));
            if (read(1) != (originalEnable & ~1))
                throw new InvalidOperationException("PECI routine pause did not read back.");
            report.Executed = true;
            foreach (byte client in new byte[] { 0x30, 0x31 })
            {
                var dib = Execute(client, "GetDIB", [0xF7], 8);
                // Device Info can validly be zero. The revision byte identifies
                // the supported protocol; these Haswell clients report 0x35.
                if (dib.FcsStatus != 0 || dib.Data[2] is < 0x30 or >= 0x40) continue;
                if (writeCheck || downstreamWriteCheck) continue;
                if (downstreamRead)
                {
                    byte assignedBus = client == 0x30 ? (byte)0 : (byte)128;
                    DownstreamConfigRead(client, assignedBus, 5, 0, 0, "Downstream IIO identity");
                    DownstreamConfigRead(client, 0, 31, 0, 0, "Downstream PCH identity");
                    var downstreamIdentity = DownstreamConfigRead(client, (byte)(assignedBus + 127), 15, 5, 0, "Downstream IOSAD identity");
                    if (downstreamIdentity.ConfigDword == 0x2FFD8086u)
                        DownstreamConfigRead(client, (byte)(assignedBus + 127), 15, 5, 0xD0, "Downstream LT_CONTROL");
                    continue;
                }
                Execute(client, "GetTemp", [1], 2);
                // Intel local bus 1 addresses uncore independently of BIOS bus assignment.
                var identity = ConfigRead(client, 15, 5, 0, "IOSAD identity");
                if (identity.ConfigDword != 0x2FFD8086u) continue;
                ConfigRead(client, 15, 5, 0xF4, "SAD_CONTROL");
                ConfigRead(client, 15, 5, 0xD0, "LT_CONTROL");
                ConfigRead(client, 15, 5, 0xF0, "SAD_TARGET");
                var pcu = ConfigRead(client, 30, 3, 0, "PCU identity");
                if (pcu.ConfigDword == 0x2FC08086u)
                    ConfigRead(client, 30, 3, 0xF0, "PCU PECI trust");
            }
            if (tpmRead is not null)
            {
                report.LtTransaction = new PeciLtTransactionReport();
                bool downstreamEnabled = true;
                if (downstreamLtTest)
                    foreach (byte client in new byte[] { 0x30, 0x31 })
                    {
                        if (report.HostWritePermissions.TryGetValue(client, out ulong hostPermission))
                        {
                            downstreamEnabled &= (hostPermission & 1) != 0;
                            continue;
                        }
                        var permission = Execute(client, "PECI downstream write permission MSR54", [0xB1, 0, 0, 0x54, 0], 9);
                        downstreamEnabled &= permission.MsrValue is ulong value && (value & 1) != 0;
                    }
                if (!downstreamEnabled) return;
                PeciLtTransaction.Run(
                    client => downstreamLtTest
                        ? DownstreamConfigRead(client, client == 0x30 ? (byte)127 : (byte)255, 15, 5, 0xD0, "LT transaction read")
                        : ConfigRead(client, 15, 5, 0xD0, "LT transaction read"),
                    (client, value) => downstreamLtTest
                        ? Execute(client, "Downstream LT transaction write", [0x65, 0, 0xD0, 0xD0, 0xF7, client == 0x30 ? (byte)7 : (byte)15, (byte)value, 0, 0, 0], 1, true)
                        : Execute(client, "LT transaction write", [0xE5, 0, 0xD0, 0xD0, 0x17, (byte)value, 0, 0, 0], 1, true),
                    tpmRead, report.Responses, report.LtTransaction);
            }
            if (writeCheck)
            {
                // E5/AWFCS control: write the SAME CPUBUSNO value to IIO D5F0.
                // No bus number or routing bit may change.
                foreach (byte client in new byte[] { 0x30, 0x31 })
                {
                    if (ConfigRead(client, 5, 0, 0, "IIO identity", 0).ConfigDword != 0x2F288086u)
                        throw new InvalidOperationException("PECI IIO control identity mismatch.");
                    var original = ConfigRead(client, 5, 0, 0x108, "IIO bus numbers", 0).ConfigDword
                        ?? throw new InvalidOperationException("Cannot read PECI IIO control register.");
                    if (original != (client == 0x30 ? 0x17F00u : 0x1FF80u))
                        throw new InvalidOperationException("Previously verified IIO bus assignment changed.");
                    byte[] request = [0xE5, 0, 8, 0x81, 2, 0, 0, 0, 0];
                    BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(5), original);
                    var response = Execute(client, "IIO same-value write", request, 1, true);
                    var after = ConfigRead(client, 5, 0, 0x108, "IIO bus numbers after", 0).ConfigDword;
                    report.WriteChecks.Add(new(client, original, response.FcsStatus, response.CompletionCode, after));
                    if (after != original) throw new InvalidOperationException("IIO same-value write readback mismatch.");
                }
            }
            if (downstreamWriteCheck)
            {
                foreach (byte client in new byte[] { 0x30, 0x31 })
                {
                    if (!report.HostWritePermissions.TryGetValue(client, out ulong permission) || (permission & 1) == 0)
                        throw new InvalidOperationException("Downstream same-value write requires verified host MSR54 permission.");
                    var dib = report.Responses.Single(item => item.Client == client && item.Command == "GetDIB");
                    if (dib.FcsStatus != 0 || dib.Data[2] is < 0x30 or >= 0x40)
                        throw new InvalidOperationException("Downstream control requires a verified PECI 3 client.");
                    byte bus = client == 0x30 ? (byte)0 : (byte)128;
                    if (DownstreamConfigRead(client, bus, 5, 0, 0, "Downstream IIO identity").ConfigDword != 0x2F288086u)
                        throw new InvalidOperationException("Downstream IIO control identity mismatch.");
                    uint original = DownstreamConfigRead(client, bus, 5, 0, 0x108, "Downstream IIO bus numbers").ConfigDword
                        ?? throw new InvalidOperationException("Cannot read downstream IIO control register.");
                    if (original != (client == 0x30 ? 0x17F00u : 0x1FF80u))
                        throw new InvalidOperationException("Downstream IIO bus assignment changed.");
                    byte[] request = [0x65, 0, 8, 0x81, 2, client == 0x30 ? (byte)0 : (byte)8, 0, 0, 0, 0];
                    BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(6), original);
                    var response = Execute(client, "Downstream IIO same-value write", request, 1, true);
                    var after = DownstreamConfigRead(client, bus, 5, 0, 0x108, "Downstream IIO bus numbers after").ConfigDword;
                    report.WriteChecks.Add(new(client, original, response.FcsStatus, response.CompletionCode, after));
                    if (after != original) throw new InvalidOperationException("Downstream same-value write readback mismatch.");
                }
            }
        }
        finally
        {
            Restore(read, write, report);
        }

        Nct5532PeciResponse ConfigRead(byte client, byte device, byte function, ushort offset, string name, byte bus = 1)
        {
            uint address = ((uint)bus << 20) | ((uint)device << 15) | ((uint)function << 12) | offset;
            return Execute(client, name, [0xE1, 0, (byte)address, (byte)(address >> 8), (byte)(address >> 16)], 5);
        }

        Nct5532PeciResponse DownstreamConfigRead(byte client, byte bus, byte device, byte function, ushort offset, string name)
        {
            uint address = ((uint)bus << 20) | ((uint)device << 15) | ((uint)function << 12) | offset;
            return Execute(client, name, [0x61, 0, (byte)address, (byte)(address >> 8), (byte)(address >> 16), (byte)(address >> 24)], 5);
        }

        Nct5532PeciResponse Execute(byte client, string name, byte[] request, byte responseLength, bool ltWrite = false)
        {
            if (total.Elapsed > TimeSpan.FromSeconds(2) && report.LtTransaction is null)
                throw new TimeoutException("PECI read probe exceeded bounded polling pause.");
            if (ltWrite)
            {
                if (client is not (0x30 or 0x31) || responseLength != 1 || request.Length is not (9 or 10))
                    throw new InvalidOperationException("PECI write format denied.");
                bool allowedLt = tpmRead is not null && !downstreamLtTest && request.Length == 9 &&
                    request.AsSpan(0, 5).SequenceEqual(new byte[] { 0xE5, 0, 0xD0, 0xD0, 0x17 }) &&
                    request[5] is 8 or 9 && request.Skip(6).All(value => value == 0);
                bool allowedDownstreamLt = downstreamLtTest && request.Length == 10 &&
                    request.AsSpan(0, 6).SequenceEqual(new byte[] { 0x65, 0, 0xD0, 0xD0, 0xF7, client == 0x30 ? (byte)7 : (byte)15 }) &&
                    request[6] is 8 or 9 && request.Skip(7).All(value => value == 0);
                bool allowedControl = writeCheck && request.Length == 9 &&
                    request.AsSpan(0, 5).SequenceEqual(new byte[] { 0xE5, 0, 8, 0x81, 2 }) &&
                    BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(5)) ==
                        report.Responses.Last(item => item.Client == client && item.Command == "IIO bus numbers").ConfigDword;
                bool allowedDownstreamControl = downstreamWriteCheck && request.Length == 10 &&
                    report.HostWritePermissions.TryGetValue(client, out ulong permission) && (permission & 1) != 0 &&
                    request.AsSpan(0, 6).SequenceEqual(new byte[] { 0x65, 0, 8, 0x81, 2, client == 0x30 ? (byte)0 : (byte)8 }) &&
                    BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(6)) ==
                        report.Responses.Last(item => item.Client == client && item.Command == "Downstream IIO bus numbers").ConfigDword;
                if (!allowedLt && !allowedControl && !allowedDownstreamLt && !allowedDownstreamControl)
                    throw new InvalidOperationException("PECI write target or value denied.");
            }
            else if (request[0] is not (0xF7 or 1 or 0xE1) &&
                !((downstreamRead || downstreamLtTest || downstreamWriteCheck) && request[0] == 0x61 && request.Length == 6 && responseLength == 5) &&
                !(downstreamLtTest && responseLength == 9 && request.SequenceEqual(new byte[] { 0xB1, 0, 0, 0x54, 0 })))
                throw new InvalidOperationException("Only approved PECI reads are permitted.");
            if ((read(1) & 2) != 0) throw new InvalidOperationException("PECI manual engine is unexpectedly busy.");
            write(5, client);
            // Nuvoton's manual E5 table specifies length 0A for a DWORD;
            // the hardware appends AWFCS, outside the CR0B..12 data buffers.
            write(6, checked((byte)(request.Length + (ltWrite ? 1 : 0))));
            write(7, responseLength);
            write(8, request[0]);
            for (int i = 1; i < request.Length; i++) write(checked((byte)(0x0A + i)), request[i]);
            write(1, (byte)((originalEnable & ~1) | 2));
            var commandTimer = Stopwatch.StartNew();
            byte enable;
            while (((enable = read(1)) & 2) != 0)
            {
                if (commandTimer.Elapsed > TimeSpan.FromMilliseconds(100)) throw new TimeoutException("PECI manual command did not complete.");
                Thread.Sleep(1);
            }
            byte fcs = read(0x25);
            byte[] data = Enumerable.Range(0x2A, 9).Select(index => read((byte)index)).ToArray();
            var response = new Nct5532PeciResponse(client, name, request, enable, fcs, data);
            report.Responses.Add(response);
            return response;
        }
    }
}
