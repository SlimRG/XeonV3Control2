using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TurboCompactDiagnosticsTests
{
    private const string RichPayload =
        "XV3D2:AvUHAQQANxHNDnccBQQeD7QA3AAACAD_DxAREhMUFRYAAAEAAAACBgAS8QYEAAAAAAAAAAAAAAAAAAAAAAAAAQEAAAITAAAAAAAAAAAAAN3_EhIAEgAAEhDyBgMAAAAAACIZANj_DwAKAPv_BwACAhACAxMHBk0H0AfiBGfcBeiDYtAH4gRnnCCcOIAggDABABAAAgAgAAMAMAAVBhAhBcl5ExITAAMJCBPyBgMAAAAAACQAAOz_AAAMAAAAAAAAABEAAAAAAAAAAID_B-B___4BAAAAAAAAAAAAAAAAAAAMgICAgPAPfxcPABERFBEBAwwR8QYEAEMAAAAjxP94AMT_w_97AMP_AwMTAgEUCAhnBhQUAMAf-KzRkQE";

    private const string RichExpected =
        "TurboBoost Unlock v0.55 by SlimRG\n" +
        "Check CPU: 000406F1 / 000306F2 / 000306F2 / 000406F1\n" +
        "Check microcode: n/a / 00000000 / 00000000 / 00000043\n" +
        "Check OC Lock: n/a / clear / clear / locked\n" +
        "Check MAX_RATIO: n/a / x34 / x36 / x35\n" +
        "Activate TurboBoost: CPU0 v4 - unlock not applied / CPU1 x34 / CPU2 VCCIN unverified / CPU3 Bug FIVR write failed\n" +
        "S3: configured\n" +
        "Undervolt: skipped (socket profile mismatch)\n" +
        "Bug FIVR: CPU1 set 1825 mV (0x74D) / CPU3 mailbox busy\n" +
        "Ring: CPU0 n/a / PL1 0 W / PL2 0 W | CPU1 x28 / PL1 2000 W / PL2 2500 W | CPU2 x127 / PL1 0 W / PL2 4095 W | CPU3 n/a / PL1 5140 W / PL2 0 W\n" +
        "RAM: CL=15 tRCD=16 tRP=17 tRAS=18 tRFC=19 tWR=20 CMD=21 REF=22\n" +
        "Setup: source UEFI, enabled, undervolt per-socket, socket profile mismatch, UV report on\n" +
        "Setup limits: VCCIN 1825 mV (0x74D), BugFIVR on, PL1 180 W, PL2 220 W, mask 3, tau 28, IccMax 2048, RAPL exponent 0\n" +
        "Setup policy: C1e disable (2), PowerCtl 1, EPB 5, Workload 4, TStates enable (2), PowerTechnology custom (3), PerfPLimit disable (1), FivrEfficiency disable (1), SA 15 mV\n" +
        "S3 diag: armed\n" +
        "CPU0 checks: package 2, processor 6, cores 0, uvPackage 0x12, signature 000406F1, microcode n/a, ratio n/a, OC lock n/a\n" +
        "CPU0 stages: activate UnsupportedCpu, apply NotRun, restore NotRun, FIVR NotRun\n" +
        "CPU0 offsets: requested Core 0 mV, Cache 0 mV, SA 0 mV; changed Core no, Cache no, SA no, FIVR no; previous Core 0 mV (0 ticks), Cache 0 mV (0 ticks), SA 0 mV (0 ticks)\n" +
        "CPU0 UV: status busy-before, domain Cache (1), command 0x00, completion 0x00\n" +
        "CPU0 FIVR: status busy-after, command 0x13, completion 0x00, detail 0x00, BugFIVR off, VCCIN not set (0x000), SVID attempted no, reset requested no, changed no, previous n/a\n" +
        "CPU0 power: ratio changed no, PL1 0 W (raw 0), PL2 0 W (raw 0), tau 0, PL1 enabled no, PL2 enabled no, RAPL locked no, RAPL changed no\n" +
        "CPU0 power change: previous PL1 0 W (raw 0), previous PL2 0 W (raw 0); target PL1 0 W (raw 0), target PL2 0 W (raw 0)\n" +
        "CPU0 ring: changed no, uncore 0x0, target 0x0 (x0)\n" +
        "CPU0 icc: changed no, previous 0x0, target 0x0\n" +
        "CPU0 policy: C1e changed no, previous 0x00, target 0x00; A01 changed no, previous 0x0, target 0x0; EPB changed no, previous 0x0\n" +
        "CPU1 checks: package 0, processor 0, cores 18, uvPackage 0x10, signature 000306F2, microcode 00000000, ratio x34, OC lock clear\n" +
        "CPU1 stages: activate Applied, apply Applied, restore NotRun, FIVR Applied\n" +
        "CPU1 offsets: requested Core +25 mV, Cache -40 mV, SA +15 mV; changed Core yes, Cache yes, SA no, FIVR yes; previous Core +10 mV (+10 ticks), Cache -5 mV (-5 ticks), SA +7 mV (+7 ticks)\n" +
        "CPU1 UV: status busy-after, domain Cache (2), command 0x10, completion 0x02\n" +
        "CPU1 FIVR: status rejected, command 0x13, completion 0x07, detail 0x06, BugFIVR on, VCCIN 1825 mV (0x74D), SVID attempted yes, reset requested yes, changed yes, previous 0x00100001 / 0x00200002 / 0x00300003\n" +
        "CPU1 power: ratio changed yes, PL1 2000 W (raw 2000), PL2 2500 W (raw 2500), tau 28, PL1 enabled yes, PL2 enabled yes, RAPL locked no, RAPL changed yes\n" +
        "CPU1 power change: previous PL1 1500 W (raw 1500), previous PL2 2000 W (raw 2000); target PL1 2000 W (raw 2000), target PL2 2500 W (raw 2500)\n" +
        "CPU1 ring: changed yes, uncore 0x101C, target 0x1C1C (x28)\n" +
        "CPU1 icc: changed yes, previous 0x1000, target 0x1800\n" +
        "CPU1 policy: C1e changed yes, previous 0x15, target 0x06; A01 changed yes, previous 0x10, target 0x21; EPB changed yes, previous 0x5\n" +
        "CPU2 checks: package 3, processor 9, cores 8, uvPackage 0x13, signature 000306F2, microcode 00000000, ratio x36, OC lock clear\n" +
        "CPU2 stages: activate Restored, apply Applied, restore Restored, FIVR NotRun\n" +
        "CPU2 offsets: requested Core 0 mV, Cache -20 mV, SA 0 mV; changed Core yes, Cache no, SA no, FIVR yes; previous Core +12 mV (+12 ticks), Cache 0 mV (0 ticks), SA 0 mV (0 ticks)\n" +
        "CPU2 UV: status ok, domain Core (0), command 0x11, completion 0x00\n" +
        "CPU2 FIVR: status ok, command 0x00, completion 0x00, detail 0x00, BugFIVR off, VCCIN not set (0x000), SVID attempted yes, reset requested no, changed yes, previous 0x00000000 / 0x00000000 / 0x00000000\n" +
        "CPU2 power: ratio changed yes, PL1 0 W (raw 0), PL2 4095 W (raw 4095), tau 0, PL1 enabled yes, PL2 enabled yes, RAPL locked yes, RAPL changed no\n" +
        "CPU2 power change: previous PL1 0 W (raw 0), previous PL2 4095 W (raw 4095); target PL1 0 W (raw 0), target PL2 4095 W (raw 4095)\n" +
        "CPU2 ring: changed yes, uncore 0x7F, target 0x7F7F (x127)\n" +
        "CPU2 icc: changed no, previous 0x0, target 0x0\n" +
        "CPU2 policy: C1e changed yes, previous 0x00, target 0x0C; A01 changed yes, previous 0x7F00000000, target 0x7F; EPB changed yes, previous 0x17\n" +
        "CPU3 checks: package 1, processor 3, cores 12, uvPackage 0x11, signature 000406F1, microcode 00000043, ratio x35, OC lock locked\n" +
        "CPU3 stages: activate FivrWriteFailed, apply FivrWriteFailed, restore RestoreFailed, FIVR FivrWriteFailed\n" +
        "CPU3 offsets: requested Core -60 mV, Cache +120 mV, SA -60 mV; changed Core no, Cache no, SA no, FIVR no; previous Core -60 mV (-61 ticks), Cache +120 mV (+123 ticks), SA -60 mV (-61 ticks)\n" +
        "CPU3 UV: status rejected, domain SA (3), command 0x13, completion 0x02\n" +
        "CPU3 FIVR: status busy-before, command 0x14, completion 0x08, detail 0x08, BugFIVR on, VCCIN 1601 mV (0x667), SVID attempted yes, reset requested no, changed no, previous n/a\n" +
        "CPU3 power: ratio changed no, PL1 5140 W (raw 5140), PL2 0 W (raw 0), tau 127, PL1 enabled no, PL2 enabled no, RAPL locked no, RAPL changed no\n" +
        "CPU3 power change: previous PL1 5140 W (raw 5140), previous PL2 0 W (raw 0); target PL1 5140 W (raw 5140), target PL2 0 W (raw 0)\n" +
        "CPU3 ring: changed no, uncore 0x0, target 0x0 (x0)\n" +
        "CPU3 icc: changed no, previous 0x12345678, target 0x0\n" +
        "CPU3 policy: C1e changed no, previous 0x00, target 0x00; A01 changed no, previous 0x0, target 0x0; EPB changed no, previous 0x0";

    private const string DisabledPayload = "XV3D2:AiIBAAAANwgSAHAAAQMdAPoALAEAAAA";
    private const string UnknownPayload = "XV3D2:AiIBAAAAN_8OY3VzdG9tIGZhaWx1cmX_CWN1c3RvbSBzMwBwAAEDHQD6ACwBAAAA";

    [TestMethod]
    public void CompactPayloadExpandsToCompleteReadableReport()
    {
        Assert.IsTrue(TurboCompactDiagnostics.TryExpand(RichPayload, out string expanded));
        Assert.AreEqual(RichExpected, expanded);

        // The fields that used to be missing are present and readable.
        StringAssert.Contains(expanded, "Setup: source UEFI, enabled, undervolt per-socket, socket profile mismatch, UV report on");
        StringAssert.Contains(expanded, "Setup limits: VCCIN 1825 mV (0x74D), BugFIVR on, PL1 180 W, PL2 220 W, mask 3, tau 28, IccMax 2048, RAPL exponent 0");
        StringAssert.Contains(expanded, "Setup policy: C1e disable (2), PowerCtl 1, EPB 5, Workload 4, TStates enable (2), PowerTechnology custom (3), PerfPLimit disable (1), FivrEfficiency disable (1), SA 15 mV");
        StringAssert.Contains(expanded, "S3 diag: armed");
        StringAssert.Contains(expanded, "RAM: CL=15 tRCD=16 tRP=17 tRAS=18 tRFC=19 tWR=20 CMD=21 REF=22");
        StringAssert.Contains(expanded, "CPU1 FIVR: status rejected, command 0x13, completion 0x07, detail 0x06, BugFIVR on, VCCIN 1825 mV (0x74D), SVID attempted yes, reset requested yes, changed yes, previous 0x00100001 / 0x00200002 / 0x00300003");
        StringAssert.Contains(expanded, "CPU1 power: ratio changed yes, PL1 2000 W (raw 2000), PL2 2500 W (raw 2500), tau 28, PL1 enabled yes, PL2 enabled yes, RAPL locked no, RAPL changed yes");
        StringAssert.Contains(expanded, "CPU1 ring: changed yes, uncore 0x101C, target 0x1C1C (x28)");
    }

    [TestMethod]
    public void DisabledAndUnknownTokenPayloadsExpandWithErrors()
    {
        Assert.IsTrue(TurboCompactDiagnostics.TryExpand(DisabledPayload, out string disabled));
        string[] disabledLines = disabled.Split('\n');
        Assert.AreEqual(11, disabledLines.Length);
        Assert.AreEqual("TurboBoost Unlock v0.55 by SlimRG", disabledLines[0]);
        Assert.AreEqual("Check CPU: n/a", disabledLines[1]);
        Assert.AreEqual("Activate TurboBoost: disabled", disabledLines[5]);
        Assert.AreEqual("S3: skipped", disabledLines[6]);
        Assert.AreEqual("Setup: source BIOS image, enabled, undervolt image, socket profile match, UV report off", disabledLines[7]);
        Assert.AreEqual("S3 diag: not armed", disabledLines[10]);

        Assert.IsTrue(TurboCompactDiagnostics.TryExpand(UnknownPayload, out string unknown));
        StringAssert.Contains(unknown, "Activate TurboBoost: custom failure");
        StringAssert.Contains(unknown, "S3: custom s3");
        StringAssert.Contains(unknown, "Setup: source BIOS image, enabled, undervolt image, socket profile match, UV report off");
        Assert.IsFalse(unknown.Contains("CPU0 checks:", StringComparison.Ordinal));
    }

    [TestMethod]
    public void CompactPayloadFormatsStatusesAndKeepsDetailsNeutral()
    {
        string formatted = TurboDiagnosticsFormatter.FormatText(RichPayload);
        string[] lines = formatted.Split(Environment.NewLine);
        Assert.IsTrue(lines.Contains("S3: configured [OK]"));
        string activate = lines.Single(line => line.StartsWith("Activate TurboBoost:", StringComparison.Ordinal));
        Assert.IsTrue(activate.EndsWith("[ERROR Bug FIVR write failed]", StringComparison.Ordinal), activate);
        string power = lines.Single(line => line.StartsWith("CPU1 power:", StringComparison.Ordinal));
        Assert.IsFalse(power.Contains('[', StringComparison.Ordinal));
        Assert.IsTrue(power.StartsWith("CPU1 power: ratio changed yes,", StringComparison.Ordinal));
        string setup = lines.Single(line => line.StartsWith("Setup limits:", StringComparison.Ordinal));
        Assert.IsFalse(setup.Contains('[', StringComparison.Ordinal));
    }

    [TestMethod]
    public void MalformedOrTruncatedCompactPayloadsAreRejectedAndHandled()
    {
        Assert.IsFalse(TurboCompactDiagnostics.LooksCompact("TurboBoost Unlock v0.54 by SlimRG\nCheck CPU: 000306F2"));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand("TurboBoost Unlock v0.54 by SlimRG\nCheck CPU: 000306F2", out _));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand("plain report", out _));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand("XV3D3:AAAA", out _));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand("XV3D2:", out _));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand("XV3D2:A", out _));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(RichPayload + "=", out _));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(RichPayload.Replace('-', '+'), out _));
        for (int length = TurboCompactDiagnostics.Prefix.Length; length < RichPayload.Length; length++)
        {
            Assert.IsFalse(TurboCompactDiagnostics.TryExpand(RichPayload[..length], out _),
                $"Truncated payload of length {length} was accepted.");
        }

        byte[] binary = DecodePayload(RichPayload);
        Assert.IsTrue(TurboCompactDiagnostics.TryExpand(EncodePayload(binary), out _));
        binary[0] = 3; // unknown binary format
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(EncodePayload(binary), out _));
        binary = DecodePayload(RichPayload);
        binary[2] |= 0x80; // reserved flags2 bit
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(EncodePayload(binary), out _));
        binary = DecodePayload(RichPayload);
        binary[4] = 5; // too many sockets
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(EncodePayload(binary), out _));
        binary = DecodePayload(RichPayload);
        byte[] trailing = [.. binary, 0];
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(EncodePayload(trailing), out _));

        Assert.AreEqual(
            TurboCompactDiagnostics.InvalidLine + " [ERROR invalid compact payload]",
            TurboDiagnosticsFormatter.FormatText("XV3D2:AAAA"));
        IReadOnlyList<TurboDiagnosticLine> formatted = TurboDiagnosticsFormatter.Format("XV3D2:AAAA");
        Assert.AreEqual(1, formatted.Count);
        Assert.AreEqual(TurboDiagnosticStatus.Error, formatted[0].Status);
        Assert.AreEqual(TurboCompactDiagnostics.InvalidCode, formatted[0].ErrorCode);
    }

    [TestMethod]
    public void LegacyVerboseDiagnosticTextIsStillAcceptedUnchanged()
    {
        string report = string.Join('\n',
            "TurboBoost Unlock v0.39",
            "Check CPU: 000306F2 / 000306F2",
            "S3: configured",
            "Undervolt: failed -> 0x23",
            "Bug FIVR: skipped (OC locked)");
        Assert.IsFalse(TurboCompactDiagnostics.LooksCompact(report));
        Assert.IsFalse(TurboCompactDiagnostics.TryExpand(report, out _));
        string[] lines = TurboDiagnosticsFormatter.FormatText(report).Split(Environment.NewLine);
        Assert.AreEqual("TurboBoost Unlock v0.39", lines[0]);
        Assert.AreEqual("Check CPU: 000306F2 / 000306F2 [OK]", lines[1]);
        Assert.AreEqual("S3: configured [OK]", lines[2]);
        Assert.AreEqual("Undervolt: failed -> 0x23 [ERROR 0x23]", lines[3]);
        Assert.AreEqual("Bug FIVR: skipped (OC locked) [ERROR OC locked]", lines[4]);
    }

    private static byte[] DecodePayload(string payload)
    {
        string text = payload[TurboCompactDiagnostics.Prefix.Length..].Replace('-', '+').Replace('_', '/');
        text = (text.Length % 4) switch
        {
            2 => text + "==",
            3 => text + "=",
            _ => text
        };
        return Convert.FromBase64String(text);
    }

    private static string EncodePayload(byte[] binary)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var text = new StringBuilder(TurboCompactDiagnostics.Prefix);
        for (int i = 0; i < binary.Length; i += 3)
        {
            uint first = binary[i];
            uint second = i + 1 < binary.Length ? binary[i + 1] : 0u;
            uint third = i + 2 < binary.Length ? binary[i + 2] : 0u;
            uint triple = (first << 16) | (second << 8) | third;
            text.Append(alphabet[(int)((triple >> 18) & 63)]);
            text.Append(alphabet[(int)((triple >> 12) & 63)]);
            if (i + 1 < binary.Length) text.Append(alphabet[(int)((triple >> 6) & 63)]);
            if (i + 2 < binary.Length) text.Append(alphabet[(int)(triple & 63)]);
        }
        return text.ToString();
    }
}
