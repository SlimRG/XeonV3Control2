sealed class PeciDownstreamPermissionReport
{
    public Dictionary<byte, ulong> Original { get; } = [];
    public Dictionary<byte, ulong> Enabled { get; } = [];
    public bool RestorationVerified { get; set; }
}

static class PeciDownstreamPermissionTransaction
{
    internal static void Run(Func<byte, ulong> read, Action<byte, ulong> write, Action probe,
        PeciDownstreamPermissionReport report)
    {
        var attempted = new List<byte>();
        try
        {
            foreach (byte client in new byte[] { 0x30, 0x31 })
            {
                ulong original = read(client);
                report.Original.Add(client, original);
                if ((original & 1) == 0)
                {
                    attempted.Add(client);
                    write(client, original | 1);
                }
                ulong enabled = read(client);
                if (enabled != (original | 1)) throw new InvalidOperationException("PECI downstream permission readback mismatch.");
                report.Enabled.Add(client, enabled);
            }
            probe();
        }
        finally
        {
            List<Exception> failures = [];
            foreach (byte client in attempted.AsEnumerable().Reverse())
                try
                {
                    write(client, report.Original[client]);
                    if (read(client) != report.Original[client]) throw new InvalidOperationException("PECI permission restoration mismatch.");
                }
                catch (Exception error) { failures.Add(error); }
            report.RestorationVerified = failures.Count == 0;
            if (failures.Count != 0) throw new AggregateException("PECI downstream permissions restoration failed.", failures);
        }
    }
}
