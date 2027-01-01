using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class SecureBootTests
{
    private const string LegacyX99Fixture = "8DPV11.bin";

    [TestMethod]
    [DataRow("8DPV11_nalex_upt.bin")]
    [DataRow("jg_x99m_gaming_d4_ser8989_unlock.bin")]
    public async Task SecureBootUpdatePreservesForeignTurboUnlockBytes(string fixture)
    {
        byte[] source = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "TurboUnlock", "ForeignCleanup", fixture));
        BiosImage before = BiosImageLoader.Analyze(source);
        TurboBoostUnlockModule original = before.TurboBoostUnlock.ForeignUnlockModules.Single();

        byte[] updated = SecureBootImageUpdater.Update(source);
        BiosImage after = BiosImageLoader.Analyze(updated);
        TurboBoostUnlockModule retained = after.TurboBoostUnlock.ForeignUnlockModules.Single();

        Assert.AreNotEqual(before.Sha256, after.Sha256, "The fixture must exercise an actual Secure Boot update.");
        Assert.AreEqual(original.FileGuid, retained.FileGuid);
        Assert.AreEqual(original.FfsSha256, retained.FfsSha256);
        Assert.IsTrue(source.AsSpan((int)original.FileOffset, original.FileSize)
            .SequenceEqual(updated.AsSpan((int)retained.FileOffset, retained.FileSize)));
    }

    [TestMethod]
    public void DbxUpdateRequiresPinnedSizeHashAndValidAuthenticationStructure()
    {
        byte[] list = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType, SHA256.HashSizeInBytes, 2);
        byte[] authenticated = BuildAuthenticatedDbx(list);
        string hash = Convert.ToHexString(SHA256.HashData(authenticated));

        SecureBootDbxUpdate update = SecureBootDbxUpdate.Load(authenticated, authenticated.Length, hash);
        Assert.AreEqual(2, update.EntryCounts[EfiSignatureDatabaseSpecification.Sha256SignatureType]);
        _ = SecureBootDbxUpdate.Load(authenticated, authenticated.Length, hash.ToLowerInvariant());
        Assert.ThrowsExactly<InvalidDataException>(() => SecureBootDbxUpdate.Load(authenticated, authenticated.Length - 1, hash));
        Assert.ThrowsExactly<InvalidDataException>(() => SecureBootDbxUpdate.Load(authenticated, authenticated.Length, new string('0', 64)));
        Assert.ThrowsExactly<InvalidDataException>(() => SecureBootDbxUpdate.Load(authenticated, authenticated.Length, "00"));
        Assert.ThrowsExactly<InvalidDataException>(() => SecureBootDbxUpdate.Load(authenticated, authenticated.Length, new string('Z', 64)));
        Assert.ThrowsExactly<InvalidDataException>(() => SecureBootDbxUpdate.Load(authenticated));

        byte[] badLength = authenticated.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badLength.AsSpan(EfiSignatureDatabaseSpecification.AuthenticationTimeBytes), uint.MaxValue);
        byte[] badType = authenticated.ToArray();
        badType[EfiSignatureDatabaseSpecification.AuthenticationCertificateTypeOffset] ^= 1;
        byte[] badList = BuildAuthenticatedDbx(list[..^1]);
        foreach (byte[] malformed in new[] { badLength, badType, badList })
        {
            Assert.ThrowsExactly<InvalidDataException>(() => SecureBootDbxUpdate.Load(malformed, malformed.Length,
                Convert.ToHexString(SHA256.HashData(malformed))));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DbxUpdatePreservesOemEntriesAndOtherStoresAndIsIdempotent(bool authenticatedStore)
    {
        Guid sha256 = EfiSignatureDatabaseSpecification.Sha256SignatureType;
        byte[] oem = BuildSignatureList(sha256, SHA256.HashSizeInBytes, 1);
        oem[^1] = 0x42;
        byte[] duplicate = oem.ToArray();
        duplicate[EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes] = 0xf0; // Different owner.
        byte[] added = oem.ToArray();
        added[^1] = 0x73;
        byte[] unknown = BuildSignatureList(new Guid("11111111-2222-3333-4444-555555555555"), 12, 1);
        unknown[^1] = 0xa5;
        byte[] repeated = BuildSignatureList(sha256, SHA256.HashSizeInBytes, 2);
        int entrySize = EfiSignatureDatabaseSpecification.SignatureOwnerBytes + SHA256.HashSizeInBytes;
        added.AsSpan(EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes).CopyTo(
            repeated.AsSpan(EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes));
        added.AsSpan(EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes).CopyTo(
            repeated.AsSpan(EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes + entrySize));
        byte[] authenticated = BuildAuthenticatedDbx(duplicate, repeated, added);
        SecureBootDbxUpdate update = SecureBootDbxUpdate.Load(authenticated, authenticated.Length,
            Convert.ToHexString(SHA256.HashData(authenticated)));

        byte[] pk = BuildSignatureDatabaseFile(AmiSecureBootSpecification.PlatformKeyFile, oem);
        byte[] kek = BuildSignatureDatabaseFile(AmiSecureBootSpecification.KekFile, oem);
        byte[] db = BuildSignatureDatabaseFile(AmiSecureBootSpecification.DbFile, oem);
        byte[] dbx = authenticatedStore ? BuildDbxFile(BuildAuthenticatedDbx(oem, unknown)) : BuildDbxFile(oem, unknown);
        byte[] image = BuildDbxMutationImage(dbx, pk, kek, db);
        byte[] original = image.ToArray();
        byte[] updated = SecureBootImageUpdater.UpdateDbx(image, update);
        CollectionAssert.AreEqual(original, image);
        SecureBootReport report = SecureBootInspector.Inspect(updated);
        Assert.IsTrue(report.DbxFound);
        Assert.IsFalse(report.Incomplete);
        Assert.AreEqual(2, report.DbxSha256Count);
        Assert.AreEqual(1, report.DbxUnknownCount);
        var (dbxOffset, _) = FindActiveFfsFile(updated, AmiSecureBootSpecification.DbxFile);
        byte[] expectedDbx = authenticatedStore
            ? BuildDbxFile(BuildAuthenticatedDbx(oem, unknown, added))
            : BuildDbxFile(oem, unknown, added);
        CollectionAssert.AreEqual(expectedDbx, updated.AsSpan(dbxOffset, expectedDbx.Length).ToArray());
        foreach (byte[] store in new[] { pk, kek, db })
        {
            var (offset, _) = FindActiveFfsFile(updated, new Guid(store.AsSpan(0, 16)));
            CollectionAssert.AreEqual(store, updated.AsSpan(offset, store.Length).ToArray());
        }
        CollectionAssert.AreEqual(updated, SecureBootImageUpdater.UpdateDbx(updated, update));
    }

    [TestMethod]
    public void PinnedMicrosoftDbxUpdateLoadsWhenAvailable()
    {
        string? path = null;
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            string candidate = Path.Combine(folder.FullName, "work", "dbx", "DBXUpdate.bin");
            if (File.Exists(candidate))
            {
                path = candidate;
                break;
            }
        }
        if (path is null)
        {
            Assert.Inconclusive("Optional work/dbx/DBXUpdate.bin is absent.");
            return;
        }

        byte[] data = File.ReadAllBytes(path);
        SecureBootDbxUpdate update = SecureBootDbxUpdate.Load(data);
        Assert.HasCount(1, update.EntryCounts);
        Assert.AreEqual(443, update.EntryCounts[EfiSignatureDatabaseSpecification.Sha256SignatureType]);

        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        byte[] updated = SecureBootImageUpdater.UpdateDbx(image, data);
        SecureBootReport report = SecureBootInspector.Inspect(updated);
        Assert.IsTrue(report.DbxFound);
        Assert.IsFalse(report.Incomplete);
        Assert.AreEqual(493, report.DbxSha256Count);
        CollectionAssert.AreEqual(updated, SecureBootImageUpdater.UpdateDbx(updated, data));
    }

    [TestMethod]
    public void InspectorCountsDbxEntriesInLegacyX99Image()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));

        SecureBootReport report = SecureBootInspector.Inspect(image);

        Assert.IsTrue(report.DbxFound);
        Assert.AreEqual(77, report.DbxSha256Count);
        Assert.AreEqual(0, report.DbxX509Count);
        Assert.AreEqual(0, report.DbxSha1Count);
        Assert.AreEqual(0, report.DbxUnknownCount);
        Assert.IsFalse(report.Incomplete);
    }

    [TestMethod]
    public void InspectorCountsMixedDbxEntriesWithoutTrustingRevokedCertificates()
    {
        BundledCertificate revoked = SecureBootInspector.Catalog.First(certificate => certificate.Modern);
        byte[] image = BuildDbxFile(
            BuildX509SignatureList(SecureBootInspector.CertificateBytes(revoked)),
            BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType, SHA256.HashSizeInBytes, 2),
            BuildSignatureList(EfiSignatureDatabaseSpecification.Sha1SignatureType, SHA1.HashSizeInBytes, 3),
            BuildSignatureList(new Guid("11111111-2222-3333-4444-555555555555"), 12, 4));

        SecureBootReport report = SecureBootInspector.Inspect(image);

        Assert.IsTrue(report.DbxFound);
        Assert.AreEqual(1, report.DbxX509Count);
        Assert.AreEqual(2, report.DbxSha256Count);
        Assert.AreEqual(3, report.DbxSha1Count);
        Assert.AreEqual(4, report.DbxUnknownCount);
        Assert.HasCount(0, report.Certificates);
        CollectionAssert.Contains(report.Missing2023.ToArray(), revoked);
        Assert.IsFalse(report.Incomplete);
    }

    [TestMethod]
    public void InspectorRejectsMalformedDbxHashListAndEntryBudgetOverflow()
    {
        byte[] wrongSize = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType, SHA1.HashSizeInBytes, 1);
        byte[] truncated = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha1SignatureType, SHA1.HashSizeInBytes, 1)[..^1];
        byte[] oversized = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType,
            SHA256.HashSizeInBytes, SecureBootInspectionPolicy.MaximumCertificateEntries + 1);

        foreach (byte[] list in new[] { wrongSize, truncated, oversized })
        {
            SecureBootReport report = SecureBootInspector.Inspect(BuildDbxFile(list));

            Assert.IsTrue(report.DbxFound);
            Assert.IsTrue(report.Incomplete);
            Assert.AreEqual(0, report.DbxSha256Count);
            Assert.AreEqual(0, report.DbxSha1Count);
        }
    }

    [TestMethod]
    public void InspectorDetectsUnknownSignatureDatabaseFilesInSecureBootVolume()
    {
        Guid unknownFile = new("11111111-2222-3333-4444-555555555555");
        Guid malformedFile = new("22222222-3333-4444-5555-666666666666");
        byte[] sha256 = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType, SHA256.HashSizeInBytes, 1);
        byte[] malformed = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType, SHA1.HashSizeInBytes, 1);
        byte[] image = BuildDatabaseVolume(
            BuildSignatureDatabaseFile(AmiSecureBootSpecification.PlatformKeyFile, sha256),
            BuildSignatureDatabaseFile(AmiSecureBootSpecification.KekFile, sha256),
            BuildSignatureDatabaseFile(AmiSecureBootSpecification.DbFile, sha256),
            BuildDbxFile(sha256),
            BuildSignatureDatabaseFile(unknownFile, sha256),
            BuildSignatureDatabaseFile(malformedFile, malformed));
        byte[] original = image.ToArray();

        SecureBootReport report = SecureBootInspector.Inspect(image);

        Assert.HasCount(1, report.UnknownSignatureDatabases);
        Assert.AreEqual(unknownFile, report.UnknownSignatureDatabases[0].File);
        CollectionAssert.AreEqual(new[] { "SHA256" }, report.UnknownSignatureDatabases[0].Types.ToArray());
        Assert.AreEqual(1, report.DbxSha256Count);
        Assert.IsFalse(report.Incomplete);
        CollectionAssert.AreEqual(original, image);

        byte[] unrelatedVolume = BuildDatabaseVolume(BuildSignatureDatabaseFile(unknownFile, sha256));
        Assert.HasCount(0, SecureBootInspector.Inspect(unrelatedVolume).UnknownSignatureDatabases);
    }

    [TestMethod]
    public void InspectorAttributesCompressedDatabaseToUnknownFile()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        var (offset, _) = FindActiveFfsFile(image, AmiSecureBootSpecification.DbxFile);
        int size = ReadU24(image, offset + AmiSecureBootSpecification.FfsSizeOffset);
        byte[] file = image.AsSpan(offset, size).ToArray();
        Guid unknownFile = new("33333333-4444-5555-6666-777777777777");
        unknownFile.TryWriteBytes(file);
        FixSyntheticHeaderChecksum(file, AmiSecureBootSpecification.FfsFileHeaderBytes);
        byte[] sha256 = BuildSignatureList(EfiSignatureDatabaseSpecification.Sha256SignatureType, SHA256.HashSizeInBytes, 1);
        byte[] volume = BuildDatabaseVolume(BuildDbxFile(sha256), file);

        SecureBootReport report = SecureBootInspector.Inspect(volume);

        Assert.HasCount(1, report.UnknownSignatureDatabases);
        Assert.AreEqual(unknownFile, report.UnknownSignatureDatabases[0].File);
        CollectionAssert.AreEqual(new[] { "SHA256" }, report.UnknownSignatureDatabases[0].Types.ToArray());
        Assert.AreEqual(1, report.DbxSha256Count);
        Assert.IsFalse(report.Incomplete);
    }

    [TestMethod]
    public async Task FileUpdateRejectsAChangedSourceBeforeWritingOutput()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(directory.FullName, "source.bin");
            string destination = Path.Combine(directory.FullName, "updated.bin");
            File.Copy(FindFixture(LegacyX99Fixture), source);
            BiosImage image = await BiosImageLoader.LoadValidatedAsync(source);

            using (var stream = File.Open(source, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Position = stream.Length - 1;
                int lastByte = stream.ReadByte();
                stream.Position--;
                stream.WriteByte((byte)(lastByte ^ 1));
            }

            IOException error = await Assert.ThrowsAsync<IOException>(() =>
                SecureBootImageUpdater.UpdateFileAsync(image, destination));
            Assert.AreEqual(OperationError.OutputVerification, error.Message);
            Assert.AreEqual(1, directory.GetFiles().Length);
            Assert.IsFalse(File.Exists(destination));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void Microsoft2023ThirdPartyCertificatesRequireExistingDbTrust()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        SecureBootReport db = SecureBootInspector.Inspect(ReadActiveFfsFile(image, AmiSecureBootSpecification.DbFile));
        CollectionAssert.AreEquivalent(
            new[] { "microsoft-uefi-ca-2023.der", "microsoft-option-rom-uefi-ca-2023.der", "windows-uefi-ca-2023.der" },
            SecureBootImageUpdater.ExpectedDbCertificates(db).Select(certificate => certificate.File).ToArray());

        const string windowsProductionPca2011 = "E8E95F0733A55E8BAD7BE0A1413EE23C51FCEA64B3C8FA6A786935FDDCC71961";
        SecureBootReport windowsOnly = db with
        {
            Certificates = db.Certificates.Where(certificate => certificate.Sha256 == windowsProductionPca2011).ToArray()
        };
        Assert.HasCount(1, windowsOnly.Certificates);
        CollectionAssert.AreEqual(
            new[] { "windows-uefi-ca-2023.der" },
            SecureBootImageUpdater.ExpectedDbCertificates(windowsOnly).Select(certificate => certificate.File).ToArray());
    }

    [TestMethod]
    public void OldX99ImageAddsMicrosoft2023AndKeepsExistingMicrosoft2011DbCertificates()
    {
        byte[] original = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        BiosImage parsed = BiosImageLoader.Analyze(original);
        BiosImageLoader.EnsureValidBiosImage(parsed);
        Assert.IsTrue(parsed.ManagedSecureBoot!.HasRemovableLegacyCertificates);
        Assert.AreEqual(ImageKind.IntelSpiImage, parsed.Kind);
        Assert.IsTrue(parsed.Regions.Any(region => region.Kind == FlashRegionKind.BIOS && region.WithinImage));

        SecureBootReport before = SecureBootInspector.Inspect(original);
        CollectionAssert.AreEquivalent(SecureBootInspector.Catalog.Select(c => c.Sha256).ToArray(),
            before.Missing2023.Select(c => c.Sha256).ToArray());

        byte[] updated = SecureBootImageUpdater.Update(original);
        SecureBootReport after = SecureBootInspector.Inspect(updated);
        BiosImage updatedImage = BiosImageLoader.Analyze(updated);
        BiosImageLoader.EnsureValidBiosImage(updatedImage);
        Assert.AreEqual(original.Length, updated.Length);
        Assert.AreEqual(0, after.Missing2023.Count);
        Assert.AreEqual(0, after.InvalidCertificateCount);
        Assert.IsTrue(after.DbxFound);
        Assert.AreEqual(before.DbxSha256Count, after.DbxSha256Count);
        Assert.IsTrue(after.HasLegacy);
        Assert.IsFalse(after.HasTestKey);
        Assert.IsFalse(after.HasDangerousCertificate);

        string[] actualMicrosoft = after.Certificates
            .Where(certificate => certificate.OfficialMicrosoft)
            .Select(certificate => certificate.Sha256)
            .Order()
            .ToArray();
        string[] expectedMicrosoft = SecureBootInspector.Catalog
            .Select(certificate => certificate.Sha256)
            .Concat([
                "48E99B991F57FC52F76149599BFF0A58C47154229B9F8D603AC40D3500248507",
                "E8E95F0733A55E8BAD7BE0A1413EE23C51FCEA64B3C8FA6A786935FDDCC71961"
            ])
            .Order()
            .ToArray();
        CollectionAssert.AreEqual(expectedMicrosoft, actualMicrosoft);
        SecureBootReport db = SecureBootInspector.Inspect(ReadActiveFfsFile(updated, AmiSecureBootSpecification.DbFile));
        Assert.AreEqual(2, db.Certificates.Count(certificate => certificate.OfficialMicrosoft && !certificate.Modern));
        SecureBootReport kek = SecureBootInspector.Inspect(ReadActiveFfsFile(updated, AmiSecureBootSpecification.KekFile));
        Assert.IsFalse(kek.HasLegacy);
        CollectionAssert.AreEqual(
            ReadActiveFfsFile(original, AmiSecureBootSpecification.DbxFile),
            ReadActiveFfsFile(updated, AmiSecureBootSpecification.DbxFile));

        FirmwareCertificate platformKey = after.Certificates.Single(certificate => !certificate.OfficialMicrosoft);
        StringAssert.Contains(platformKey.Name, "XeonV3Control2 Platform Key");
        Assert.IsFalse(platformKey.TestKey);
        Assert.IsTrue(platformKey.StrongPublicKey);
        Assert.AreEqual(CertificateSignatureAlgorithmStatus.Strong, platformKey.SignatureAlgorithmStatus);
        Assert.AreEqual(CertificateSignatureStatus.Verified, platformKey.SignatureStatus);
        Assert.AreEqual(expectedMicrosoft.Length + 1, after.Certificates.Count);
        Assert.IsFalse(after.Certificates.Any(certificate => certificate.Name.Contains("ASUSTeK", StringComparison.OrdinalIgnoreCase)));
        Assert.IsNotNull(updatedImage.ManagedSecureBoot);
        SecureBootReport managedAfter = updatedImage.ManagedSecureBoot!;
        Assert.IsTrue(managedAfter.HasLegacy);
        Assert.IsTrue(parsed.ManagedSecureBoot!.HasUnretainedLegacy);
        Assert.IsFalse(managedAfter.HasUnretainedLegacy);
        Assert.IsFalse(managedAfter.HasRemovableLegacyCertificates);
        CollectionAssert.AreEquivalent(
            new[]
            {
                "48E99B991F57FC52F76149599BFF0A58C47154229B9F8D603AC40D3500248507",
                "E8E95F0733A55E8BAD7BE0A1413EE23C51FCEA64B3C8FA6A786935FDDCC71961"
            },
            managedAfter.RetainedCompatibilityCertificates.ToArray());
        Assert.IsTrue(managedAfter.IsRetainedCompatibility(managedAfter.Certificates.Single(
            certificate => certificate.Sha256 == "48E99B991F57FC52F76149599BFF0A58C47154229B9F8D603AC40D3500248507")));
        Assert.IsFalse(managedAfter.HasTestKey);
        Assert.IsFalse(managedAfter.HasDangerousCertificate);
        Assert.AreEqual(0, managedAfter.Missing2023.Count);
        Assert.IsTrue(before.HasLegacy);
        Assert.IsTrue(before.HasTestKey);

        InvalidDataException alreadyRepaired = Assert.Throws<InvalidDataException>(
            () => SecureBootImageUpdater.Update(updated));
        Assert.AreEqual(OperationError.CertificatesCurrent, alreadyRepaired.Message);
    }

    [TestMethod]
    public void UnrelatedLegacyCertificateCopyDoesNotInvalidateManagedStoreUpdate()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        BiosImage parsed = BiosImageLoader.Analyze(image);
        FlashRegion me = parsed.Regions.Single(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage);
        var (kekOffset, eraseByte) = FindActiveFfsFile(image, AmiSecureBootSpecification.KekFile);
        Assert.IsTrue(UefiFfsFileParser.TryRead(
            image,
            kekOffset,
            image.Length,
            eraseByte,
            out FfsFileHeaderInfo kekHeader));

        int strayOffset = checked((int)me.Offset + UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes);
        Assert.IsTrue(strayOffset + kekHeader.Size <= me.Offset + me.Length);
        image.AsSpan(kekOffset, kekHeader.Size).CopyTo(image.AsSpan(strayOffset, kekHeader.Size));
        Assert.IsTrue(SecureBootInspector.Inspect(image).HasLegacy);

        byte[] updated = SecureBootImageUpdater.Update(image);
        SecureBootReport broadReport = SecureBootInspector.Inspect(updated);
        BiosImage updatedImage = BiosImageLoader.Analyze(updated);

        const string legacyKek = "A1117F516A32CEFCBA3F2D1ACE10A87972FD6BBE8FE0D0B996E09E65D802A503";
        Assert.IsTrue(broadReport.Certificates.Any(certificate => certificate.Sha256 == legacyKek),
            "The unrelated ME copy intentionally remains and must not be treated as an active Secure Boot store.");
        Assert.AreEqual(0, broadReport.Missing2023.Count);
        Assert.IsNotNull(updatedImage.ManagedSecureBoot);
        SecureBootReport managedReport = updatedImage.ManagedSecureBoot!;
        Assert.IsFalse(managedReport.Certificates.Any(certificate => certificate.Sha256 == legacyKek),
            "The UI-facing managed Secure Boot state must ignore inactive/unrelated certificate copies.");
        Assert.IsFalse(managedReport.HasRemovableLegacyCertificates);
        Assert.IsFalse(managedReport.HasTestKey);
        Assert.AreEqual(0, managedReport.Missing2023.Count);
    }

    [TestMethod]
    public void UnrelatedMalformedCompressedSectionDoesNotBlockManagedStoreUpdate()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        BiosImage parsed = BiosImageLoader.Analyze(image);
        FlashRegion me = parsed.Regions.Single(region =>
            region.Kind == FlashRegionKind.ME && region.WithinImage);
        int sectionStart = checked((int)me.Offset + UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes);
        Span<byte> section = image.AsSpan(sectionStart, AmiSecureBootSpecification.GuidedSectionHeaderBytes);
        section.Clear();
        WriteU24(section, 0, AmiSecureBootSpecification.GuidedSectionHeaderBytes);
        section[AmiSecureBootSpecification.SectionTypeOffset] = AmiSecureBootSpecification.GuidedSectionType;
        AmiSecureBootSpecification.LzmaGuidedSectionDefinition.ToByteArray().AsSpan().CopyTo(
            section[AmiSecureBootSpecification.GuidedSectionDefinitionOffset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(
            section[AmiSecureBootSpecification.GuidedSectionDataOffsetOffset..],
            AmiSecureBootSpecification.GuidedSectionHeaderBytes);
        Assert.IsTrue(SecureBootInspector.Inspect(image).Incomplete);

        byte[] updated = SecureBootImageUpdater.Update(image);

        Assert.AreEqual(image.Length, updated.Length);
        Assert.IsTrue(SecureBootInspector.Inspect(updated).Incomplete,
            "Unrelated malformed data remains visible to the broad read-only inspector.");
    }

    [TestMethod]
    public void MirroredBiosRegionStoresAreAllRepairedWithTheSamePlatformKey()
    {
        byte[] original = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        BiosImage fullImage = BiosImageLoader.Analyze(original);
        FlashRegion bios = fullImage.Regions.Single(region =>
            region.Kind == FlashRegionKind.BIOS && region.WithinImage);
        byte[] biosRegion = original
            .AsSpan(checked((int)bios.Offset), checked((int)bios.Length))
            .ToArray();
        byte[] mirroredDump = new byte[checked(biosRegion.Length * 2)];
        biosRegion.CopyTo(mirroredDump, 0);
        biosRegion.CopyTo(mirroredDump, biosRegion.Length);

        BiosImage dump = BiosImageLoader.Analyze(mirroredDump);
        BiosImageLoader.EnsureValidBiosImage(dump);
        Assert.AreEqual(ImageKind.UefiImage, dump.Kind);
        Assert.HasCount(0, dump.Regions);
        Assert.IsTrue(dump.SecureBoot.HasLegacy);
        Assert.IsTrue(dump.SecureBoot.HasTestKey);

        byte[] updated = SecureBootImageUpdater.Update(mirroredDump);

        string? platformKeyHash = null;
        for (int copy = 0; copy < 2; copy++)
        {
            SecureBootReport report = SecureBootInspector.Inspect(
                updated.AsSpan(copy * biosRegion.Length, biosRegion.Length));
            Assert.AreEqual(2, report.Certificates.Count(certificate => certificate.OfficialMicrosoft && !certificate.Modern));
            Assert.IsFalse(report.HasTestKey);
            Assert.AreEqual(0, report.Missing2023.Count);
            Assert.AreEqual(0, report.InvalidCertificateCount);

            FirmwareCertificate platformKey = report.Certificates.Single(certificate => !certificate.OfficialMicrosoft);
            Assert.IsTrue(platformKey.StrongPublicKey);
            Assert.AreEqual(CertificateSignatureStatus.Verified, platformKey.SignatureStatus);
            platformKeyHash ??= platformKey.Sha256;
            Assert.AreEqual(platformKeyHash, platformKey.Sha256);
        }
    }

    [TestMethod]
    public void InspectorChecksCertificateIdentitySignatureAndKeyStrength()
    {
        byte[] original = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        SecureBootReport report = SecureBootInspector.Inspect(original);

        FirmwareCertificate testKey = report.Certificates.Single(certificate => certificate.TestKey);
        Assert.AreEqual(CertificateSignatureStatus.Verified, testKey.SignatureStatus);
        Assert.IsTrue(testKey.StrongPublicKey);
        Assert.AreEqual(CertificateSignatureAlgorithmStatus.Strong, testKey.SignatureAlgorithmStatus);
        Assert.AreEqual("RSA", testKey.PublicKeyAlgorithm);
        Assert.IsTrue(testKey.PublicKeyBits >= SecureBootInspectionPolicy.MinimumRsaBits);

        FirmwareCertificate[] microsoft = report.Certificates.Where(certificate => certificate.OfficialMicrosoft).ToArray();
        Assert.AreEqual(3, microsoft.Length);
        Assert.IsTrue(microsoft.All(certificate => certificate.StrongPublicKey));
        Assert.IsTrue(microsoft.All(certificate =>
            certificate.SignatureAlgorithmStatus == CertificateSignatureAlgorithmStatus.Strong));
        Assert.IsTrue(microsoft.All(certificate => certificate.SignatureStatus == CertificateSignatureStatus.IssuerUnavailable));
        Assert.IsFalse(report.HasCertificateIntegrityFailure);
        Assert.IsFalse(report.HasCertificateCryptographicWarning);
        Assert.AreEqual(0, report.InvalidCertificateCount);
    }

    [TestMethod]
    public void InspectorVerifiesIssuerChainWhenIssuerCertificateIsPresent()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=Unit Chain Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(1));

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=Unit Chain Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 leaf = leafRequest.Create(
            root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6), serial);

        byte[] lists = [.. BuildX509SignatureList(root.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(leaf.Export(X509ContentType.Cert))];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        Assert.AreEqual(2, report.Certificates.Count);
        Assert.IsTrue(report.Certificates.All(certificate =>
            certificate.SignatureStatus == CertificateSignatureStatus.Verified));
        Assert.IsFalse(report.HasCertificateIntegrityFailure);
    }

    [TestMethod]
    public void InspectorRejectsChainSignedByDifferentKeyWithSameIssuerName()
    {
        using RSA trustedRootKey = RSA.Create(2048);
        var trustedRequest = new CertificateRequest(
            "CN=Unit Chain Root", trustedRootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        trustedRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        trustedRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 trustedRoot = trustedRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(1));

        using RSA otherRootKey = RSA.Create(2048);
        var otherRequest = new CertificateRequest(
            "CN=Unit Chain Root", otherRootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        otherRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        otherRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 otherRoot = otherRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(1));

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=Unit Chain Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 leaf = leafRequest.Create(
            otherRoot, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6), serial);

        byte[] lists = [.. BuildX509SignatureList(trustedRoot.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(leaf.Export(X509ContentType.Cert))];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        FirmwareCertificate inspectedLeaf = report.Certificates.Single(certificate => certificate.Name == "Unit Chain Leaf");
        Assert.AreEqual(CertificateSignatureStatus.Invalid, inspectedLeaf.SignatureStatus);
        Assert.IsTrue(report.HasCertificateIntegrityFailure);
    }

    [TestMethod]
    public void InspectorDoesNotTreatCertificateWithoutKeyCertSignAsIssuer()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=Unit Chain Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(1));

        using RSA nonIssuerKey = RSA.Create(2048);
        var nonIssuerRequest = new CertificateRequest(
            "CN=Unit Chain Root", nonIssuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        nonIssuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        nonIssuerRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        using X509Certificate2 nonIssuer = nonIssuerRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(1));

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=Unit Chain Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 leaf = leafRequest.Create(
            root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6), serial);

        byte[] lists = [.. BuildX509SignatureList(nonIssuer.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(leaf.Export(X509ContentType.Cert))];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        FirmwareCertificate inspectedLeaf = report.Certificates.Single(certificate => certificate.Name == "Unit Chain Leaf");
        Assert.AreEqual(CertificateSignatureStatus.IssuerUnavailable, inspectedLeaf.SignatureStatus);
        Assert.IsFalse(report.HasCertificateIntegrityFailure);
    }

    [TestMethod]
    public void InspectorContainsMalformedCertificateExtensions()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=Malformed Extension Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(1));

        (string Oid, byte[] Value)[] cases =
        [
            ("2.5.29.19", [0x30, 0x03, 0x01]),
            ("2.5.29.19", [0x30, 0x06, 0x01, 0x01, 0x00, 0x02, 0x01, 0x00]),
            ("2.5.29.15", [0x03, 0x02])
        ];
        foreach ((string oid, byte[] value) in cases)
        {
            using RSA leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest(
                "CN=Malformed Extension Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            leafRequest.CertificateExtensions.Add(
                new X509Extension(new Oid(oid), value, critical: false));
            byte[] serial = new byte[8];
            RandomNumberGenerator.Fill(serial);
            using X509Certificate2 leaf = leafRequest.Create(
                root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6), serial);

            byte[] lists = [.. BuildX509SignatureList(root.Export(X509ContentType.Cert)),
                .. BuildX509SignatureList(leaf.Export(X509ContentType.Cert))];

            SecureBootReport report = SecureBootInspector.Inspect(lists);

            Assert.AreEqual(1, report.Certificates.Count, oid);
            Assert.AreEqual(1, report.InvalidCertificateCount, oid);
            Assert.IsTrue(report.Incomplete, oid);
            Assert.IsTrue(report.HasCertificateIntegrityFailure, oid);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InspectorVerifiesIssuerChainAcrossCaKeyRollover(bool leafFirst)
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=Rollover CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));

        using RSA newCaKey = RSA.Create(2048);
        var newCaRequest = new CertificateRequest(
            "CN=Rollover CA", newCaKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        newCaRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        newCaRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        byte[] caSerial = new byte[8];
        RandomNumberGenerator.Fill(caSerial);
        using X509Certificate2 newCa = newCaRequest.Create(
            root, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), caSerial)
            .CopyWithPrivateKey(newCaKey);

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=Rollover Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        byte[] leafSerial = new byte[8];
        RandomNumberGenerator.Fill(leafSerial);
        using X509Certificate2 leaf = leafRequest.Create(
            newCa, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddMonths(6), leafSerial);

        byte[] rootList = BuildX509SignatureList(root.Export(X509ContentType.Cert));
        byte[] newCaList = BuildX509SignatureList(newCa.Export(X509ContentType.Cert));
        byte[] leafList = BuildX509SignatureList(leaf.Export(X509ContentType.Cert));
        byte[] lists = leafFirst
            ? [.. leafList, .. newCaList, .. rootList]
            : [.. rootList, .. newCaList, .. leafList];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        Assert.AreEqual(3, report.Certificates.Count);
        Assert.IsTrue(report.Certificates.All(certificate =>
            certificate.SignatureStatus == CertificateSignatureStatus.Verified));
        Assert.IsFalse(report.HasCertificateIntegrityFailure);
    }

    [TestMethod]
    public void InspectorDoesNotMarkChainedRolloverCaAsDangerous()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=GRUB Rollover CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));

        using RSA newCaKey = RSA.Create(2048);
        var newCaRequest = new CertificateRequest(
            "CN=GRUB Rollover CA", newCaKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        newCaRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        newCaRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        newCaRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.3") }, critical: false));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 newCa = newCaRequest.Create(
            root, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), serial);

        byte[] lists = [.. BuildX509SignatureList(root.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(newCa.Export(X509ContentType.Cert))];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        Assert.AreEqual(2, report.Certificates.Count);
        Assert.IsTrue(report.Certificates.All(certificate =>
            certificate.SignatureStatus == CertificateSignatureStatus.Verified));
        Assert.IsFalse(report.Certificates.Any(certificate => certificate.Dangerous));
    }

    [TestMethod]
    public void InspectorRequiresEveryIssuerInTheChainToVerify()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=Chain Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));

        using RSA middleKey = RSA.Create(2048);
        var middleRequest = new CertificateRequest(
            "CN=Chain Middle", middleKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        middleRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        middleRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        byte[] middleSerial = new byte[8];
        RandomNumberGenerator.Fill(middleSerial);
        using X509Certificate2 middle = middleRequest.Create(
            root, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), middleSerial)
            .CopyWithPrivateKey(middleKey);

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=Chain Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        byte[] leafSerial = new byte[8];
        RandomNumberGenerator.Fill(leafSerial);
        using X509Certificate2 leaf = leafRequest.Create(
            middle, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddMonths(6), leafSerial);

        byte[] tamperedMiddle = middle.Export(X509ContentType.Cert);
        tamperedMiddle[^1] ^= 0xFF;
        byte[] lists = [.. BuildX509SignatureList(root.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(tamperedMiddle),
            .. BuildX509SignatureList(leaf.Export(X509ContentType.Cert))];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        FirmwareCertificate inspectedMiddle = report.Certificates.Single(certificate => certificate.Name == "Chain Middle");
        FirmwareCertificate inspectedLeaf = report.Certificates.Single(certificate => certificate.Name == "Chain Leaf");
        Assert.AreEqual(CertificateSignatureStatus.Invalid, inspectedMiddle.SignatureStatus);
        Assert.AreEqual(CertificateSignatureStatus.Invalid, inspectedLeaf.SignatureStatus);
        Assert.IsTrue(report.HasCertificateIntegrityFailure);
    }

    [TestMethod]
    public void InspectorEnforcesPathLengthConstraintOnFinalCertificate()
    {
        using RSA rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=PathLen Root CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 root = rootRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-5), DateTimeOffset.UtcNow.AddYears(1));

        using RSA middleKey = RSA.Create(2048);
        var middleRequest = new CertificateRequest(
            "CN=PathLen Zero CA", middleKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        middleRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, critical: true));
        middleRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        byte[] middleSerial = new byte[8];
        RandomNumberGenerator.Fill(middleSerial);
        using X509Certificate2 middle = middleRequest.Create(
            root, DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddMonths(10), middleSerial)
            .CopyWithPrivateKey(middleKey);

        using RSA secondKey = RSA.Create(2048);
        var secondRequest = new CertificateRequest(
            "CN=Second Intermediate CA", secondKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        secondRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        secondRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        byte[] secondSerial = new byte[8];
        RandomNumberGenerator.Fill(secondSerial);
        using X509Certificate2 second = secondRequest.Create(
            middle, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), secondSerial)
            .CopyWithPrivateKey(secondKey);

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=PathLen Leaf", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        byte[] leafSerial = new byte[8];
        RandomNumberGenerator.Fill(leafSerial);
        using X509Certificate2 leaf = leafRequest.Create(
            second, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddMonths(6), leafSerial);

        byte[] lists = [.. BuildX509SignatureList(root.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(middle.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(second.Export(X509ContentType.Cert)),
            .. BuildX509SignatureList(leaf.Export(X509ContentType.Cert))];

        SecureBootReport report = SecureBootInspector.Inspect(lists);

        FirmwareCertificate inspectedLeaf = report.Certificates.Single(certificate => certificate.Name == "PathLen Leaf");
        Assert.AreEqual(CertificateSignatureStatus.Invalid, inspectedLeaf.SignatureStatus);
        Assert.IsTrue(report.HasCertificateIntegrityFailure);
    }

    [TestMethod]
    public void PlatformKeyRequiresVerifiedSignatureChain()
    {
        FirmwareCertificate Make(CertificateSignatureStatus status) => new(
            "PK",
            new string('C', Sha256Identity.HexCharacterCount),
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(1),
            false,
            false,
            false,
            false,
            "SPI",
            "sha256RSA",
            "RSA",
            SecureBootInspectionPolicy.MinimumRsaBits,
            true,
            CertificateSignatureAlgorithmStatus.Strong,
            status);

        Assert.IsTrue(SecureBootImageUpdater.IsUsablePlatformKey(Make(CertificateSignatureStatus.Verified)));
        Assert.IsFalse(SecureBootImageUpdater.IsUsablePlatformKey(Make(CertificateSignatureStatus.IssuerUnavailable)));
        Assert.IsFalse(SecureBootImageUpdater.IsUsablePlatformKey(Make(CertificateSignatureStatus.Invalid)));
    }

    [TestMethod]
    public void PlatformKeyFromExternalCaIsUsableButDamagedSelfSignatureIsNot()
    {
        using RSA caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest(
            "CN=OEM External CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 ca = caRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));

        using RSA pkKey = RSA.Create(2048);
        var pkRequest = new CertificateRequest(
            "CN=OEM Platform Key", pkKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        pkRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        pkRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 externalPk = pkRequest.Create(
            ca, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), serial);

        SecureBootReport external = SecureBootInspector.Inspect(
            BuildX509SignatureList(externalPk.Export(X509ContentType.Cert)));
        FirmwareCertificate inspectedExternal = external.Certificates.Single();
        Assert.AreEqual(CertificateSignatureStatus.IssuerUnavailable, inspectedExternal.SignatureStatus);
        Assert.IsFalse(inspectedExternal.SelfIssued);
        Assert.IsTrue(SecureBootImageUpdater.IsUsablePlatformKey(inspectedExternal));

        var selfRequest = new CertificateRequest(
            "CN=OEM Self Signed PK", pkKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        selfRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        selfRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        using X509Certificate2 selfSigned = selfRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8));
        byte[] damagedSelf = selfSigned.Export(X509ContentType.Cert);
        damagedSelf[^1] ^= 0xFF;
        SecureBootReport damagedReport = SecureBootInspector.Inspect(BuildX509SignatureList(damagedSelf));
        FirmwareCertificate inspectedDamaged = damagedReport.Certificates.Single();
        Assert.IsTrue(inspectedDamaged.SelfIssued);
        Assert.AreEqual(CertificateSignatureStatus.IssuerUnavailable, inspectedDamaged.SignatureStatus);
        Assert.IsFalse(SecureBootImageUpdater.IsUsablePlatformKey(inspectedDamaged));
    }

    [TestMethod]
    public void SignatureAlgorithmPolicySeparatesStrengthFromVerificationSupport()
    {
        Assert.AreEqual(CertificateSignatureAlgorithmStatus.Strong,
            CertificateSignatureAlgorithms.Classify(CertificateSignatureAlgorithms.RsaSha256));
        Assert.AreEqual(CertificateSignatureAlgorithmStatus.Weak,
            CertificateSignatureAlgorithms.Classify(CertificateSignatureAlgorithms.RsaSha1));
        Assert.AreEqual(CertificateSignatureAlgorithmStatus.Weak,
            CertificateSignatureAlgorithms.Classify(CertificateSignatureAlgorithms.RsaMd5));
        Assert.AreEqual(CertificateSignatureAlgorithmStatus.Unsupported,
            CertificateSignatureAlgorithms.Classify("1.2.3.4.5"));

        Assert.IsTrue(CertificateSignatureAlgorithms.TryGetVerificationHash(
            CertificateSignatureAlgorithms.RsaSha1, out System.Security.Cryptography.HashAlgorithmName weakHash));
        Assert.AreEqual(System.Security.Cryptography.HashAlgorithmName.SHA1, weakHash);
    }

    [TestMethod]
    public void IssuerUnavailableDoesNotBecomeAnIntegrityOrCryptographicWarning()
    {
        var certificate = new FirmwareCertificate(
            "Reference",
            new string('A', Sha256Identity.HexCharacterCount),
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(1),
            false,
            false,
            false,
            false,
            "SPI",
            "sha256RSA",
            "RSA",
            SecureBootInspectionPolicy.MinimumRsaBits,
            true,
            CertificateSignatureAlgorithmStatus.Strong,
            CertificateSignatureStatus.IssuerUnavailable);
        var report = new SecureBootReport([certificate], [], false, 0);

        Assert.IsFalse(report.HasCertificateIntegrityFailure);
        Assert.IsFalse(report.HasCertificateCryptographicWarning);
    }


    [TestMethod]
    public void PlatformKeyEquivalentNameEncodingsAreTreatedAsSelfIssued()
    {
        byte[] printable = [0x30, 0x0F, 0x31, 0x0D, 0x30, 0x0B, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x13, 0x04, 0x54, 0x65, 0x73, 0x74];
        byte[] utf8 = [0x30, 0x0F, 0x31, 0x0D, 0x30, 0x0B, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x04, 0x54, 0x65, 0x73, 0x74];
        using RSA key = RSA.Create(2048);
        var issuerRequest = new CertificateRequest(
            new X500DistinguishedName(printable), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        issuerRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 equivalent = issuerRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));
        var subjectRequest = new CertificateRequest(
            new X500DistinguishedName(utf8), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        subjectRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        subjectRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 selfIssued = subjectRequest.Create(
            equivalent, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), serial);
        byte[] damaged = selfIssued.Export(X509ContentType.Cert);
        damaged[^1] ^= 0xFF;
        SecureBootReport report = SecureBootInspector.Inspect(BuildX509SignatureList(damaged));
        FirmwareCertificate inspected = report.Certificates.Single();
        Assert.IsTrue(inspected.SelfIssued);
        Assert.AreEqual(CertificateSignatureStatus.IssuerUnavailable, inspected.SignatureStatus);
        Assert.IsFalse(SecureBootImageUpdater.IsUsablePlatformKey(inspected));
    }

    [TestMethod]
    public void CanonicalNameUsesFullUnicodeCaseFoldAndStructuredKeys()
    {
        byte[] composed = [0x30, 0x0E, 0x31, 0x0C, 0x30, 0x0A, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x03, 0xE1, 0xBE, 0x80];
        byte[] decomposed = [0x30, 0x10, 0x31, 0x0E, 0x30, 0x0C, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x05, 0xE1, 0xBC, 0x80, 0xCE, 0xB9];
        Assert.AreEqual(SecureBootInspector.CanonicalName(composed),
            SecureBootInspector.CanonicalName(decomposed));
        byte[] plain = [0x30, 0x0C, 0x31, 0x0A, 0x30, 0x08, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x01, 0x41];
        byte[] softHyphen = [0x30, 0x0E, 0x31, 0x0C, 0x30, 0x0A, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x03, 0x41, 0xC2, 0xAD];
        Assert.AreEqual(SecureBootInspector.CanonicalName(plain),
            SecureBootInspector.CanonicalName(softHyphen));
        byte[] combining = [0x30, 0x0E, 0x31, 0x0C, 0x30, 0x0A, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x03, 0xCC, 0x81, 0x41];
        byte[] spaceBeforeCombining = [0x30, 0x0F, 0x31, 0x0D, 0x30, 0x0B, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x04, 0x20, 0xCC, 0x81, 0x41];
        Assert.AreNotEqual(SecureBootInspector.CanonicalName(combining),
            SecureBootInspector.CanonicalName(spaceBeforeCombining));
        // Delimiters inside attribute values must not merge different RDN shapes.
        byte[] literalDelimiters = [0x30, 0x16, 0x31, 0x14, 0x30, 0x12, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x0B, 0x41, 0x2C, 0x32, 0x2E, 0x35, 0x2E, 0x34, 0x2E, 0x33, 0x3D, 0x42];
        byte[] twoAttributes = [0x30, 0x16, 0x31, 0x14,
            0x30, 0x08, 0x06, 0x03, 0x55, 0x04, 0x03, 0x0C, 0x01, 0x41,
            0x30, 0x08, 0x06, 0x03, 0x55, 0x04, 0x03, 0x0C, 0x01, 0x42];
        Assert.AreNotEqual(SecureBootInspector.CanonicalName(literalDelimiters),
            SecureBootInspector.CanonicalName(twoAttributes));
    }

    [TestMethod]
    public void PlatformKeyIgnorableNameCharacterIsTreatedAsSelfIssued()
    {
        byte[] issuerName = [0x30, 0x0F, 0x31, 0x0D, 0x30, 0x0B, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x04, 0x54, 0x65, 0x73, 0x74];
        byte[][] ignoredSubjects =
        [
            [0x30, 0x12, 0x31, 0x10, 0x30, 0x0E,
             0x06, 0x03, 0x55, 0x04, 0x03, 0x0C, 0x07, 0x54, 0x65, 0xE1, 0xA0, 0x86, 0x73, 0x74], // U+1806
            [0x30, 0x12, 0x31, 0x10, 0x30, 0x0E,
             0x06, 0x03, 0x55, 0x04, 0x03, 0x0C, 0x07, 0x54, 0x65, 0xEF, 0xBF, 0xBC, 0x73, 0x74], // U+FFFC
        ];
        using RSA key = RSA.Create(2048);
        var issuerRequest = new CertificateRequest(
            new X500DistinguishedName(issuerName), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        issuerRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 equivalent = issuerRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));
        foreach (byte[] subjectName in ignoredSubjects)
        {
            var subjectRequest = new CertificateRequest(
                new X500DistinguishedName(subjectName), key,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            subjectRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
            subjectRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            byte[] serial = new byte[8];
            RandomNumberGenerator.Fill(serial);
            using X509Certificate2 selfIssued = subjectRequest.Create(
                equivalent, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), serial);
            byte[] damaged = selfIssued.Export(X509ContentType.Cert);
            damaged[^1] ^= 0xFF;
            SecureBootReport report = SecureBootInspector.Inspect(BuildX509SignatureList(damaged));
            FirmwareCertificate inspected = report.Certificates.Single();
            Assert.IsTrue(inspected.SelfIssued);
            Assert.AreEqual(CertificateSignatureStatus.IssuerUnavailable, inspected.SignatureStatus);
            Assert.IsFalse(SecureBootImageUpdater.IsUsablePlatformKey(inspected));
        }
    }

    [TestMethod]
    public void PlatformKeyUnicodeCaseFoldNamesAreTreatedAsSelfIssued()
    {
        byte[] sharpS = [0x30, 0x12, 0x31, 0x10, 0x30, 0x0E, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x07, 0x53, 0x74, 0x72, 0x61, 0xC3, 0x9F, 0x65];
        byte[] doubleS = [0x30, 0x12, 0x31, 0x10, 0x30, 0x0E, 0x06, 0x03, 0x55, 0x04, 0x03,
            0x0C, 0x07, 0x53, 0x54, 0x52, 0x41, 0x53, 0x53, 0x45];
        using RSA key = RSA.Create(2048);
        var issuerRequest = new CertificateRequest(
            new X500DistinguishedName(sharpS), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        issuerRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using X509Certificate2 equivalent = issuerRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddYears(1));
        var subjectRequest = new CertificateRequest(
            new X500DistinguishedName(doubleS), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        subjectRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        subjectRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        byte[] serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using X509Certificate2 selfIssued = subjectRequest.Create(
            equivalent, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddMonths(8), serial);
        byte[] damaged = selfIssued.Export(X509ContentType.Cert);
        damaged[^1] ^= 0xFF;
        SecureBootReport report = SecureBootInspector.Inspect(BuildX509SignatureList(damaged));
        FirmwareCertificate inspected = report.Certificates.Single();
        Assert.IsTrue(inspected.SelfIssued);
        Assert.IsFalse(SecureBootImageUpdater.IsUsablePlatformKey(inspected));
    }

    [TestMethod]
    public void MutationPolicyMatchesUpdaterSafetyBoundary()
    {
        Assert.IsFalse(SecureBootMutationPolicy.CanModify(new SecureBootReport([], [], true, 0)));
        Assert.IsFalse(SecureBootMutationPolicy.CanModify(new SecureBootReport([], [], false, 1)));

        var weakButParseable = new FirmwareCertificate(
            "OEM reference",
            new string('B', Sha256Identity.HexCharacterCount),
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(1),
            false,
            false,
            false,
            false,
            "SPI",
            "sha1RSA",
            "RSA",
            SecureBootInspectionPolicy.MinimumRsaBits,
            true,
            CertificateSignatureAlgorithmStatus.Weak,
            CertificateSignatureStatus.IssuerUnavailable);
        var warningOnly = new SecureBootReport([weakButParseable], [], false, 0);

        Assert.IsTrue(warningOnly.HasCertificateCryptographicWarning);
        Assert.IsTrue(SecureBootMutationPolicy.CanModify(warningOnly),
            "A non-integrity cryptographic warning must remain visible but does not make the parsed layout unsafe to rewrite.");
    }

    [TestMethod]
    public void UserSuppliedDangerousCertificateCorpusIsRecognized()
    {
        string[] names =
        [
            "28f8aaadbce1d50d7ab10fdcdb8dcbd619e1929d4baee9404cc068f8d8e47095.cer",
            "617f9a3582de92b19a14bf45cd7041950f365b1e49bac2633fd02bb106902c8d.cer",
            "cca4e3f3170230030dc3e33d1e3fa7d1383de8b3367430892e93cbccde034ce0.cer"
        ];

        foreach (string name in names)
        {
            byte[] certificate = File.ReadAllBytes(FindDangerousCertificateFixture(name));
            SecureBootReport report = SecureBootInspector.Inspect(BuildX509SignatureList(certificate));

            Assert.HasCount(1, report.Certificates, name);
            Assert.IsTrue(report.Certificates[0].Dangerous, name);
        }

        byte[] ami = File.ReadAllBytes(FindDangerousCertificateFixture(names[1]));
        SecureBootReport amiReport = SecureBootInspector.Inspect(BuildX509SignatureList(ami));
        Assert.IsTrue(amiReport.HasTestKey);

        byte[] grub = File.ReadAllBytes(FindDangerousCertificateFixture(names[0]));
        SecureBootReport grubReport = SecureBootInspector.Inspect(BuildX509SignatureList(grub));
        Assert.IsTrue(grubReport.HasDangerousNonTestCertificate);
    }

    [TestMethod]
    public void DangerousCertificateHeuristicDoesNotDependOnlyOnKnownHashes()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=grub",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        var eku = new OidCollection { new("1.3.6.1.5.5.7.3.3") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, critical: false));
        using X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(1));
        byte[] der = certificate.Export(X509ContentType.Cert);
        string hash = Convert.ToHexString(SHA256.HashData(der));
        Assert.IsFalse(new[]
        {
            "28F8AAADBCE1D50D7AB10FDCDB8DCBD619E1929D4BAEE9404CC068F8D8E47095",
            "617F9A3582DE92B19A14BF45CD7041950F365B1E49BAC2633FD02BB106902C8D",
            "CCA4E3F3170230030DC3E33D1E3FA7D1383DE8B3367430892E93CBCCDE034CE0"
        }.Contains(hash, StringComparer.Ordinal));

        SecureBootReport report = SecureBootInspector.Inspect(BuildX509SignatureList(der));

        Assert.HasCount(1, report.Certificates);
        Assert.IsTrue(report.Certificates[0].Dangerous);
        Assert.IsFalse(report.Certificates[0].TestKey);
    }

    [TestMethod]
    public void BundledCertificateCatalogProvidesVerifiedDisplayNames()
    {
        Assert.IsTrue(SecureBootInspector.Catalog.All(certificate => !string.IsNullOrWhiteSpace(certificate.DisplayName)));
        Assert.IsTrue(SecureBootInspector.Catalog.All(certificate =>
            string.Equals(Path.GetExtension(certificate.File), SecureBootCertificateResources.CertificateFileExtension,
                StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void TestPkRemovalPreservesOtherCertificatesAndImageStructure()
    {
        byte[] original = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        SecureBootReport before = SecureBootInspector.Inspect(original);
        Assert.IsTrue(before.HasTestKey);

        byte[] sanitized = SecureBootImageUpdater.RemoveTestKeys(original);
        SecureBootReport after = SecureBootInspector.Inspect(sanitized);
        Assert.AreEqual(original.Length, sanitized.Length);
        Assert.IsFalse(after.HasTestKey);

        string[] expectedRemaining = before.Certificates.Where(certificate => !certificate.TestKey)
            .Select(certificate => certificate.Sha256).Order().ToArray();
        string[] actualRemaining = after.Certificates.Select(certificate => certificate.Sha256).Order().ToArray();
        CollectionAssert.AreEqual(expectedRemaining, actualRemaining);

        BiosImage parsed = BiosImageLoader.Analyze(sanitized);
        BiosImageLoader.EnsureValidBiosImage(parsed);
        Assert.Throws<InvalidDataException>(() => SecureBootImageUpdater.RemoveTestKeys(sanitized));
    }


    [TestMethod]
    public void EmbeddedFfsLikeGuidDoesNotBecomeASecureBootFile()
    {
        byte[] original = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        byte[] targetGuid = AmiSecureBootSpecification.KekFile.ToByteArray();
        int realTarget = original.AsSpan().IndexOf(targetGuid);
        Assert.IsTrue(realTarget > 0);

        int carrierLength = checked(AmiSecureBootSpecification.FfsFileHeaderBytes * 2);
        byte[] erasedRun = Enumerable.Repeat(byte.MaxValue, carrierLength).ToArray();
        int relativeRun = original.AsSpan(0, realTarget).LastIndexOf(erasedRun);
        Assert.IsTrue(relativeRun >= 0);

        Span<byte> fakeHeader = original.AsSpan(relativeRun, AmiSecureBootSpecification.FfsFileHeaderBytes);
        targetGuid.AsSpan().CopyTo(fakeHeader);
        fakeHeader[AmiSecureBootSpecification.FfsTypeOffset] = AmiSecureBootSpecification.FfsFreeformFileType;
        fakeHeader[AmiSecureBootSpecification.FfsSizeOffset] = AmiSecureBootSpecification.FfsFileHeaderBytes;
        fakeHeader[AmiSecureBootSpecification.FfsSizeOffset + 1] = 0;
        fakeHeader[AmiSecureBootSpecification.FfsSizeOffset + 2] = 0;

        byte[] updated = SecureBootImageUpdater.Update(original);
        SecureBootReport report = SecureBootInspector.Inspect(updated);

        Assert.AreEqual(0, report.Missing2023.Count);
        Assert.AreEqual(0, report.InvalidCertificateCount);
    }


    [TestMethod]
    public void MalformedLzmaSectionIsContainedByInspector()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        int sectionStart = FindGuidedLzmaSection(image, AmiSecureBootSpecification.LzmaGuidedSectionDefinition);
        int sectionSize = ReadU24(image, sectionStart);
        int dataOffset = BinaryPrimitives.ReadUInt16LittleEndian(
            image.AsSpan(sectionStart + AmiSecureBootSpecification.GuidedSectionDataOffsetOffset));
        int compressedOffset = checked(sectionStart + dataOffset + AmiSecureBootSpecification.LzmaHeaderBytes);
        int compressedLength = checked(sectionSize - dataOffset - AmiSecureBootSpecification.LzmaHeaderBytes);
        image.AsSpan(compressedOffset, compressedLength).Fill(byte.MaxValue);

        SecureBootReport report = SecureBootInspector.Inspect(image);

        Assert.IsTrue(report.Incomplete);
    }

    [TestMethod]
    public void MalformedSecureBootLzmaBlocksMutationAtValidationBoundary()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        var (kekFile, _) = FindActiveFfsFile(image, AmiSecureBootSpecification.KekFile);
        int sectionStart = checked(kekFile + AmiSecureBootSpecification.FfsFileHeaderBytes);
        int sectionSize = ReadU24(image, sectionStart);
        int dataOffset = BinaryPrimitives.ReadUInt16LittleEndian(
            image.AsSpan(sectionStart + AmiSecureBootSpecification.GuidedSectionDataOffsetOffset));
        int compressedOffset = checked(sectionStart + dataOffset + AmiSecureBootSpecification.LzmaHeaderBytes);
        int compressedLength = checked(sectionSize - dataOffset - AmiSecureBootSpecification.LzmaHeaderBytes);
        image.AsSpan(compressedOffset, compressedLength).Fill(byte.MaxValue);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => SecureBootImageUpdater.Update(image));

        Assert.AreEqual(OperationError.CertificateVerification, error.Message);
    }


    [TestMethod]
    public void MarkedForUpdateSecureBootFileBlocksMutation()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        var (kekFile, eraseByte) = FindActiveFfsFile(image, AmiSecureBootSpecification.KekFile);
        image[kekFile + AmiSecureBootSpecification.FfsStateOffset] = EncodeFfsState(
            AmiSecureBootSpecification.FfsDataValidPrerequisiteMask |
            AmiSecureBootSpecification.FfsFileMarkedForUpdateState,
            eraseByte);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => SecureBootImageUpdater.Update(image));

        Assert.AreEqual(OperationError.UnsupportedSecureBootLayout, error.Message);
    }

    [TestMethod]
    public void InvalidFixedFfsFileChecksumBlocksMutation()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        var (kekFile, _) = FindActiveFfsFile(image, AmiSecureBootSpecification.KekFile);
        Assert.AreEqual(
            AmiSecureBootSpecification.FfsFixedFileChecksum,
            image[kekFile + AmiSecureBootSpecification.FfsFileChecksumOffset]);
        image[kekFile + AmiSecureBootSpecification.FfsFileChecksumOffset]++;

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => SecureBootImageUpdater.Update(image));

        Assert.AreEqual(OperationError.UnsupportedSecureBootLayout, error.Message);
    }

    [TestMethod]
    public void PiFfsDataAlignmentAttributesDecodeToSpecifiedByteBoundaries()
    {
        Assert.AreEqual(1, AmiSecureBootSpecification.RequiredDataAlignment(0));
        Assert.AreEqual(65536, AmiSecureBootSpecification.RequiredDataAlignment(
            AmiSecureBootSpecification.FfsDataAlignmentAttributeMask));
        Assert.AreEqual(131072, AmiSecureBootSpecification.RequiredDataAlignment(
            AmiSecureBootSpecification.FfsDataAlignment2Attribute));
        Assert.AreEqual(16777216, AmiSecureBootSpecification.RequiredDataAlignment(
            (byte)(AmiSecureBootSpecification.FfsDataAlignment2Attribute |
                   AmiSecureBootSpecification.FfsDataAlignmentAttributeMask)));
    }

    [TestMethod]
    public void FixedFfsFileThatWouldMoveBlocksMutation()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        var (dbFile, eraseByte) = FindActiveFfsFile(image, AmiSecureBootSpecification.DbFile);
        Assert.IsTrue(UefiFfsFileParser.TryRead(image, dbFile, image.Length, eraseByte, out FfsFileHeaderInfo header));
        image[dbFile + AmiSecureBootSpecification.FfsAttributesOffset] |= AmiSecureBootSpecification.FfsFixedAttribute;
        FixSyntheticHeaderChecksum(image.AsSpan(dbFile, header.HeaderSize), header.HeaderSize);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => SecureBootImageUpdater.Update(image));

        Assert.AreEqual(OperationError.UnsupportedSecureBootLayout, error.Message);
    }

    [TestMethod]
    public void MisalignedFfsDataAttributeBlocksMutation()
    {
        byte[] image = File.ReadAllBytes(FindFixture(LegacyX99Fixture));
        var (dbFile, eraseByte) = FindActiveFfsFile(image, AmiSecureBootSpecification.DbFile);
        Assert.IsTrue(UefiFfsFileParser.TryRead(image, dbFile, image.Length, eraseByte, out FfsFileHeaderInfo header));
        image[dbFile + AmiSecureBootSpecification.FfsAttributesOffset] =
            (byte)((image[dbFile + AmiSecureBootSpecification.FfsAttributesOffset] &
                    ~AmiSecureBootSpecification.FfsDataAlignmentAttributeMask) |
                   (2 << AmiSecureBootSpecification.FfsDataAlignmentFieldShift));
        FixSyntheticHeaderChecksum(image.AsSpan(dbFile, header.HeaderSize), header.HeaderSize);

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => SecureBootImageUpdater.Update(image));

        Assert.AreEqual(OperationError.UnsupportedSecureBootLayout, error.Message);
    }

    [TestMethod]
    public void Ffs2LargeFileUsesZeroSizeMarkerAndExtendedSize()
    {
        const int PayloadBytes = 8;
        int fileSize = checked(AmiSecureBootSpecification.FfsExtendedFileHeaderBytes + PayloadBytes);
        byte[] file = new byte[fileSize];
        AmiSecureBootSpecification.KekFile.ToByteArray().CopyTo(file, 0);
        file[AmiSecureBootSpecification.FfsTypeOffset] = AmiSecureBootSpecification.FfsFreeformFileType;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = AmiSecureBootSpecification.FfsLargeFileAttribute;
        BinaryPrimitives.WriteUInt64LittleEndian(
            file.AsSpan(AmiSecureBootSpecification.FfsExtendedSizeOffset),
            checked((ulong)fileSize));
        file[AmiSecureBootSpecification.FfsStateOffset] = EncodeFfsState(
            AmiSecureBootSpecification.FfsDataValidPrerequisiteMask,
            AmiSecureBootSpecification.ErasedFlashByte);
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = AmiSecureBootSpecification.FfsFixedFileChecksum;
        FixSyntheticHeaderChecksum(file, AmiSecureBootSpecification.FfsExtendedFileHeaderBytes);

        bool parsed = UefiFfsFileParser.TryRead(
            file,
            0,
            file.Length,
            AmiSecureBootSpecification.ErasedFlashByte,
            out FfsFileHeaderInfo header);

        Assert.IsTrue(parsed);
        Assert.AreEqual(fileSize, header.Size);
        Assert.AreEqual(AmiSecureBootSpecification.FfsExtendedFileHeaderBytes, header.HeaderSize);
        Assert.AreEqual(FfsFileState.DataValid, header.State);
    }

    [TestMethod]
    public void ChecksummedFfsFileRejectsModifiedPayload()
    {
        const int PayloadBytes = 8;
        int fileSize = checked(AmiSecureBootSpecification.FfsFileHeaderBytes + PayloadBytes);
        byte[] file = new byte[fileSize];
        AmiSecureBootSpecification.DbFile.ToByteArray().CopyTo(file, 0);
        file[AmiSecureBootSpecification.FfsTypeOffset] = AmiSecureBootSpecification.FfsFreeformFileType;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = AmiSecureBootSpecification.FfsChecksumAttribute;
        WriteU24(file, AmiSecureBootSpecification.FfsSizeOffset, fileSize);
        file[AmiSecureBootSpecification.FfsStateOffset] = EncodeFfsState(
            AmiSecureBootSpecification.FfsDataValidPrerequisiteMask,
            AmiSecureBootSpecification.ErasedFlashByte);
        for (int index = AmiSecureBootSpecification.FfsFileHeaderBytes; index < file.Length; index++)
        {
            file[index] = unchecked((byte)index);
        }
        FixSyntheticFileChecksum(file, AmiSecureBootSpecification.FfsFileHeaderBytes);
        FixSyntheticHeaderChecksum(file, AmiSecureBootSpecification.FfsFileHeaderBytes);

        Assert.IsTrue(UefiFfsFileParser.TryRead(
            file, 0, file.Length, AmiSecureBootSpecification.ErasedFlashByte, out _));

        file[^1] ^= byte.MaxValue;

        Assert.IsFalse(UefiFfsFileParser.TryRead(
            file, 0, file.Length, AmiSecureBootSpecification.ErasedFlashByte, out _));
    }

    [TestMethod]
    public void Ffs2RejectsSectionStyleExtendedSizeMarker()
    {
        byte[] file = new byte[AmiSecureBootSpecification.FfsExtendedFileHeaderBytes];
        AmiSecureBootSpecification.KekFile.ToByteArray().CopyTo(file, 0);
        file[AmiSecureBootSpecification.FfsTypeOffset] = AmiSecureBootSpecification.FfsFreeformFileType;
        file[AmiSecureBootSpecification.FfsAttributesOffset] = AmiSecureBootSpecification.FfsLargeFileAttribute;
        WriteU24(file, AmiSecureBootSpecification.FfsSizeOffset, AmiSecureBootSpecification.U24ExtendedSizeMarker);
        BinaryPrimitives.WriteUInt64LittleEndian(
            file.AsSpan(AmiSecureBootSpecification.FfsExtendedSizeOffset),
            checked((ulong)file.Length));
        file[AmiSecureBootSpecification.FfsStateOffset] = EncodeFfsState(
            AmiSecureBootSpecification.FfsDataValidPrerequisiteMask,
            AmiSecureBootSpecification.ErasedFlashByte);
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = AmiSecureBootSpecification.FfsFixedFileChecksum;
        FixSyntheticHeaderChecksum(file, AmiSecureBootSpecification.FfsExtendedFileHeaderBytes);

        bool parsed = UefiFfsFileParser.TryRead(
            file,
            0,
            file.Length,
            AmiSecureBootSpecification.ErasedFlashByte,
            out _);

        Assert.IsFalse(parsed);
    }

    [TestMethod]
    public void RandomX509GuidOccurrenceIsNotReportedAsIncompleteSignatureData()
    {
        byte[] data = new byte[BiosImageLoader.MinBiosImageBytes];
        EfiSignatureDatabaseSpecification.X509SignatureType.ToByteArray()
            .CopyTo(data, UefiFirmwareSpecification.FirmwareVolumeMinimumLengthBytes);

        SecureBootReport report = SecureBootInspector.Inspect(data);

        Assert.IsFalse(report.Incomplete);
        Assert.AreEqual(0, report.InvalidCertificateCount);
        Assert.HasCount(0, report.Certificates);
    }



    private static byte[] ReadActiveFfsFile(byte[] image, Guid guid)
    {
        var (offset, eraseByte) = FindActiveFfsFile(image, guid);
        Assert.IsTrue(UefiFfsFileParser.TryRead(image, offset, image.Length, eraseByte, out FfsFileHeaderInfo header));
        return image.AsSpan(offset, header.Size).ToArray();
    }

    private static (int Offset, byte EraseByte) FindActiveFfsFile(byte[] image, Guid guid)
    {
        BiosImage parsed = BiosImageLoader.Analyze(image);
        foreach (FirmwareVolume volume in parsed.Volumes)
        {
            int volumeOffset = checked((int)volume.Offset);
            int volumeEnd = checked(volumeOffset + (int)volume.Length);
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(
                image.AsSpan(volumeOffset + UefiFirmwareSpecification.FirmwareVolumeAttributesOffset));
            byte eraseByte = (attributes & UefiFirmwareSpecification.FirmwareVolumeErasePolarityMask) != 0
                ? byte.MaxValue
                : byte.MinValue;

            int search = volumeOffset;
            byte[] guidBytes = guid.ToByteArray();
            while (search <= volumeEnd - guidBytes.Length)
            {
                int relative = image.AsSpan(search, volumeEnd - search).IndexOf(guidBytes);
                if (relative < 0)
                {
                    break;
                }
                int candidate = checked(search + relative);
                if (UefiFfsFileParser.TryRead(image, candidate, volumeEnd, eraseByte, out FfsFileHeaderInfo header) &&
                    header.Guid == guid && header.State == FfsFileState.DataValid)
                {
                    return (candidate, eraseByte);
                }
                search = checked(candidate + guidBytes.Length);
            }
        }

        Assert.Fail($"Expected active FFS file {guid} in the firmware fixture.");
        return default;
    }

    private static byte EncodeFfsState(int logicalState, byte eraseByte)
    {
        byte value = checked((byte)logicalState);
        return eraseByte == byte.MaxValue ? unchecked((byte)~value) : value;
    }

    private static void FixSyntheticFileChecksum(Span<byte> file, int headerSize)
    {
        byte sum = 0;
        foreach (byte value in file[headerSize..])
        {
            sum = unchecked((byte)(sum + value));
        }
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = unchecked((byte)(0 - sum));
    }

    private static void FixSyntheticHeaderChecksum(Span<byte> file, int headerSize)
    {
        file[AmiSecureBootSpecification.FfsHeaderChecksumOffset] = 0;
        byte sum = 0;
        for (int index = 0; index < headerSize; index++)
        {
            if (index is AmiSecureBootSpecification.FfsFileChecksumOffset or AmiSecureBootSpecification.FfsStateOffset)
            {
                continue;
            }
            sum = unchecked((byte)(sum + file[index]));
        }
        file[AmiSecureBootSpecification.FfsHeaderChecksumOffset] = unchecked((byte)(0 - sum));
    }

    private static void WriteU24(Span<byte> data, int offset, int value)
    {
        data[offset] = unchecked((byte)value);
        data[offset + 1] = unchecked((byte)(value >> 8));
        data[offset + 2] = unchecked((byte)(value >> 16));
    }

    private static int FindGuidedLzmaSection(byte[] image, Guid definition)
    {
        byte[] guid = definition.ToByteArray();
        int search = 0;
        while (search <= image.Length - guid.Length)
        {
            int relative = image.AsSpan(search).IndexOf(guid);
            if (relative < 0)
            {
                break;
            }
            int guidOffset = checked(search + relative);
            int sectionStart = guidOffset - AmiSecureBootSpecification.GuidedSectionDefinitionOffset;
            if (sectionStart >= 0 &&
                image.Length - sectionStart >= AmiSecureBootSpecification.GuidedSectionHeaderBytes &&
                image[sectionStart + AmiSecureBootSpecification.SectionTypeOffset] == AmiSecureBootSpecification.GuidedSectionType)
            {
                int sectionSize = ReadU24(image, sectionStart);
                int dataOffset = BinaryPrimitives.ReadUInt16LittleEndian(
                    image.AsSpan(sectionStart + AmiSecureBootSpecification.GuidedSectionDataOffsetOffset));
                if (sectionSize != AmiSecureBootSpecification.U24ExtendedSizeMarker &&
                    sectionSize <= image.Length - sectionStart &&
                    dataOffset >= AmiSecureBootSpecification.GuidedSectionHeaderBytes &&
                    dataOffset <= sectionSize - AmiSecureBootSpecification.LzmaHeaderBytes)
                {
                    return sectionStart;
                }
            }

            search = checked(guidOffset + guid.Length);
        }

        Assert.Fail("Expected a structurally valid LZMA guided section in the firmware fixture.");
        return -1;
    }

    private static int ReadU24(ReadOnlySpan<byte> data, int offset) =>
        data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16;

    private static byte[] BuildX509SignatureList(byte[] certificate)
    {
        int signatureSize = checked(EfiSignatureDatabaseSpecification.SignatureOwnerBytes + certificate.Length);
        int listSize = checked(EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes + signatureSize);
        var data = new byte[listSize];
        EfiSignatureDatabaseSpecification.X509SignatureType.ToByteArray().CopyTo(data, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(EfiSignatureDatabaseSpecification.SignatureListSizeOffset),
            checked((uint)listSize));
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(EfiSignatureDatabaseSpecification.SignatureHeaderSizeOffset),
            0);
        BinaryPrimitives.WriteUInt32LittleEndian(
            data.AsSpan(EfiSignatureDatabaseSpecification.SignatureSizeOffset),
            checked((uint)signatureSize));
        EfiSignatureDatabaseSpecification.XeonV3ControlCertificateOwner.ToByteArray().CopyTo(
            data,
            EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes);
        certificate.CopyTo(
            data,
            EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes +
                EfiSignatureDatabaseSpecification.SignatureOwnerBytes);
        return data;
    }

    private static byte[] BuildSignatureList(Guid type, int payloadSize, int count)
    {
        int entrySize = EfiSignatureDatabaseSpecification.SignatureOwnerBytes + payloadSize;
        byte[] list = new byte[EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes + entrySize * count];
        type.ToByteArray().CopyTo(list, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(EfiSignatureDatabaseSpecification.SignatureListSizeOffset), (uint)list.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(EfiSignatureDatabaseSpecification.SignatureSizeOffset), (uint)entrySize);
        return list;
    }

    private static byte[] BuildAuthenticatedDbx(params byte[][] lists)
    {
        // Synthetic DER framing, sufficient for testing the pinned offline parser.
        byte[] certificate = [0x30, 0x03, 0x02, 0x01, 0x01];
        int payloadOffset = EfiSignatureDatabaseSpecification.AuthenticationHeaderBytes + certificate.Length;
        byte[] result = new byte[payloadOffset + lists.Sum(list => list.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(result, 2025);
        result[2] = 1;
        result[3] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(EfiSignatureDatabaseSpecification.AuthenticationTimeBytes),
            (uint)(EfiSignatureDatabaseSpecification.AuthenticationCertificateHeaderBytes + certificate.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(EfiSignatureDatabaseSpecification.AuthenticationCertificateRevisionOffset),
            EfiSignatureDatabaseSpecification.AuthenticationCertificateRevision);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(EfiSignatureDatabaseSpecification.AuthenticationCertificateKindOffset),
            EfiSignatureDatabaseSpecification.AuthenticationCertificateKind);
        EfiSignatureDatabaseSpecification.Pkcs7CertificateType.TryWriteBytes(
            result.AsSpan(EfiSignatureDatabaseSpecification.AuthenticationCertificateTypeOffset));
        certificate.CopyTo(result, EfiSignatureDatabaseSpecification.AuthenticationHeaderBytes);
        foreach (byte[] list in lists)
        {
            list.CopyTo(result, payloadOffset);
            payloadOffset += list.Length;
        }
        return result;
    }

    private static byte[] BuildDbxMutationImage(params byte[][] files)
    {
        int position = UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset +
            2 * UefiFirmwareSpecification.FirmwareVolumeBlockMapEntryBytes;
        byte[] image = FirmwareTests.Image(inverted: true);
        foreach (byte[] file in files)
        {
            file.CopyTo(image, position);
            position = UefiFfsVolumeScanner.Align(0, position + file.Length, AmiSecureBootSpecification.FfsAlignmentBytes);
        }
        return image;
    }

    private static byte[] BuildDatabaseVolume(params byte[][] files)
    {
        const int headerSize = UefiFirmwareSpecification.FirmwareVolumeBlockMapOffset +
            2 * UefiFirmwareSpecification.FirmwareVolumeBlockMapEntryBytes;
        int length = files.Aggregate(headerSize, (offset, file) =>
            UefiFfsVolumeScanner.Align(0, offset + file.Length, AmiSecureBootSpecification.FfsAlignmentBytes));
        byte[] volume = FirmwareTests.Image(length, inverted: true);
        int position = headerSize;
        foreach (byte[] file in files)
        {
            file.CopyTo(volume, position);
            position = UefiFfsVolumeScanner.Align(0, position + file.Length, AmiSecureBootSpecification.FfsAlignmentBytes);
        }
        return volume;
    }

    private static byte[] BuildDbxFile(params byte[][] lists) =>
        BuildSignatureDatabaseFile(AmiSecureBootSpecification.DbxFile, lists);

    private static byte[] BuildSignatureDatabaseFile(Guid guid, params byte[][] lists)
    {
        int headerSize = AmiSecureBootSpecification.FfsFileHeaderBytes;
        int sectionSize = AmiSecureBootSpecification.SectionHeaderBytes + lists.Sum(list => list.Length);
        byte[] file = new byte[headerSize + sectionSize];
        guid.ToByteArray().CopyTo(file, 0);
        file[AmiSecureBootSpecification.FfsTypeOffset] = AmiSecureBootSpecification.FfsFreeformFileType;
        file[AmiSecureBootSpecification.FfsFileChecksumOffset] = AmiSecureBootSpecification.FfsFixedFileChecksum;
        file[AmiSecureBootSpecification.FfsStateOffset] = EncodeFfsState(
            AmiSecureBootSpecification.FfsDataValidPrerequisiteMask, AmiSecureBootSpecification.ErasedFlashByte);
        WriteU24(file, AmiSecureBootSpecification.FfsSizeOffset, file.Length);
        WriteU24(file, headerSize, sectionSize);
        file[headerSize + AmiSecureBootSpecification.SectionTypeOffset] = AmiSecureBootSpecification.RawSectionType;
        int position = headerSize + AmiSecureBootSpecification.SectionHeaderBytes;
        foreach (byte[] list in lists)
        {
            list.CopyTo(file, position);
            position += list.Length;
        }
        FixSyntheticHeaderChecksum(file, headerSize);
        return file;
    }

    private static string FindDangerousCertificateFixture(string name)
    {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            string candidate = Path.Combine(folder.FullName, "tests", "DangerousSecureBootCerts", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException(name);
    }

    private static string FindFixture(string name)
    {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            string candidate = Path.Combine(folder.FullName, "tests", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException(name);
    }
}
