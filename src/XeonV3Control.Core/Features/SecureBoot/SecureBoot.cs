using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SharpCompress.Compressors.LZMA;

namespace XeonV3Control.Core;

public sealed record BundledCertificate(
    string File,
    string Role,
    string Sha256,
    bool Modern,
    string DisplayName);

internal sealed record BundledCertificateCatalogEntry(string File, string Role, string Sha256, bool Modern);
internal sealed record KnownCertificateIdentity(
    string Sha256,
    bool OfficialMicrosoft,
    bool Modern,
    bool TestKey,
    bool Dangerous);

public enum CertificateSignatureStatus
{
    IssuerUnavailable,
    Verified,
    Invalid,
    UnsupportedAlgorithm
}

public enum CertificateSignatureAlgorithmStatus
{
    Strong,
    Weak,
    Unsupported
}

public sealed record FirmwareCertificate(
    string Name,
    string Sha256,
    DateTime NotBeforeUtc,
    DateTime ExpiresUtc,
    bool OfficialMicrosoft,
    bool Modern,
    bool TestKey,
    bool Dangerous,
    string Location,
    string SignatureAlgorithm,
    string PublicKeyAlgorithm,
    int PublicKeyBits,
    bool StrongPublicKey,
    CertificateSignatureAlgorithmStatus SignatureAlgorithmStatus,
    CertificateSignatureStatus SignatureStatus)
{
    // SubjectName equals IssuerName. A self-issued certificate whose self-signature
    // does not verify is not the same as a certificate signed by an external CA.
    public bool SelfIssued { get; init; } = true;
}

public sealed record SecureBootReport(
    IReadOnlyList<FirmwareCertificate> Certificates,
    IReadOnlyList<BundledCertificate> Missing2023,
    bool Incomplete,
    int InvalidCertificateCount)
{
    public static SecureBootReport Empty { get; } = new([], [], false, 0);
    public bool DbxFound { get; init; }
    public int DbxX509Count { get; init; }
    public int DbxSha256Count { get; init; }
    public int DbxSha1Count { get; init; }
    public int DbxUnknownCount { get; init; }
    public IReadOnlyList<(Guid File, IReadOnlyList<string> Types)> UnknownSignatureDatabases { get; init; } = [];
    public bool HasLegacy => Certificates.Any(certificate => certificate.OfficialMicrosoft && !certificate.Modern);
    public bool HasRemovableLegacyCertificates { get; init; }
    // Microsoft 2011 compatibility CAs deliberately retained in db after repair.
    // They are expired, but not revoked, and must not be reported as a problem.
    public IReadOnlySet<string> RetainedCompatibilityCertificates { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);
    public bool IsRetainedCompatibility(FirmwareCertificate certificate) =>
        RetainedCompatibilityCertificates.Contains(certificate.Sha256);
    public bool HasUnretainedLegacy => Certificates.Any(certificate =>
        certificate.OfficialMicrosoft && !certificate.Modern && !IsRetainedCompatibility(certificate));
    public bool HasTestKey => Certificates.Any(certificate => certificate.TestKey);
    public bool HasDangerousCertificate => Certificates.Any(certificate => certificate.Dangerous);
    public bool HasDangerousNonTestCertificate => Certificates.Any(certificate => certificate.Dangerous && !certificate.TestKey);
    public bool HasCertificateIntegrityFailure => InvalidCertificateCount > 0 ||
        Certificates.Any(certificate => certificate.SignatureStatus == CertificateSignatureStatus.Invalid);
    public bool HasCertificateCryptographicWarning => Certificates.Any(certificate =>
        !certificate.StrongPublicKey ||
        certificate.SignatureAlgorithmStatus != CertificateSignatureAlgorithmStatus.Strong);
}

/// <summary>Inspects stored EFI signature lists, not the running machine's trust state.</summary>
public static class SecureBootInspector
{
    private static readonly byte[] X509Type = EfiSignatureDatabaseSpecification.X509SignatureType.ToByteArray();
    private static readonly byte[] LzmaType = AmiSecureBootSpecification.LzmaGuidedSectionDefinition.ToByteArray();
    private static readonly byte[] DbxFileName = AmiSecureBootSpecification.DbxFile.ToByteArray();
    private static readonly IReadOnlyList<BundledCertificate> CatalogValue = LoadCatalog();
    private static readonly IReadOnlyDictionary<string, BundledCertificate> CatalogByHash =
        CatalogValue.ToDictionary(certificate => certificate.Sha256, StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, KnownCertificateIdentity> KnownIdentities = LoadKnownIdentities();

    public static IReadOnlyList<BundledCertificate> Catalog => CatalogValue;

    private static byte[] Resource(string file)
    {
        if (string.IsNullOrWhiteSpace(file) ||
            !string.Equals(file, Path.GetFileName(file), StringComparison.Ordinal))
        {
            throw new InvalidDataException(OperationError.CertificateCatalog);
        }

        using Stream stream = typeof(SecureBootInspector).Assembly.GetManifestResourceStream(SecureBootCertificateResources.Prefix + file)
            ?? throw new InvalidDataException(OperationError.CertificateCatalog);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    public static byte[] CertificateBytes(BundledCertificate item)
    {
        ArgumentNullException.ThrowIfNull(item);
        byte[] bytes = Resource(item.File);
        if (!Sha256Identity.Matches(bytes, item.Sha256))
        {
            throw new CryptographicException(OperationError.CertificateHash);
        }
        return bytes;
    }

    public static SecureBootReport Inspect(ReadOnlySpan<byte> image, CancellationToken token = default)
    {
        var found = new Dictionary<string, FirmwareCertificate>(StringComparer.Ordinal);
        var foundDer = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var unknownDatabases = new Dictionary<Guid, HashSet<string>>();
        bool incomplete = false;
        int invalidCertificates = 0;
        int expansionBudget = SecureBootInspectionPolicy.TotalExpansionBudgetBytes;
        int sections = 0;
        int lists = 0;
        int certificateEntries = 0;
        bool dbxFound = false;
        int dbxX509 = 0;
        int dbxSha256 = 0;
        int dbxSha1 = 0;
        int dbxUnknown = 0;

        Scan(image, SecureBootCertificateResources.RootLocation, 0);
        ResolveCertificateChains(found, foundDer, token, ref incomplete);

        return new SecureBootReport(
            found.Values
                .OrderByDescending(certificate => certificate.OfficialMicrosoft)
                .ThenBy(certificate => certificate.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CatalogValue.Where(certificate => certificate.Modern && !found.ContainsKey(certificate.Sha256)).ToArray(),
            incomplete,
            invalidCertificates)
        {
            DbxFound = dbxFound,
            DbxX509Count = dbxX509,
            DbxSha256Count = dbxSha256,
            DbxSha1Count = dbxSha1,
            DbxUnknownCount = dbxUnknown,
            UnknownSignatureDatabases = unknownDatabases
                .OrderBy(database => database.Key)
                .Select(database => (database.Key, (IReadOnlyList<string>)database.Value.Order(StringComparer.Ordinal).ToArray()))
                .ToArray()
        };

        void Scan(ReadOnlySpan<byte> data, string location, int depth, Guid? unknownFile = null)
        {
            var compressedOwners = new Dictionary<int, Guid>();
            if (unknownFile is Guid owner)
            {
                ScanUnknownFileContents(data, owner, 0, compressedOwners);
            }
            ScanUnknownDatabases(data, compressedOwners);

            int start = 0;
            int search = 0;
            while (search <= data.Length - DbxFileName.Length)
            {
                token.ThrowIfCancellationRequested();
                int match = data[search..].IndexOf(DbxFileName);
                if (match < 0)
                {
                    break;
                }

                int offset = search + match;
                search = offset + DbxFileName.Length;
                if ((!UefiFfsFileParser.TryRead(data, offset, data.Length, byte.MaxValue, out FfsFileHeaderInfo file) &&
                     !UefiFfsFileParser.TryRead(data, offset, data.Length, byte.MinValue, out file)) ||
                    file.Type != AmiSecureBootSpecification.FfsFreeformFileType)
                {
                    continue;
                }

                // Revoked X.509 entries must never satisfy the trusted certificate inventory.
                ScanOrdinaryData(data[start..offset], location, depth, start, compressedOwners);
                if (file.State == FfsFileState.DataValid)
                {
                    dbxFound = true;
                    ScanDbxSection(data.Slice(offset + file.HeaderSize, file.Size - file.HeaderSize), depth);
                }
                else if (file.State != FfsFileState.Deleted)
                {
                    incomplete = true;
                }
                start = search = offset + file.Size;
            }

            ScanOrdinaryData(data[start..], location, depth, start, compressedOwners);
        }

        void ScanOrdinaryData(ReadOnlySpan<byte> data, string location, int depth, int baseOffset,
            IReadOnlyDictionary<int, Guid> compressedOwners)
        {
            ScanSignatureLists(data, location, baseOffset);
            ScanCompressedSections(data, location, depth, baseOffset, compressedOwners);
        }

        void ScanUnknownDatabases(ReadOnlySpan<byte> data, Dictionary<int, Guid> compressedOwners)
        {
            int search = UefiFirmwareSpecification.FirmwareVolumeSignatureOffset;
            int volumeCount = 0;
            while (search <= data.Length - UefiFirmwareSpecification.FirmwareVolumeSignature.Length)
            {
                token.ThrowIfCancellationRequested();
                int match = data[search..].IndexOf(UefiFirmwareSpecification.FirmwareVolumeSignature);
                if (match < 0)
                {
                    break;
                }

                int start = search + match - UefiFirmwareSpecification.FirmwareVolumeSignatureOffset;
                search += match + UefiFirmwareSpecification.FirmwareVolumeSignature.Length;
                FirmwareVolume? volume = BiosImageLoader.ReadFirmwareVolumeHeader(data[start..], start, out _, out _);
                if (volume is null || !volume.HeaderChecksumValid)
                {
                    continue;
                }
                if (++volumeCount > UefiFirmwareSpecification.MaximumFirmwareVolumes)
                {
                    break;
                }

                // Only volumes containing an established Secure Boot database provide context
                // for identifying additional database files.
                UefiFfsVolumeScanner.TryReadFiles(data, volume, token, out _, out IReadOnlyList<UefiFfsFileLocation> files);
                if (!files.Any(file => file.State == FfsFileState.DataValid &&
                    AmiSecureBootSpecification.IsKnownDatabaseFile(file.Guid)))
                {
                    continue;
                }

                foreach (UefiFfsFileLocation file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.State != FfsFileState.DataValid || file.Type == UefiPiCode.FfsPad ||
                        AmiSecureBootSpecification.IsKnownDatabaseFile(file.Guid))
                    {
                        continue;
                    }

                    int payloadStart = file.Offset + file.HeaderSize;
                    ScanUnknownFileContents(data.Slice(payloadStart, file.Size - file.HeaderSize),
                        file.Guid, payloadStart, compressedOwners);
                }
            }
        }

        void ScanUnknownFileContents(ReadOnlySpan<byte> data, Guid file, int baseOffset,
            Dictionary<int, Guid> compressedOwners)
        {
            if (ScanUnknownLists(data, file) ||
                !AmiLzmaFfsEditor.TryReadSections(data, out IReadOnlyList<AmiLzmaFfsEditor.SectionInfo> fileSections, token))
            {
                return;
            }

            foreach (AmiLzmaFfsEditor.SectionInfo section in fileSections)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> payload = data.Slice(section.Offset + section.HeaderSize, section.Size - section.HeaderSize);
                if (section.Type == AmiSecureBootSpecification.RawSectionType)
                {
                    ScanUnknownLists(payload, file);
                }
                else if (section.Type == AmiSecureBootSpecification.GuidedSectionType &&
                    section.HeaderSize == AmiSecureBootSpecification.SectionHeaderBytes && payload.StartsWith(LzmaType))
                {
                    // Reuse the existing decompression traversal and its resource limits.
                    compressedOwners[baseOffset + section.Offset] = file;
                }
            }
        }

        bool ScanUnknownLists(ReadOnlySpan<byte> data, Guid file)
        {
            if (!TryGetSignatureLists(data, out data) || data.IsEmpty)
            {
                return false;
            }

            var types = new HashSet<string>(StringComparer.Ordinal);
            int listCount = 0;
            while (!data.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                if (data.Length < EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes ||
                    ++listCount > SecureBootInspectionPolicy.MaximumSignatureLists)
                {
                    return false;
                }

                var type = new Guid(data[..EfiSignatureDatabaseSpecification.SignatureOwnerBytes]);
                uint listSize = ReadUInt32(data, EfiSignatureDatabaseSpecification.SignatureListSizeOffset);
                uint headerSize = ReadUInt32(data, EfiSignatureDatabaseSpecification.SignatureHeaderSizeOffset);
                uint signatureSize = ReadUInt32(data, EfiSignatureDatabaseSpecification.SignatureSizeOffset);
                if (type == Guid.Empty ||
                    !EfiSignatureListValidation.IsValidTypedList(type, data.Length, listSize, headerSize, signatureSize) ||
                    listSize - EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes - headerSize == 0)
                {
                    return false;
                }

                types.Add(type == EfiSignatureDatabaseSpecification.X509SignatureType ? "X509" :
                    type == EfiSignatureDatabaseSpecification.Sha256SignatureType ? "SHA256" :
                    type == EfiSignatureDatabaseSpecification.Sha1SignatureType ? "SHA1" : "Unknown");
                data = data[(int)listSize..];
            }

            if (!unknownDatabases.TryGetValue(file, out HashSet<string>? existing))
            {
                unknownDatabases.Add(file, types);
            }
            else
            {
                existing.UnionWith(types);
            }
            return true;
        }

        void ScanDbxSection(ReadOnlySpan<byte> section, int depth)
        {
            if (section.Length < AmiSecureBootSpecification.SectionHeaderBytes ||
                section.Length == AmiSecureBootSpecification.U24ExtendedSizeMarker ||
                ReadU24(section, 0) != section.Length)
            {
                incomplete = true;
                return;
            }

            switch (section[AmiSecureBootSpecification.SectionTypeOffset])
            {
                case AmiSecureBootSpecification.RawSectionType:
                    ScanDbxLists(section[AmiSecureBootSpecification.SectionHeaderBytes..]);
                    break;
                case AmiSecureBootSpecification.GuidedSectionType when
                    section.Length >= AmiSecureBootSpecification.GuidedSectionHeaderBytes &&
                    section.Slice(AmiSecureBootSpecification.GuidedSectionDefinitionOffset, LzmaType.Length).SequenceEqual(LzmaType):
                    byte[]? expanded = ExpandSection(section, depth);
                    if (expanded is not null)
                    {
                        ScanDbxSection(expanded, depth + 1);
                    }
                    break;
                default:
                    incomplete = true;
                    break;
            }
        }

        void ScanDbxLists(ReadOnlySpan<byte> data)
        {
            if (!TryGetSignatureLists(data, out data))
            {
                incomplete = true;
                return;
            }

            while (!data.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                if (data.Length < EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes)
                {
                    incomplete = true;
                    return;
                }

                var type = new Guid(data[..EfiSignatureDatabaseSpecification.SignatureOwnerBytes]);
                uint listSize = ReadUInt32(data, EfiSignatureDatabaseSpecification.SignatureListSizeOffset);
                uint headerSize = ReadUInt32(data, EfiSignatureDatabaseSpecification.SignatureHeaderSizeOffset);
                uint signatureSize = ReadUInt32(data, EfiSignatureDatabaseSpecification.SignatureSizeOffset);
                if (!EfiSignatureListValidation.IsValidTypedList(type, data.Length, listSize, headerSize, signatureSize))
                {
                    incomplete = true;
                    return;
                }

                int count = (int)((listSize - EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes - headerSize) / signatureSize);
                if (++lists > SecureBootInspectionPolicy.MaximumSignatureLists ||
                    count > SecureBootInspectionPolicy.MaximumCertificateEntries - certificateEntries)
                {
                    incomplete = true;
                    return;
                }

                certificateEntries += count;
                if (type == EfiSignatureDatabaseSpecification.X509SignatureType)
                {
                    dbxX509 += count;
                }
                else if (type == EfiSignatureDatabaseSpecification.Sha256SignatureType)
                {
                    dbxSha256 += count;
                }
                else if (type == EfiSignatureDatabaseSpecification.Sha1SignatureType)
                {
                    dbxSha1 += count;
                }
                else
                {
                    dbxUnknown += count;
                }

                data = data[(int)listSize..];
            }
        }

        void ScanSignatureLists(ReadOnlySpan<byte> data, string location, int baseOffset)
        {
            int position = 0;
            while (position <= data.Length - EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes)
            {
                token.ThrowIfCancellationRequested();
                int match = data[position..].IndexOf(X509Type);
                if (match < 0)
                {
                    break;
                }

                int start = position + match;
                position = start + EfiSignatureDatabaseSpecification.SignatureOwnerBytes;
                if (data.Length - start < EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes)
                {
                    continue;
                }

                ReadOnlySpan<byte> list = data[start..];
                uint listSize = ReadUInt32(list, EfiSignatureDatabaseSpecification.SignatureListSizeOffset);
                uint headerSize = ReadUInt32(list, EfiSignatureDatabaseSpecification.SignatureHeaderSizeOffset);
                uint signatureSize = ReadUInt32(list, EfiSignatureDatabaseSpecification.SignatureSizeOffset);

                // The GUID is searched in untrusted firmware bytes and may occur inside unrelated data.
                // Only structurally valid EFI_SIGNATURE_LIST candidates consume the parsing budget.
                if (!EfiSignatureListValidation.IsValidX509List(list.Length, listSize, headerSize, signatureSize))
                {
                    continue;
                }

                if (++lists > SecureBootInspectionPolicy.MaximumSignatureLists)
                {
                    incomplete = true;
                    return;
                }

                int listEnd = checked((int)listSize);
                int entrySize = checked((int)signatureSize);
                int entryOffset = EfiSignatureDatabaseSpecification.SignatureListFixedHeaderBytes + checked((int)headerSize);
                for (; entryOffset < listEnd; entryOffset += entrySize)
                {
                    token.ThrowIfCancellationRequested();
                    if (++certificateEntries > SecureBootInspectionPolicy.MaximumCertificateEntries)
                    {
                        incomplete = true;
                        return;
                    }

                    try
                    {
                        ReadOnlySpan<byte> der = list.Slice(
                            entryOffset + EfiSignatureDatabaseSpecification.SignatureOwnerBytes,
                            entrySize - EfiSignatureDatabaseSpecification.SignatureOwnerBytes);
                        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(der);
                        string hash = Convert.ToHexString(SHA256.HashData(der));
                        CatalogByHash.TryGetValue(hash, out BundledCertificate? bundled);
                        KnownIdentities.TryGetValue(hash, out KnownCertificateIdentity? known);
                        string signatureOid = certificate.SignatureAlgorithm.Value ?? string.Empty;
                        ValidateCertificateExtensions(certificate);
                        (string keyAlgorithm, int keyBits, bool strongKey) = PublicKeyInfo(certificate);
                        // Exact identities make known field samples deterministic, while conservative metadata
                        // heuristics catch future reissued test/development keys without deleting arbitrary OEM CAs.
                        bool testKey = known?.TestKey == true || HasExplicitUnsafeMarker(certificate);
                        bool dangerous = known?.Dangerous == true || testKey || LooksLikeBootloaderDevelopmentCertificate(certificate);

                        found.TryAdd(hash, new FirmwareCertificate(
                            CertificateDisplayName(certificate, hash),
                            hash,
                            certificate.NotBefore.ToUniversalTime(),
                            certificate.NotAfter.ToUniversalTime(),
                            bundled is not null || known?.OfficialMicrosoft == true,
                            bundled?.Modern ?? known?.Modern ?? false,
                            testKey,
                            dangerous,
                            FormatLocation(location, baseOffset + start + entryOffset + EfiSignatureDatabaseSpecification.SignatureOwnerBytes),
                            certificate.SignatureAlgorithm.FriendlyName ?? signatureOid,
                            keyAlgorithm,
                            keyBits,
                            strongKey,
                            CertificateSignatureAlgorithms.Classify(signatureOid),
                            VerifySelfSignature(certificate, signatureOid))
                        {
                            SelfIssued = SelfIssued(certificate)
                        });
                        foundDer.TryAdd(hash, der.ToArray());
                    }
                    catch (Exception error) when (error is CryptographicException or ArgumentException)
                    {
                        invalidCertificates++;
                        incomplete = true;
                    }
                }

                position = start + listEnd;
            }
        }

        void ScanCompressedSections(ReadOnlySpan<byte> data, string location, int depth, int baseOffset,
            IReadOnlyDictionary<int, Guid> compressedOwners)
        {
            int position = 0;
            while (position <= data.Length - AmiSecureBootSpecification.GuidedSectionDefinitionBytes)
            {
                token.ThrowIfCancellationRequested();
                int match = data[position..].IndexOf(LzmaType);
                if (match < 0)
                {
                    break;
                }

                int guidOffset = position + match;
                position = guidOffset + AmiSecureBootSpecification.GuidedSectionDefinitionBytes;
                int sectionStart = guidOffset - AmiSecureBootSpecification.GuidedSectionDefinitionOffset;
                if (sectionStart < 0 ||
                    data.Length - sectionStart < AmiSecureBootSpecification.GuidedSectionHeaderBytes ||
                    data[sectionStart + AmiSecureBootSpecification.SectionTypeOffset] != AmiSecureBootSpecification.GuidedSectionType)
                {
                    continue;
                }

                int sectionSize = ReadU24(data, sectionStart);
                if (sectionSize == AmiSecureBootSpecification.U24ExtendedSizeMarker ||
                    sectionSize > data.Length - sectionStart ||
                    sectionSize < AmiSecureBootSpecification.GuidedSectionHeaderBytes)
                {
                    incomplete = true;
                    continue;
                }

                byte[]? expanded = ExpandSection(data.Slice(sectionStart, sectionSize), depth);
                if (expanded is not null)
                {
                    Guid? owner = compressedOwners.TryGetValue(baseOffset + sectionStart, out Guid file) ? file : null;
                    Scan(expanded, FormatCompressedLocation(location, baseOffset + sectionStart), depth + 1, owner);
                }
            }
        }

        byte[]? ExpandSection(ReadOnlySpan<byte> section, int depth)
        {
            int dataOffset = BinaryPrimitives.ReadUInt16LittleEndian(
                section[AmiSecureBootSpecification.GuidedSectionDataOffsetOffset..]);
            if (dataOffset < AmiSecureBootSpecification.GuidedSectionHeaderBytes ||
                dataOffset > section.Length - AmiSecureBootSpecification.LzmaHeaderBytes)
            {
                incomplete = true;
                return null;
            }

            ReadOnlySpan<byte> payload = section[dataOffset..];
            long expandedLength = BinaryPrimitives.ReadInt64LittleEndian(
                payload[AmiSecureBootSpecification.LzmaUncompressedSizeOffset..]);
            uint dictionarySize = ReadUInt32(payload, AmiSecureBootSpecification.LzmaDictionarySizeOffset);

            if (depth >= SecureBootInspectionPolicy.MaximumCompressionDepth ||
                ++sections > SecureBootInspectionPolicy.MaximumCompressedSections ||
                expandedLength < 1 ||
                expandedLength > SecureBootInspectionPolicy.MaximumExpandedSectionBytes ||
                expandedLength > expansionBudget ||
                dictionarySize > SecureBootInspectionPolicy.MaximumExpandedSectionBytes ||
                payload[0] > AmiSecureBootSpecification.MaximumValidLzmaPropertiesByte)
            {
                incomplete = true;
                return null;
            }

            expansionBudget -= checked((int)expandedLength);
            try
            {
                using var input = new MemoryStream(payload[AmiSecureBootSpecification.LzmaHeaderBytes..].ToArray(), writable: false);
                using var decoder = LzmaStream.Create(
                    payload[..AmiSecureBootSpecification.LzmaPropertiesBytes].ToArray(),
                    input,
                    input.Length,
                    expandedLength);
                var expanded = new byte[checked((int)expandedLength)];
                ReadExactly(decoder, expanded, token);
                return expanded;
            }
            catch (Exception error) when (IsExpectedCompressionFailure(error))
            {
                incomplete = true;
                return null;
            }
        }
    }

    private static bool TryGetSignatureLists(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> lists)
    {
        lists = data;
        // AMI stores authenticated variable updates as well as plain signature databases.
        if (data.Length >= EfiSignatureDatabaseSpecification.AuthenticationHeaderBytes &&
            new Guid(data.Slice(EfiSignatureDatabaseSpecification.AuthenticationCertificateTypeOffset,
                EfiSignatureDatabaseSpecification.SignatureOwnerBytes)) == EfiSignatureDatabaseSpecification.Pkcs7CertificateType)
        {
            const int timeBytes = EfiSignatureDatabaseSpecification.AuthenticationTimeBytes;
            uint certificateLength = ReadUInt32(data, timeBytes);
            if (certificateLength < EfiSignatureDatabaseSpecification.AuthenticationCertificateHeaderBytes ||
                certificateLength > data.Length - timeBytes ||
                BinaryPrimitives.ReadUInt16LittleEndian(data[EfiSignatureDatabaseSpecification.AuthenticationCertificateRevisionOffset..]) !=
                    EfiSignatureDatabaseSpecification.AuthenticationCertificateRevision ||
                BinaryPrimitives.ReadUInt16LittleEndian(data[EfiSignatureDatabaseSpecification.AuthenticationCertificateKindOffset..]) !=
                    EfiSignatureDatabaseSpecification.AuthenticationCertificateKind)
            {
                return false;
            }
            lists = data[(timeBytes + (int)certificateLength)..];
        }
        return true;
    }

    private static void ReadExactly(Stream input, Span<byte> output, CancellationToken token)
    {
        int written = 0;
        while (written < output.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(output[written..Math.Min(output.Length, written + SecureBootInspectionPolicy.DecoderReadBufferBytes)]);
            if (count == 0)
            {
                throw new InvalidDataException(OperationError.CompressedSectionTruncated);
            }
            written += count;
        }
    }

    private static bool IsExpectedCompressionFailure(Exception error) =>
        FirmwareCompressionFailure.IsMalformedInput(error);


    private static bool HasExplicitUnsafeMarker(X509Certificate2 certificate)
    {
        string identity = string.Join(' ', certificate.Subject, certificate.Issuer, CertificateDisplayName(certificate, string.Empty));
        string normalized = identity.ToUpperInvariant();
        if (normalized.Contains("DO NOT TRUST", StringComparison.Ordinal))
        {
            return true;
        }

        string[] tokens = normalized
            .Split([' ', ',', '=', '-', '_', '/', '\\', '(', ')', '[', ']', ':', ';'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(token => token is "TEST" or "DEBUG" or "DEVELOPMENT" or "DEMO" or "SAMPLE");
    }

    private static bool LooksLikeBootloaderDevelopmentCertificate(X509Certificate2 certificate)
    {
        if (!SelfIssued(certificate) ||
            !HasCertificateAuthorityConstraint(certificate) ||
            !HasCodeSigningEnhancedKeyUsage(certificate) ||
            VerifySelfSignature(certificate, certificate.SignatureAlgorithm.Value ?? string.Empty) !=
                CertificateSignatureStatus.Verified)
        {
            return false;
        }

        string simpleName = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false).Trim();
        if (simpleName.Length == 0)
        {
            return false;
        }

        string[] tokens = simpleName
            .ToUpperInvariant()
            .Split([' ', '-', '_', '/', '\\', '.', ':'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(token => token is "GRUB" or "SHIM" or "BOOTLOADER");
    }

    private static void ValidateCertificateExtensions(X509Certificate2 certificate)
    {
        foreach (X509Extension extension in certificate.Extensions)
        {
            switch (extension)
            {
                case X509BasicConstraintsExtension constraints:
                    _ = constraints.CertificateAuthority;
                    _ = constraints.HasPathLengthConstraint;
                    _ = constraints.PathLengthConstraint;
                    if (!constraints.CertificateAuthority && constraints.HasPathLengthConstraint)
                    {
                        throw new CryptographicException(OperationError.CertificateVerification);
                    }
                    break;
                case X509KeyUsageExtension usage:
                    _ = usage.KeyUsages;
                    break;
                case X509EnhancedKeyUsageExtension enhanced:
                    foreach (Oid oid in enhanced.EnhancedKeyUsages)
                    {
                        _ = oid.Value;
                    }
                    break;
            }
        }
    }

    private static bool HasCertificateAuthorityConstraint(X509Certificate2 certificate)
    {
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (extension is X509BasicConstraintsExtension constraints)
            {
                return constraints.CertificateAuthority;
            }
        }
        return false;
    }

    private static bool AllowsCertificateSigning(X509Certificate2 certificate)
    {
        const X509KeyUsageFlags keyCertSign = X509KeyUsageFlags.KeyCertSign;
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (extension is X509KeyUsageExtension usage)
            {
                return (usage.KeyUsages & keyCertSign) != 0;
            }
        }
        // RFC 5280: an absent KeyUsage extension does not restrict the CA certificate.
        return true;
    }

    private static bool HasCodeSigningEnhancedKeyUsage(X509Certificate2 certificate)
    {
        const string codeSigningOid = "1.3.6.1.5.5.7.3.3";
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (extension is not X509EnhancedKeyUsageExtension usage)
            {
                continue;
            }
            foreach (Oid oid in usage.EnhancedKeyUsages)
            {
                if (string.Equals(oid.Value, codeSigningOid, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static (string Algorithm, int Bits, bool Strong) PublicKeyInfo(X509Certificate2 certificate)
    {
        using (RSA? rsa = certificate.GetRSAPublicKey())
        {
            if (rsa is not null)
            {
                return ("RSA", rsa.KeySize, rsa.KeySize >= SecureBootInspectionPolicy.MinimumRsaBits);
            }
        }

        using (ECDsa? ecdsa = certificate.GetECDsaPublicKey())
        {
            if (ecdsa is not null)
            {
                return ("ECDSA", ecdsa.KeySize, ecdsa.KeySize >= SecureBootInspectionPolicy.MinimumEcdsaBits);
            }
        }

        using (DSA? dsa = certificate.GetDSAPublicKey())
        {
            if (dsa is not null)
            {
                return ("DSA", dsa.KeySize, dsa.KeySize >= SecureBootInspectionPolicy.MinimumDsaBits);
            }
        }

        return (certificate.PublicKey.Oid.FriendlyName ?? certificate.PublicKey.Oid.Value ?? "?", 0, false);
    }

    private enum SignatureVerification
    {
        Verified,
        Mismatch,
        Invalid,
        Unsupported
    }

    private static void ResolveCertificateChains(
        Dictionary<string, FirmwareCertificate> found,
        IReadOnlyDictionary<string, byte[]> ders,
        CancellationToken token,
        ref bool incomplete)
    {
        if (found.Count == 0 || ders.Count == 0)
        {
            return;
        }
        bool localIncomplete = incomplete;
        var parsed = new Dictionary<string, X509Certificate2>(StringComparer.Ordinal);
        try
        {
            foreach (KeyValuePair<string, byte[]> item in ders)
            {
                try
                {
                    parsed[item.Key] = X509CertificateLoader.LoadCertificate(item.Value);
                }
                catch (Exception error) when (error is CryptographicException or ArgumentException)
                {
                    // Already accounted as an invalid certificate by the scanner.
                }
            }
            var invalidForChain = new HashSet<string>(StringComparer.Ordinal);
            var issuersBySubject = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var constraints = new Dictionary<string, (bool IsCa, int? PathLength)>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, X509Certificate2> item in parsed)
            {
                try
                {
                    bool isCa = HasCertificateAuthorityConstraint(item.Value);
                    int? pathLength = null;
                    if (isCa)
                    {
                        foreach (X509Extension extension in item.Value.Extensions)
                        {
                            if (extension is X509BasicConstraintsExtension basic &&
                                basic.HasPathLengthConstraint)
                            {
                                pathLength = basic.PathLengthConstraint;
                                break;
                            }
                        }
                    }
                    constraints[item.Key] = (isCa, pathLength);
                    if (!isCa || !AllowsCertificateSigning(item.Value))
                    {
                        continue;
                    }
                    string subject = CanonicalName(item.Value.SubjectName.RawData);
                    if (!issuersBySubject.TryGetValue(subject, out List<string>? candidates))
                    {
                        candidates = [];
                        issuersBySubject.Add(subject, candidates);
                    }
                    candidates.Add(item.Key);
                }
                catch (Exception error) when (error is CryptographicException or ArgumentException)
                {
                    invalidForChain.Add(item.Key);
                    localIncomplete = true;
                }
            }
            foreach (List<string> candidates in issuersBySubject.Values)
            {
                candidates.Sort(StringComparer.Ordinal);
            }

            var initialStatuses = new Dictionary<string, CertificateSignatureStatus>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, FirmwareCertificate> item in found)
            {
                try
                {
                    if (invalidForChain.Contains(item.Key))
                    {
                        initialStatuses[item.Key] = CertificateSignatureStatus.Invalid;
                        continue;
                    }
                    X509Certificate2 certificate = parsed[item.Key];
                    if (!SelfIssued(certificate))
                    {
                        initialStatuses[item.Key] = CertificateSignatureStatus.IssuerUnavailable;
                        continue;
                    }
                    initialStatuses[item.Key] = CheckCertificateSignature(
                        certificate, certificate, certificate.SignatureAlgorithm.Value ?? string.Empty) switch
                    {
                        SignatureVerification.Verified => CertificateSignatureStatus.Verified,
                        SignatureVerification.Unsupported => CertificateSignatureStatus.UnsupportedAlgorithm,
                        SignatureVerification.Invalid => CertificateSignatureStatus.Invalid,
                        // Self-issued is not proof of self-signature (CA key rollover).
                        _ => CertificateSignatureStatus.IssuerUnavailable
                    };
                }
                catch (Exception error) when (error is CryptographicException or ArgumentException)
                {
                    initialStatuses[item.Key] = CertificateSignatureStatus.Invalid;
                }
            }

            var edgeResults = new Dictionary<(string Child, string Issuer), SignatureVerification>();
            int attempts = 0;
            int operations = 0;
            int maximumOperations = SecureBootInspectionPolicy.MaximumCertificateEntries * 16;
            bool globalLimitHit = false;

            CertificateSignatureStatus Resolve(string targetHash)
            {
                bool chainInvalid = false;
                bool sawUnsupported = false;
                bool limitHit = false;
                var visited = new HashSet<string>(StringComparer.Ordinal) { targetHash };

                bool Validate(string currentHash, int belowCurrent, int depth, bool trustedPath)
                {
                    token.ThrowIfCancellationRequested();
                    if (globalLimitHit || operations >= maximumOperations)
                    {
                        globalLimitHit = true;
                        localIncomplete = true;
                        limitHit = true;
                        return false;
                    }
                    ++operations;
                    if (depth > 256)
                    {
                        localIncomplete = true;
                        limitHit = true;
                        return false;
                    }
                    if (initialStatuses[currentHash] == CertificateSignatureStatus.Verified)
                    {
                        return true;
                    }
                    if (initialStatuses[currentHash] == CertificateSignatureStatus.Invalid)
                    {
                        chainInvalid = true;
                        return false;
                    }
                    if (initialStatuses[currentHash] == CertificateSignatureStatus.UnsupportedAlgorithm)
                    {
                        sawUnsupported = true;
                        return false;
                    }
                    X509Certificate2 current = parsed[currentHash];
                    string issuer = CanonicalName(current.IssuerName.RawData);
                    if (!issuersBySubject.TryGetValue(issuer, out List<string>? candidates))
                    {
                        return false;
                    }
                    bool currentCounts = currentHash != targetHash &&
                        constraints.TryGetValue(currentHash, out (bool IsCa, int? PathLength) currentInfo) &&
                        currentInfo.IsCa && !SelfIssued(current);
                    int belowIssuer = belowCurrent + (currentCounts ? 1 : 0);
                    foreach (string candidateHash in candidates)
                    {
                        token.ThrowIfCancellationRequested();
                        if (globalLimitHit || operations >= maximumOperations)
                        {
                            globalLimitHit = true;
                            localIncomplete = true;
                            limitHit = true;
                            break;
                        }
                        ++operations;
                        if (candidateHash == currentHash || visited.Contains(candidateHash) ||
                            !parsed.TryGetValue(candidateHash, out X509Certificate2? issuerCertificate))
                        {
                            continue;
                        }
                        (string Child, string Issuer) edgeKey = (currentHash, candidateHash);
                        if (!edgeResults.TryGetValue(edgeKey, out SignatureVerification check))
                        {
                            if (attempts >= SecureBootInspectionPolicy.MaximumCertificateEntries * 8)
                            {
                                localIncomplete = true;
                                limitHit = true;
                                continue;
                            }
                            ++attempts;
                            check = CheckCertificateSignature(
                                current, issuerCertificate, current.SignatureAlgorithm.Value ?? string.Empty);
                            edgeResults[edgeKey] = check;
                        }
                        if (check == SignatureVerification.Unsupported)
                        {
                            sawUnsupported = true;
                            continue;
                        }
                        if (check == SignatureVerification.Invalid)
                        {
                            chainInvalid = true;
                            continue;
                        }
                        if (check == SignatureVerification.Mismatch)
                        {
                            if (trustedPath ||
                                (initialStatuses.TryGetValue(candidateHash, out CertificateSignatureStatus candidateStatus) &&
                                 candidateStatus == CertificateSignatureStatus.Verified &&
                                 SelfIssued(issuerCertificate)))
                            {
                                chainInvalid = true;
                            }
                            continue;
                        }
                        if (constraints.TryGetValue(candidateHash, out (bool IsCa, int? PathLength) issuerInfo) &&
                            issuerInfo.PathLength is int pathLength && belowIssuer > pathLength)
                        {
                            chainInvalid = true;
                            continue;
                        }
                        visited.Add(candidateHash);
                        bool valid = Validate(candidateHash, belowIssuer, depth + 1, true);
                        visited.Remove(candidateHash);
                        if (valid)
                        {
                            return true;
                        }
                    }
                    return false;
                }

                if (Validate(targetHash, 0, 0, false))
                {
                    return CertificateSignatureStatus.Verified;
                }
                if (limitHit)
                {
                    return CertificateSignatureStatus.IssuerUnavailable;
                }
                if (chainInvalid)
                {
                    return CertificateSignatureStatus.Invalid;
                }
                if (sawUnsupported)
                {
                    return CertificateSignatureStatus.UnsupportedAlgorithm;
                }
                return CertificateSignatureStatus.IssuerUnavailable;
            }

            foreach (string targetHash in found.Keys.Order(StringComparer.Ordinal).ToArray())
            {
                token.ThrowIfCancellationRequested();
                FirmwareCertificate item = found[targetHash];
                CertificateSignatureStatus initial = initialStatuses[targetHash];
                CertificateSignatureStatus resolved;
                if (initial is CertificateSignatureStatus.Verified or CertificateSignatureStatus.Invalid
                    or CertificateSignatureStatus.UnsupportedAlgorithm)
                {
                    resolved = initial;
                }
                else if (globalLimitHit)
                {
                    localIncomplete = true;
                    resolved = CertificateSignatureStatus.IssuerUnavailable;
                }
                else
                {
                    resolved = Resolve(targetHash);
                }
                if (resolved != item.SignatureStatus)
                {
                    found[targetHash] = item with { SignatureStatus = resolved };
                }
            }
            incomplete = localIncomplete;
        }
        finally
        {
            foreach (X509Certificate2 certificate in parsed.Values)
            {
                certificate.Dispose();
            }
        }
    }

    private static bool SelfIssued(X509Certificate2 certificate) =>
        string.Equals(CanonicalName(certificate.SubjectName.RawData),
            CanonicalName(certificate.IssuerName.RawData), StringComparison.Ordinal);

    // RFC 5280 §7.1: equivalent names may use different string types or RDN order.
    internal static string CanonicalName(ReadOnlyMemory<byte> raw)
    {
        try
        {
            AsnReader reader = new(raw, AsnEncodingRules.DER);
            AsnReader sequence = reader.ReadSequence();
            var name = new StringBuilder();
            while (sequence.HasData)
            {
                AsnReader rdn = sequence.ReadSetOf();
                var attributes = new List<string>();
                while (rdn.HasData)
                {
                    AsnReader atv = rdn.ReadSequence();
                    string oid = atv.ReadObjectIdentifier();
                    attributes.Add(oid.Length + ":" + oid + "=" + NormalizeNameValue(atv));
                }
                attributes.Sort(StringComparer.Ordinal);
                name.Append(attributes.Count).Append('|');
                foreach (string attribute in attributes)
                {
                    name.Append(attribute.Length).Append(':').Append(attribute);
                }
            }
            if (reader.HasData) throw new AsnContentException();
            return "N" + name;
        }
        catch (Exception error) when (error is AsnContentException or ArgumentException)
        {
            return "R" + raw.Length + ":" + Convert.ToHexString(raw.Span);
        }
    }

    private static string NormalizeNameValue(AsnReader reader)
    {
        Asn1Tag tag = reader.PeekTag();
        int tagValue = tag.TagValue;
        if (tag.TagClass == TagClass.Universal &&
            tagValue is 12 or 18 or 19 or 20 or 21 or 22 or 25 or 26 or 27 or 28 or 30)
        {
            string value = reader.ReadCharacterString((UniversalTagNumber)tagValue);
            return "S" + NormalizeNameString(value);
        }
        return "R" + Convert.ToHexString(reader.ReadEncodedValue().Span);
    }

    private static string NormalizeNameString(string value)
    {
        // RFC 4518 §2.2 Map step runs before Unicode normalization: remove
        // Default_Ignorable_Code_Point and map non-ASCII spaces to U+0020.
        var mapped = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; ++i)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                int codePoint = char.ConvertToUtf32(c, value[i + 1]);
                string target = TryMapToNothing(codePoint) ? "" :
                    IsNonAsciiSpace(codePoint) || codePoint is 0x0009 or 0x000A or 0x000B or 0x000C or 0x000D or 0x0085
                        ? " " : c.ToString() + value[i + 1].ToString();
                mapped.Append(target);
                ++i;
                continue;
            }
            if (char.IsSurrogate(c))
            {
                // Unpaired surrogate: encode verbatim instead of letting
                // Rune.EnumerateRunes collapse it to U+FFFD.
                mapped.Append('\uE000').Append(((int)c).ToString("X4"));
                continue;
            }
            int scalar = c;
            string scalarTarget = TryMapToNothing(scalar) ? "" :
                IsNonAsciiSpace(scalar) || scalar is 0x0009 or 0x000A or 0x000B or 0x000C or 0x000D or 0x0085
                    ? " " : c.ToString();
            mapped.Append(scalarTarget);
        }
        // RFC 4518 §2.2 Map step (including case folding) runs before Normalize KC.
        string folded = UnicodeCaseFolding.Fold(mapped.ToString());
        string normalized = UnicodeCaseFolding.Fold(folded.Normalize(NormalizationForm.FormKC))
            .Normalize(NormalizationForm.FormC);
        return PrepareForComparison(normalized);
    }

    private static string PrepareForComparison(string value)
    {
        // RFC 4518 §2.6.1: a space is U+0020 followed by no combining mark.
        var runes = new List<Rune>();
        foreach (Rune rune in value.EnumerateRunes()) runes.Add(rune);
        if (runes.Count == 0) return "  ";
        var isSpace = new bool[runes.Count];
        bool hasContent = false;
        for (int i = 0; i < runes.Count; ++i)
        {
            isSpace[i] = runes[i].Value == 0x20 &&
                (i + 1 >= runes.Count || !IsCombiningMark(runes[i + 1]));
            if (!isSpace[i]) hasContent = true;
        }
        if (!hasContent) return "  ";
        int first = 0;
        while (first < runes.Count && isSpace[first]) ++first;
        int last = runes.Count - 1;
        while (last > first && isSpace[last]) --last;
        var result = new StringBuilder(value.Length + 2);
        result.Append(' ');
        for (int i = first; i <= last; ++i)
        {
            if (!isSpace[i])
            {
                result.Append(runes[i].ToString());
                continue;
            }
            while (i + 1 <= last && isSpace[i + 1]) ++i;
            result.Append("  ");
        }
        result.Append(' ');
        return result.ToString();
    }

    private static bool IsCombiningMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    // RFC 4518 §2.2: characters mapped to nothing (including U+00AD, U+1806,
    // U+034F, variation selectors, U+200B and U+FFFC, and control characters).
    private static bool TryMapToNothing(int codePoint) =>
        codePoint is 0x00AD or 0x034F or 0x1806 or 0x200B or 0xFFFC ||
        (codePoint >= 0x180B && codePoint <= 0x180D) ||
        (codePoint >= 0xFE00 && codePoint <= 0xFE0F) ||
        codePoint <= 0x0008 || (codePoint >= 0x000E && codePoint <= 0x001F) ||
        (codePoint >= 0x007F && codePoint <= 0x0084) ||
        (codePoint >= 0x0086 && codePoint <= 0x009F) ||
        codePoint is 0x06DD or 0x070F or 0x180E ||
        (codePoint >= 0x200C && codePoint <= 0x200F) ||
        (codePoint >= 0x202A && codePoint <= 0x202E) ||
        (codePoint >= 0x2060 && codePoint <= 0x2063) ||
        (codePoint >= 0x206A && codePoint <= 0x206F) ||
        codePoint == 0xFEFF || (codePoint >= 0xFFF9 && codePoint <= 0xFFFB) ||
        (codePoint >= 0x1D173 && codePoint <= 0x1D17A) ||
        codePoint == 0xE0001 || (codePoint >= 0xE0020 && codePoint <= 0xE007F);

    // RFC 4518 §2.2: separator characters mapped to SPACE (U+0020).
    private static bool IsNonAsciiSpace(int codePoint) =>
        codePoint == 0x00A0 || codePoint == 0x1680 ||
        (codePoint >= 0x2000 && codePoint <= 0x200A) ||
        codePoint is 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000;

    private static CertificateSignatureStatus VerifySelfSignature(X509Certificate2 certificate, string expectedOid)
    {
        if (!SelfIssued(certificate))
        {
            return CertificateSignatureStatus.IssuerUnavailable;
        }
        return CheckCertificateSignature(certificate, certificate, expectedOid) switch
        {
            SignatureVerification.Verified => CertificateSignatureStatus.Verified,
            SignatureVerification.Unsupported => CertificateSignatureStatus.UnsupportedAlgorithm,
            SignatureVerification.Invalid => CertificateSignatureStatus.Invalid,
            // Self-issued is not proof of self-signature (CA key rollover).
            _ => CertificateSignatureStatus.IssuerUnavailable
        };
    }

    private static SignatureVerification CheckCertificateSignature(
        X509Certificate2 certificate,
        X509Certificate2 issuer,
        string expectedOid)
    {
        try
        {
            var reader = new AsnReader(certificate.RawData, AsnEncodingRules.DER);
            AsnReader sequence = reader.ReadSequence();
            ReadOnlyMemory<byte> tbsCertificate = sequence.ReadEncodedValue();
            AsnReader algorithm = sequence.ReadSequence();
            string oid = algorithm.ReadObjectIdentifier();
            while (algorithm.HasData)
            {
                _ = algorithm.ReadEncodedValue();
            }
            if (!string.Equals(oid, expectedOid, StringComparison.Ordinal))
            {
                return SignatureVerification.Invalid;
            }
            byte[] signature = sequence.ReadBitString(out int unusedBitCount);
            if (unusedBitCount != 0 || sequence.HasData || reader.HasData)
            {
                return SignatureVerification.Invalid;
            }

            if (!CertificateSignatureAlgorithms.TryGetVerificationHash(oid, out HashAlgorithmName hash))
            {
                return SignatureVerification.Unsupported;
            }

            bool verified;
            if (oid.StartsWith(CertificateSignatureAlgorithms.RsaOidPrefix, StringComparison.Ordinal))
            {
                using RSA? rsa = issuer.GetRSAPublicKey();
                if (rsa is null)
                {
                    return SignatureVerification.Mismatch;
                }
                verified = rsa.VerifyData(tbsCertificate.Span, signature, hash, RSASignaturePadding.Pkcs1);
            }
            else if (oid.StartsWith(CertificateSignatureAlgorithms.EcdsaOidPrefix, StringComparison.Ordinal))
            {
                using ECDsa? ecdsa = issuer.GetECDsaPublicKey();
                if (ecdsa is null)
                {
                    return SignatureVerification.Mismatch;
                }
                verified = ecdsa.VerifyData(
                    tbsCertificate.Span,
                    signature,
                    hash,
                    DSASignatureFormat.Rfc3279DerSequence);
            }
            else
            {
                return SignatureVerification.Unsupported;
            }

            return verified ? SignatureVerification.Verified : SignatureVerification.Mismatch;
        }
        catch (Exception error) when (error is AsnContentException or CryptographicException or ArgumentException)
        {
            return SignatureVerification.Invalid;
        }
    }

    private static IReadOnlyList<BundledCertificate> LoadCatalog()
    {
        BundledCertificateCatalogEntry[] entries = JsonSerializer.Deserialize<BundledCertificateCatalogEntry[]>(
                Resource(SecureBootCertificateResources.CatalogFileName))
            ?? throw new InvalidDataException(OperationError.CertificateCatalog);
        if (entries.Length == 0)
        {
            throw new InvalidDataException(OperationError.CertificateCatalog);
        }

        var hashes = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new BundledCertificate[entries.Length];
        for (int index = 0; index < entries.Length; index++)
        {
            BundledCertificateCatalogEntry entry = entries[index];
            if (string.IsNullOrWhiteSpace(entry.File) ||
                !string.Equals(entry.File, Path.GetFileName(entry.File), StringComparison.Ordinal) ||
                !string.Equals(Path.GetExtension(entry.File), SecureBootCertificateResources.CertificateFileExtension,
                    StringComparison.OrdinalIgnoreCase) ||
                !SecureBootCertificateRoles.IsSupported(entry.Role))
            {
                throw new InvalidDataException(OperationError.CertificateCatalog);
            }

            string hash = Sha256Identity.Normalize(entry.Sha256, OperationError.CertificateCatalog);
            if (!hashes.Add(hash) || !files.Add(entry.File))
            {
                throw new InvalidDataException(OperationError.CertificateCatalog);
            }

            byte[] bytes = Resource(entry.File);
            if (!Sha256Identity.Matches(bytes, hash))
            {
                throw new InvalidDataException(OperationError.CertificateCatalog);
            }

            try
            {
                using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(bytes);
                (string _, int _, bool strongKey) = PublicKeyInfo(certificate);
                if (!strongKey ||
                    CertificateSignatureAlgorithms.Classify(certificate.SignatureAlgorithm.Value) !=
                        CertificateSignatureAlgorithmStatus.Strong)
                {
                    throw new InvalidDataException(OperationError.CertificateCatalog);
                }

                normalized[index] = new BundledCertificate(
                    entry.File,
                    entry.Role,
                    hash,
                    entry.Modern,
                    CertificateDisplayName(certificate, hash));
            }
            catch (CryptographicException error)
            {
                throw new InvalidDataException(OperationError.CertificateCatalog, error);
            }
        }

        return Array.AsReadOnly(normalized);
    }

    private static IReadOnlyDictionary<string, KnownCertificateIdentity> LoadKnownIdentities()
    {
        KnownCertificateIdentity[] identities =
            JsonSerializer.Deserialize<KnownCertificateIdentity[]>(Resource(SecureBootCertificateResources.KnownIdentityFileName))
            ?? throw new InvalidDataException(OperationError.CertificateCatalog);
        var result = new Dictionary<string, KnownCertificateIdentity>(StringComparer.Ordinal);
        foreach (KnownCertificateIdentity identity in identities)
        {
            if ((identity.TestKey && identity.OfficialMicrosoft) ||
                (identity.TestKey && !identity.Dangerous) ||
                (identity.OfficialMicrosoft && identity.Dangerous))
            {
                throw new InvalidDataException(OperationError.CertificateCatalog);
            }

            string hash = Sha256Identity.Normalize(identity.Sha256, OperationError.CertificateCatalog);
            if (!result.TryAdd(hash, identity with { Sha256 = hash }))
            {
                throw new InvalidDataException(OperationError.CertificateCatalog);
            }
        }

        return result;
    }

    private static string CertificateDisplayName(X509Certificate2 certificate, string hash)
    {
        string name = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }
        if (!string.IsNullOrWhiteSpace(certificate.Subject))
        {
            return certificate.Subject;
        }
        return hash[..Math.Min(SecureBootInspectionPolicy.FallbackCertificateNameHashCharacters, hash.Length)];
    }

    private static string FormatLocation(string parent, int offset) =>
        parent + " + 0x" + offset.ToString("X", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatCompressedLocation(string parent, int offset) =>
        parent + " / LZMA 0x" + offset.ToString("X", System.Globalization.CultureInfo.InvariantCulture);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static int ReadU24(ReadOnlySpan<byte> data, int offset) =>
        data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16;
}
