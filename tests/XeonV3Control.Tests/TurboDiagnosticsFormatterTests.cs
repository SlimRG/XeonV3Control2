using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TurboDiagnosticsFormatterTests
{
    [TestMethod]
    public void FormatTextAppendsOkAndErrorCodesInsideDiagnosticText()
    {
        string report = string.Join('\n',
            "TurboBoost Unlock v.39",
            "Check CPU: 000306F2 / 000306F2",
            "S3: configured",
            "Undervolt: failed -> 0x23",
            "Bug FIVR: skipped (OC locked)");
        string formatted = TurboDiagnosticsFormatter.FormatText(report);
        string[] lines = formatted.Split(Environment.NewLine);
        Assert.AreEqual(5, lines.Length);
        Assert.AreEqual("TurboBoost Unlock v.39", lines[0]);
        Assert.AreEqual("Check CPU: 000306F2 / 000306F2 [OK]", lines[1]);
        Assert.AreEqual("S3: configured [OK]", lines[2]);
        Assert.AreEqual("Undervolt: failed -> 0x23 [ERROR 0x23]", lines[3]);
        Assert.AreEqual("Bug FIVR: skipped (OC locked) [ERROR OC locked]", lines[4]);
    }
}
