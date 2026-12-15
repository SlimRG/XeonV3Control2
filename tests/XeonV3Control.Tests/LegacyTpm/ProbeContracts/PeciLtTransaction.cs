sealed class PeciLtTransactionReport
{
    public List<PeciLtObservation> Observations { get; } = [];
    public bool CanaryAccepted { get; set; }
    public bool TargetChanged { get; set; }
    public bool CpuRestorationVerified { get; set; }
}

sealed record PeciLtObservation(string Phase, byte? Client, uint? LtControl, uint TpmDidVid);

static class PeciLtTransaction
{
    internal static void Run(Func<byte, Nct5532PeciResponse> read,
        Func<byte, uint, Nct5532PeciResponse> write, Func<uint> tpm,
        IReadOnlyList<Nct5532PeciResponse> baseline, PeciLtTransactionReport report)
    {
        byte[] clients = [0x30, 0x31];
        foreach (byte client in clients)
        {
            uint? Value(string name) => baseline.LastOrDefault(item => item.Client == client && item.Command == name)?.ConfigDword;
            if (Value("IOSAD identity") != 0x2FFD8086 || Value("PCU identity") != 0x2FC08086 ||
                Value("LT_CONTROL") != 9 || Value("SAD_CONTROL") != (uint)(client - 0x30) ||
                Value("SAD_TARGET") is not uint target || ((target >> 3) & 7) != 0 ||
                Value("PCU PECI trust") != 0x80000000)
                throw new InvalidOperationException("PECI LT transaction baseline mismatch.");
        }
        report.Observations.Add(new("Before", null, null, tpm()));
        var attempted = new List<byte>();
        try
        {
            attempted.Add(0x30);
            var canary = write(0x30, 9);
            report.CanaryAccepted = canary.FcsStatus == 0 && canary.CompletionCode == 0x40 && read(0x30).ConfigDword == 9;
            if (!report.CanaryAccepted) return;
            foreach (byte client in clients)
            {
                if (!attempted.Contains(client)) attempted.Add(client);
                var response = write(client, 8);
                uint? value = read(client).ConfigDword;
                report.Observations.Add(new("Target0", client, value, tpm()));
                if (response.FcsStatus != 0 || response.CompletionCode != 0x40)
                    throw new InvalidOperationException("PECI LT write was not accepted.");
                if (value is not (8 or 9)) throw new InvalidOperationException("Unexpected LT readback.");
                report.TargetChanged |= value == 8;
            }
            report.Observations.Add(new("BothTargetsTested", null, null, tpm()));
        }
        finally
        {
            List<Exception> failures = [];
            foreach (byte client in attempted.AsEnumerable().Reverse())
                try
                {
                    if (read(client).ConfigDword != 9) write(client, 9);
                    if (read(client).ConfigDword != 9) throw new InvalidOperationException("CPU LT restoration mismatch.");
                }
                catch (Exception error) { failures.Add(error); }
            report.CpuRestorationVerified = failures.Count == 0;
            report.Observations.Add(new("AfterRestoration", null, null, tpm()));
            if (failures.Count != 0) throw new AggregateException("CPU LT restoration failed.", failures);
        }
    }
}
