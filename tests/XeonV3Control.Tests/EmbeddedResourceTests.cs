using System.Reflection;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class EmbeddedResourceTests
{
    [TestMethod]
    public void ResourceNamesUseCoreNamespaceAndRejectUnsafeFragments()
    {
        Assert.AreEqual("XeonV3Control.Core.Firmware.", EmbeddedResourceNames.FolderPrefix("Firmware"));
        Assert.AreEqual("XeonV3Control.Core.Firmware.TurboUnlock.XeonV3TurboUnlock.ffs",
            EmbeddedResourceNames.File("Firmware.TurboUnlock", "XeonV3TurboUnlock.ffs"));

        foreach (string invalid in new[]
        {
            "", " ", "Firmware.", ".Firmware", "Firmware..Unlock", "Firmware/Unlock",
            "Firmware\\Unlock", "Firmware .Unlock", "Firmware\nUnlock"
        })
        {
            Assert.Throws<ArgumentException>(() => EmbeddedResourceNames.FolderPrefix(invalid), invalid);
        }

        foreach (string invalid in new[]
        {
            "", " ", ".", "..", "../x.ffs", "a/b.ffs", "a\\b.ffs", "x .ffs", "x\n.ffs"
        })
        {
            Assert.Throws<ArgumentException>(() => EmbeddedResourceNames.File("Firmware", invalid), invalid);
        }
    }

    [TestMethod]
    public void EveryCoreFirmwareFileIsEmbeddedUnderItsCanonicalResourceName()
    {
        string coreProject = RepositoryTestFiles.Find("src", "XeonV3Control.Core", "XeonV3Control.Core.csproj");
        string firmwareRoot = Path.Combine(Path.GetDirectoryName(coreProject)!, "Firmware");
        Assembly assembly = typeof(EmbeddedResourceNames).Assembly;

        (string Name, string File)[] expected = Directory.EnumerateFiles(firmwareRoot, "*", SearchOption.AllDirectories)
            .Select(file =>
            {
                string relative = Path.GetRelativePath(firmwareRoot, file);
                string[] parts = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
                string folder = parts.Length == 1 ? "Firmware" : "Firmware." + string.Join('.', parts[..^1]);
                return (Name: EmbeddedResourceNames.File(folder, parts[^1]), File: file);
            })
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();
        string[] actual = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("XeonV3Control.Core.Firmware.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(expected.Select(item => item.Name).ToArray(), actual);
        foreach ((string name, string file) in expected)
        {
            using Stream? resource = assembly.GetManifestResourceStream(name);
            Assert.IsNotNull(resource, name);
            using var copy = new MemoryStream();
            resource.CopyTo(copy);
            CollectionAssert.AreEqual(File.ReadAllBytes(file), copy.ToArray(), name);
        }
    }

    [TestMethod]
    public void PinnedVendorFirmwareResourcesAreLoadable()
    {
        foreach (ReBarPackage package in ReBarCatalog.Packages)
        {
            byte[] bytes = ReBarCatalog.LoadDriver(package).TemplateBytes;
            Assert.IsGreaterThan(0, bytes.Length, package.ResourceFile);
        }

        Assert.AreEqual("9AE78E96A20D5A95EA616C51B2A4CF93CFE42FAA13FB94F19F3982D2AEAC8872",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                X99UefiDriverUpdateCatalog.LoadCandidate("intel-rst-14.8.0.2377"))));
        Assert.AreEqual("975764C0A94A14DD476A53CEF2B999555CD49E43FDC4B29D1AB153577F215CB7",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                X99UefiDriverUpdateCatalog.LoadCandidate("intel-rste-5.5.5.1005"))));
        Assert.IsGreaterThan(0, TpmBiosRepairPlanner.LoadEngineDonor().Length);

        byte[] nvme = NvmeCatalog.LoadTemplate();
        Assert.AreEqual(NvmeCatalog.ExpectedSize, nvme.Length);
        Assert.AreEqual(NvmeCatalog.ExpectedSha256,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(nvme)));
        Assert.AreEqual("33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E",
            NvmeCatalog.ExpectedSha256);
        StringAssert.Contains(NvmeCatalog.LicenseText(), "BSD-2-Clause-Patent");
    }
}
