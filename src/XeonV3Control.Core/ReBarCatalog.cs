namespace XeonV3Control.Core;

public enum ReBarModule { ReBarUefi, NvStrapsReBar }

public sealed record ReBarPackage(ReBarModule Module, string Project, string Version, Guid FileGuid, string ResourceFile);

public static class ReBarCatalog
{
    private const string ResourceFolder = "Firmware.ReBar";

    public static IReadOnlyList<ReBarPackage> Packages { get; } = Array.AsReadOnly<ReBarPackage>(
    [
        new(ReBarModule.ReBarUefi, "xCuri0/ReBarUEFI", "0.3",
            new("a8ee1777-a4f5-4345-9da4-13742084d31e"), "ReBarDxe.ffs"),
        new(ReBarModule.NvStrapsReBar, "terminatorul/NvStrapsReBar", "v0.4",
            new("90d10790-bbfa-404b-873b-5bdb3ada3c56"), "NvStrapsReBar.ffs")
    ]);

    // Official release files have logical state 07. FVs with erase polarity 1 store F8 instead.
    // Pin both complete FFS hashes. A matching GUID, filename or version string alone is insufficient.
    private sealed record Release(ReBarModule Module, string Version, string Original, string Inverted);

    private static readonly Release[] Releases =
    [
        new(ReBarModule.ReBarUefi, "0.1",
            "1F6AB8245F398E73DF8E68ECB60DC48A323300AAC2E875654F9B9D9F774F5A9F",
            "24824D3E775EDD38BCB93F6D4544D26846AE450F99EAF7F06F2F4E7B61977B3E"),
        new(ReBarModule.ReBarUefi, "0.2",
            "EAF8ADE1FBFDBDBC9A1D83D233E817C72A0D6F808A30DBC293EF0511A06FA098",
            "433E372C8F0EA193A45529BE4682588FC7F9464CD500280413BF5E6840F1BACB"),
        new(ReBarModule.ReBarUefi, "0.3",
            "CE45BD4BEEBBC61A1B4F4CE89E79C2E25A0DEDA8530783E3A87C991EB2033A0D",
            "530A0113110B6D67C0365BC682DD4414815EF74E454BF1F89927F1335C966BD3"),
        new(ReBarModule.NvStrapsReBar, "v0.2",
            "11888325F68C65095AE030526E03A88E078D56D702AC844964847F85C71A36F9",
            "E66A41E68FDD2FDF9643C9E5F2587251874C6CC80A37A4FDDE00EAF2C9A27434"),
        new(ReBarModule.NvStrapsReBar, "v0.3",
            "BC05D92B214D663A3B8D637A9F72CA694105151E467E24D18E2B25FBF6ECD3C3",
            "4AA6606C83815355DD3491AF59E3C1E7685C22E5E823A760177EBAC45311DAAC"),
        new(ReBarModule.NvStrapsReBar, "v0.4",
            "65EECF107220C1134D0F748766128B1D0CB2840E55D1F98B8B076CD756DA61B1",
            "DF1790996BB2F6B8C3DE6A701F0780A6318DD91F006AE0D5205AD4A49731A54B")
    ];

    internal static string? Version(ReBarModule module, string sha256) =>
        Releases.SingleOrDefault(r => r.Module == module && (r.Original == sha256 || r.Inverted == sha256))?.Version;

    internal static EmbeddedTurboDriver LoadDriver(ReBarPackage package)
    {
        var driver = new EmbeddedTurboDriver(package.FileGuid, ResourceFolder, package.ResourceFile);
        Release release = Releases.Single(r => r.Module == package.Module && r.Version == package.Version);
        FirmwareMutationFileIo.VerifySha256(driver.TemplateBytes, release.Original, OperationError.UefiDriverUpdateCatalog);
        return driver;
    }

    public static string LicenseText()
    {
        using Stream stream = typeof(ReBarCatalog).Assembly.GetManifestResourceStream(
            EmbeddedResourceNames.File(ResourceFolder, "LICENSE.txt"))
            ?? throw new InvalidDataException(OperationError.UefiDriverUpdateCatalog);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
