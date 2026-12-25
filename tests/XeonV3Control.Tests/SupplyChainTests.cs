using System.Security.Cryptography;
using XeonV3Control.App.Hardware;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SupplyChainTests
{
    [TestMethod]
    public void BundledThrottleStopDriverMatchesIntegrityManifest()
    {
        string manifestPath = RepositoryTestFiles.Find("third_party", "ThrottleStop", "integrity.json");
        BinaryIntegrityManifest manifest;
        using (var manifestStream = File.OpenRead(manifestPath))
            manifest = BinaryIntegrityManifest.Load(manifestStream);

        string driverPath = RepositoryTestFiles.Find("third_party", "ThrottleStop", manifest.FileName);
        using var driverStream = File.OpenRead(driverPath);
        string actual = Convert.ToHexString(SHA256.HashData(driverStream));
        Assert.AreEqual(manifest.Sha256, actual);
    }

    [TestMethod]
    public void BundledThrottleStopDriverMatchesPinnedSignerAndAuthenticode()
    {
        string driverPath = RepositoryTestFiles.Find("third_party", "ThrottleStop",
            ThrottleStopDriverAuthenticity.Manifest.FileName);
        using var driverStream = File.OpenRead(driverPath);
        ThrottleStopDriverAuthenticity.VerifyLockedFile(driverStream, driverPath);

        byte[] modified = File.ReadAllBytes(driverPath);
        modified[modified.Length / 2] ^= 0xFF;
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ThrottleStopDriverAuthenticity.VerifyBytes(modified));
    }

    [TestMethod]
    public void EmbeddedThrottleStopDriverResourceMatchesPinnedManifest()
    {
        using Stream resource = typeof(ThrottleStopDriverAuthenticity).Assembly.GetManifestResourceStream(
            ThrottleStopDriverAuthenticity.DriverResourceName)
            ?? throw new AssertFailedException("Embedded ThrottleStop driver resource is missing.");
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        byte[] bytes = memory.ToArray();
        ThrottleStopDriverAuthenticity.VerifyBytes(bytes);
        Assert.AreEqual(ThrottleStopDriverAuthenticity.Manifest.Sha256,
            Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [TestMethod]
    public void IntegrityManifestRejectsMalformedJsonAndUnsafeNames()
    {
        foreach (string json in new[]
        {
            "{ not json",
            "null",
            "\"text\"",
            """{"FileName":"..","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"driver. ","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"NUL.sys","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"con.ffs","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"COM1.sys","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"COM¹.sys","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"CONIN$.sys","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"CONOUT$.ffs","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"LPT9.ffs","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}""",
            """{"FileName":"LPT².ffs","Sha256":"0000000000000000000000000000000000000000000000000000000000000000","SignerCertificateSha256":"0000000000000000000000000000000000000000000000000000000000000000"}"""
        })
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
            Assert.ThrowsExactly<InvalidDataException>(() => BinaryIntegrityManifest.Load(stream));
        }
    }

    [TestMethod]
    public void Sha256IdentityRejectsMalformedAndWrongLengthHashes()
    {
        byte[] data = [1, 2, 3];
        string actual = Convert.ToHexString(SHA256.HashData(data));
        Assert.IsTrue(Sha256Identity.Matches(data, actual));
        Assert.IsTrue(Sha256Identity.Matches(data, actual.ToLowerInvariant()));
        Assert.IsFalse(Sha256Identity.Matches(data, new string('0', 64)));
        Assert.IsFalse(Sha256Identity.Matches(data, "00"));
        Assert.IsFalse(Sha256Identity.Matches(data, new string('Z', 64)));
    }

    [TestMethod]
    public void IntegrityManifestRejectsPathTraversalAndMalformedHashes()
    {
        const string invalidManifest = """
            {
              "FileName": "../driver.sys",
              "Sha256": "00",
              "SignerCertificateSha256": "00"
            }
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(invalidManifest));
        Assert.Throws<InvalidDataException>(() => BinaryIntegrityManifest.Load(stream));
    }

}
