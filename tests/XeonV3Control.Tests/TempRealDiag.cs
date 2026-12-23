using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TempRealDiag
{
    [TestMethod]
    public void Parse()
    {
        byte[] payload = File.ReadAllBytes(
            @"D:\Experiments\XeonV3Control2\work\boot-diag-payload.bin");
        Assert.IsTrue(IntelEngineBootDiagnostics.TryParse(payload, out string text));
        Assert.IsTrue(text.Contains("Check CPU:", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("S3: configured", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("Undervolt:", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("Ring:", StringComparison.Ordinal));
        File.WriteAllText(@"C:\Users\BBCCA\AppData\Local\Temp\opencode\parsed-diag.txt",
            $"length={payload.Length}\ntextLength={text.Length}\n{text}");
    }
}
