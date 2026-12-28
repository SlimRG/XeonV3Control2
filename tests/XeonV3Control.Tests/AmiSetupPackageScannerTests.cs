using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class AmiSetupPackageScannerTests
{
    private static string ReferenceBios =>
        RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");

    [TestMethod]
    public void LocatesPciAndCsmQuestions()
    {
        byte[] data = File.ReadAllBytes(ReferenceBios);
        BiosImage image = BiosImageLoader.Analyze(data);
        IReadOnlyList<HiiSetupQuestion> found = AmiSetupPackageScanner.FindPrompts(
            data, image, CancellationToken.None, "Above 4G Decoding", "CSM Support");

        Assert.AreEqual(2, found.Count);
        HiiSetupQuestion above4G = found.Single(item => item.Prompt == "Above 4G Decoding");
        HiiSetupQuestion csm = found.Single(item => item.Prompt == "CSM Support");
        Assert.AreEqual("Setup", above4G.StoreName);
        Assert.IsFalse(above4G.Nested);
        Assert.AreEqual(0x48, above4G.Offset);
        Assert.AreEqual(1, above4G.Width);
        Assert.AreEqual(0x75, csm.Offset);
        Assert.AreEqual(1, csm.Width);
        Assert.AreEqual(above4G.StoreGuid, csm.StoreGuid);
        Assert.IsTrue(above4G.Options.Any(option => option is { Label: "Enabled", Value: 1 }));
        Assert.IsTrue(csm.Options.Any(option => option is { Label: "Disabled", Value: 0 }));
    }

    [TestMethod]
    public void ResolvesAbove4GByOptionLabelInsteadOfNumericValue()
    {
        HiiSetupQuestion above4G = SetupQuestion(AmiSetupEditor.Above4GPrompt,
            [new("Enabled", 7, 0, false), new("Disabled", 3, 0, false)]);
        Assert.IsTrue(AmiSetupEditor.TryResolveAbove4GEnabled(above4G, out byte enabled));
        Assert.AreEqual((byte)7, enabled);

        HiiSetupQuestion ambiguous = SetupQuestion(AmiSetupEditor.Above4GPrompt,
            [new("Enabled", 0, 0, false), new("Enabled", 1, 0, false)]);
        Assert.IsFalse(AmiSetupEditor.TryResolveAbove4GEnabled(ambiguous, out _));
    }

    private static HiiSetupQuestion SetupQuestion(string prompt, IReadOnlyList<HiiSetupOption> options) =>
        new(Guid.Empty, 0, 0, 0, 0, Guid.Empty, 2, "Setup", 0, 1, prompt, options, false);

    [TestMethod]
    [DataRow((byte)0)]
    [DataRow((byte)1)]
    public async Task TurboBoostPreparationAndUnlockPreserveCsm(byte csm)
    {
        byte[] source = await File.ReadAllBytesAsync(ReferenceBios);
        source = SetupQuestionAccess.Write(source, AmiSetupEditor.CsmPrompt, csm);
        source = SetupQuestionAccess.Write(source, AmiSetupEditor.Above4GPrompt, 0);
        BiosImage image = BiosImageLoader.Analyze(source);
        TurboBoostSetupPlan plan = TurboBoostSetupImageUpdater.Plan(source, image);
        Assert.IsTrue(plan.CanExecute, plan.Reason);
        Assert.IsTrue(plan.UpdatesSetup);

        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source, plan);
        BiosImage preparedImage = BiosImageLoader.Analyze(prepared);
        Assert.IsTrue(TurboBoostSetupImageUpdater.IsPrepared(preparedImage));
        Assert.AreEqual(AmiSetupEditState.Configured, AmiSetupEditor.Inspect(prepared, preparedImage, default));
        Assert.AreEqual(csm, SetupQuestionAccess.Read(prepared, AmiSetupEditor.CsmPrompt)?.Value);
        Assert.AreEqual((byte)1, SetupQuestionAccess.Read(prepared, AmiSetupEditor.Above4GPrompt)?.Value);
        Assert.IsFalse(TurboBoostSetupImageUpdater.Plan(prepared, preparedImage).CanExecute);

        string preparedPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        string unlockedPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(preparedPath, prepared);
            BiosImage unlocked = await TurboBoostUnlockImageUpdater.InstallFileAsync(
                preparedPath, unlockedPath, preparedImage.Sha256);
            Assert.IsTrue(TurboBoostUnlockImageUpdater.IsInstalled(unlocked));
            byte[] unlockedBytes = await File.ReadAllBytesAsync(unlockedPath);
            Assert.AreEqual(csm, SetupQuestionAccess.Read(unlockedBytes, AmiSetupEditor.CsmPrompt)?.Value);
        }
        finally
        {
            File.Delete(preparedPath);
            File.Delete(unlockedPath);
        }
    }

    [TestMethod]
    public async Task PreparationPlanCarriesTheSetupState()
    {
        string path = RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin");
        byte[] source = await File.ReadAllBytesAsync(path);
        BiosImage image = BiosImageLoader.Analyze(source);
        AmiSetupEditState expected = AmiSetupEditor.Inspect(source, image, default);
        TurboBoostSetupPlan plan = TurboBoostSetupImageUpdater.Plan(source, image, default);
        Assert.AreEqual(expected, plan.SetupState);
        Assert.AreEqual(expected == AmiSetupEditState.NeedsUpdate, plan.UpdatesSetup);
    }

    [TestMethod]
    public void PlanWithOnlySetupPendingCanExecute()
    {
        var driverPlan = new TurboCheckDriverPlan(TurboCheckDriverDisposition.Current,
            TurboCheckDriverMutation.None, TurboCheckDriverReason.AlreadyCurrent,
            "sha", null, null, 0, null, 0);
        var plan = new TurboBoostSetupPlan("sha", 0, 0, driverPlan,
            TurboBoostCStateDefaults.Configured, TurboCheckDriverReason.None)
        {
            SetupState = AmiSetupEditState.NeedsUpdate
        };
        Assert.IsTrue(plan.UpdatesSetup);
        Assert.IsTrue(plan.CanExecute);
        TurboBoostSetupPlan configured = plan with { SetupState = AmiSetupEditState.Configured };
        Assert.IsFalse(configured.UpdatesSetup);
        Assert.IsFalse(configured.CanExecute);
    }

    [TestMethod]
    public async Task PublicReaderReturnsTheSetupValues()
    {
        byte[] source = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        SetupOptionValue[] values = SetupOptionReader.Read(source);
        Assert.AreEqual(2, values.Length);
        Assert.IsTrue(values.All(item => item.Supported));
        CollectionAssert.AreEquivalent(new[] { "Above 4G Decoding", "CSM Support" },
            values.Select(item => item.Prompt).ToArray());
        Assert.IsTrue(values.All(item => item.Label.Length != 0));
    }

    [TestMethod]
    [DataRow("ACPI T-States", "IntelSetup")]
    [DataRow("Above 4G Decoding", "Setup")]
    public void GenericReaderReturnsTheQuestionValue(string prompt, string storeName)
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        SetupQuestionValue? result = SetupQuestionAccess.Read(source, prompt);

        Assert.IsNotNull(result);
        Assert.AreEqual(prompt, result.Prompt);
        Assert.AreEqual(storeName, result.StoreName);
        Assert.AreNotEqual(Guid.Empty, result.FormSet);
        Assert.AreNotEqual(0, result.FormId);
        Assert.AreNotEqual(0, result.QuestionId);
        Assert.IsTrue(result.Offset > 0);
        Assert.AreEqual(1, result.Width);
        Assert.IsTrue(result.Options.Count > 0);
        Assert.IsTrue(result.Options.All(option => !string.IsNullOrWhiteSpace(option.Label)));
        Assert.IsTrue(result.Options.Any(option => option.Value == result.Value));
        if (prompt == "Above 4G Decoding") Assert.AreEqual(0x48, result.Offset);
    }

    [TestMethod]
    public void GenericWriterUpdatesTheQuestionWithoutMutatingSource()
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        byte[] original = source.ToArray();

        SetupQuestionValue? before = SetupQuestionAccess.Read(source, "ACPI T-States");
        Assert.IsNotNull(before);
        CollectionAssert.AreEquivalent(new byte[] { 0, 1 }, before.Options.Select(option => option.Value).ToArray());
        byte desired = before.Options.Single(option => option.Value != before.Value).Value;
        byte[] output = SetupQuestionAccess.Write(source, "ACPI T-States", desired);

        Assert.AreNotSame(source, output);
        Assert.AreEqual(source.Length, output.Length);
        Assert.AreEqual(desired, SetupQuestionAccess.Read(output, "ACPI T-States")?.Value);
        CollectionAssert.AreEqual(original, source);
    }

    [TestMethod]
    [DataRow((byte)2)]
    [DataRow(byte.MaxValue)]
    public void GenericWriterRejectsValueOutsideOptions(byte value)
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            SetupQuestionAccess.Write(source, "ACPI T-States", value));
    }

    [TestMethod]
    public void GenericWriterRejectsUnknownPrompt()
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SetupQuestionAccess.Write(source, "Nonexistent", 1));
    }

    [TestMethod]
    public void GenericWriterIsIdempotent()
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        byte[] output = SetupQuestionAccess.Write(source, "ACPI T-States", 0);
        byte[] repeated = SetupQuestionAccess.Write(output, "ACPI T-States", 0);

        Assert.AreNotSame(output, repeated);
        CollectionAssert.AreEqual(output, repeated);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void GenericAccessSupportsDirectIntelSetup(bool keepDefaults)
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        SetupQuestionValue? original = SetupQuestionAccess.Read(source, "ACPI T-States");
        Assert.IsNotNull(original);

        // The reference image has its NVAR file at 0x800048, with a 24-byte FFS header.
        Span<byte> file = source.AsSpan(0x800048, 0x840000 - 0x800048);
        Assert.AreEqual(new Guid("cef5b9a3-476d-497f-9fdc-e98143e0422c"), new Guid(file[..16]));
        Span<byte> raw = file[24..];
        var storeGuid = new Guid("ec87d643-eba4-4bb5-a1e5-3f3e36b20da9");
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(raw, "StdDefaults",
            new Guid("4599d26f-1a11-49b8-b91f-858745cff824"), out int defaultsOffset, out int defaultsSize));
        ReadOnlySpan<byte> defaults = raw.Slice(defaultsOffset, defaultsSize);
        Assert.IsTrue(AmiCStateDefaultsEditor.TryFindNvar(defaults, "IntelSetup", storeGuid,
            out int variableOffset, out int variableSize));
        byte[] variable = defaults.Slice(variableOffset, variableSize).ToArray();
        byte changed = original.Options.First(option => option.Value != original.Value).Value;
        variable[original.Offset] = changed;

        // Add a direct NVAR record with an inline GUID, optionally retaining StdDefaults.
        int recordOffset = keepDefaults ? defaultsOffset + defaultsSize : 0;
        if (!keepDefaults) raw.Fill(byte.MaxValue);
        Span<byte> record = raw[recordOffset..];
        "NVAR"u8.CopyTo(record);
        const int dataOffset = 10 + 16 + 11;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(record[4..], (ushort)(dataOffset + variable.Length));
        record[9] = 0x86; // Valid, InlineGuid, AsciiName
        Assert.IsTrue(storeGuid.TryWriteBytes(record[10..26]));
        "IntelSetup\0"u8.CopyTo(record[26..]);
        variable.CopyTo(record[dataOffset..]);
        Assert.IsTrue(UefiFfsChecksum.TryRecalculate(file, 24));

        int directValueOffset = recordOffset + dataOffset + original.Offset;
        if (keepDefaults)
        {
            // The nested copy still has the original value, so writing must fail closed.
            Assert.IsNull(SetupQuestionAccess.Read(source, original.Prompt));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                SetupQuestionAccess.Write(source, original.Prompt, changed));

            raw[directValueOffset] = original.Value;
            Assert.IsTrue(UefiFfsChecksum.TryRecalculate(file, 24));
        }

        SetupQuestionValue? direct = SetupQuestionAccess.Read(source, original.Prompt);
        Assert.IsNotNull(direct);
        Assert.AreEqual(original.Offset, direct.Offset);
        Assert.AreEqual(keepDefaults ? original.Value : changed, direct.Value);
        if (!keepDefaults) Assert.IsNull(SetupQuestionAccess.Read(source, "Above 4G Decoding"));

        byte desired = keepDefaults ? changed : original.Value;
        byte[] output = SetupQuestionAccess.Write(source, original.Prompt, desired);
        ReadOnlySpan<byte> written = output.AsSpan(0x800048 + 24, raw.Length);
        Assert.AreEqual(desired, SetupQuestionAccess.Read(output, original.Prompt)?.Value);
        Assert.AreEqual(desired, written[directValueOffset]);
        if (keepDefaults)
            Assert.AreEqual(desired, written[defaultsOffset + variableOffset + original.Offset]);
    }

    [TestMethod]
    [DataRow("Nonexistent")]
    [DataRow("Above 4G")]
    public void GenericReaderReturnsNullForUnknownPrompt(string prompt)
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        Assert.IsNull(SetupQuestionAccess.Read(source, prompt));
    }

    [TestMethod]
    public void GenericReaderRejectsEmptyImageAndHonorsCancellation()
    {
        Assert.IsNull(SetupQuestionAccess.Read([], "ACPI T-States"));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            SetupQuestionAccess.Read([], "ACPI T-States", new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public void GenericWriterHonorsCancellation()
    {
        byte[] source = File.ReadAllBytes(ReferenceBios);
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            SetupQuestionAccess.Write(source, "ACPI T-States", 2, new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public async Task AuditorInventoriesTheReferenceSetup()
    {
        byte[] source = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        IfrAuditReport report = IfrAuditor.Audit(source);
        Assert.IsTrue(report.QuestionCount > 100, $"questions: {report.QuestionCount}");
        Assert.AreEqual(report.QuestionCount, report.Questions.Count);
        Assert.IsTrue(report.Questions.Any(item => item.Prompt == "ACPI T-States"));
        Assert.IsTrue(report.Questions.Any(item => item.FormSet != Guid.Empty));
        Assert.IsTrue(report.Questions.Any(item => item.Prompt == "ACPI T-States" && item.FormSet != Guid.Empty));
        Assert.IsTrue(report.VarStoreCount >= 1);
    }

    [TestMethod]
    public void AuditorFailsClosedOnAnEmptyImage()
    {
        try
        {
            IfrAuditor.Audit([]);
            Assert.Fail("expected an exception");
        }
        catch (Exception error) when (error is not UnitTestAssertException)
        {
            Assert.IsTrue(error is InvalidDataException or ArgumentException, error.GetType().Name);
        }
    }

    [TestMethod]
    public void OpcodeReaderRejectsTruncatedData()
    {
        Assert.IsFalse(AmiHii.TryReadOpcode([0x05, 0x80], 0, out _, out _));      // empty opcode
        Assert.IsFalse(AmiHii.TryReadOpcode([0x05, 0x90, 0x00], 0, out _, out _)); // scope longer than data
        Assert.IsFalse(AmiHii.TryReadOpcode([0x05], 0, out _, out _));            // missing length byte
        Assert.IsTrue(AmiHii.TryReadOpcode([0x05, 0x82, 0x00, 0x00], 0, out _, out bool opens) && opens);
    }

    [TestMethod]
    public async Task SetupDataReaderParsesTheSpfTables()
    {
        byte[] source = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        BiosImage bios = BiosImageLoader.Analyze(source);
        AmiSetupDataReport report = AmiSetupDataReader.Read(source, bios);
        Assert.AreEqual(200, report.PageCount, string.Join(" | ", report.Issues));
        Assert.IsTrue(report.ControlCount > 6000, $"controls: {report.ControlCount}");
        Assert.AreEqual(report.ControlCount, report.Controls.Count);
        Assert.IsTrue(report.Controls.Any(item => item.QuestionId != 0 && item.FormSet != Guid.Empty));
        Assert.AreEqual(0, report.Issues.Count, string.Join(" | ", report.Issues));
    }

    [TestMethod]
    public async Task SetupDataAndIfrAgreeOnQuestions()
    {
        byte[] source = await File.ReadAllBytesAsync(
            RepositoryTestFiles.Find("tests", "ReferenceBios", "X9F8P012_F8D_PLUS_CURRENT.bin"));
        BiosImage bios = BiosImageLoader.Analyze(source);
        IfrAuditReport ifr = IfrAuditor.Audit(source);
        AmiSetupDataReport tse = AmiSetupDataReader.Read(source, bios);
        (int matched, IReadOnlyList<string> issues) = IfrAuditor.CrossCheck(ifr, tse);
        Assert.IsTrue(matched > 4000, $"matched: {matched}");
        Assert.IsTrue(issues.Count < 200, string.Join(" | ", issues.Take(3)));
    }

    [TestMethod]
    public void StringPackageReaderRejectsMalformedBlocks()
    {
        static byte[] Package(uint header, uint blocks, params byte[] tail)
        {
            byte[] data = new byte[52 + tail.Length];
            BitConverter.GetBytes(header).CopyTo(data, 4);
            BitConverter.GetBytes(blocks).CopyTo(data, 8);
            tail.CopyTo(data, 52);
            return data;
        }
        // The block area must start inside the package.
        Assert.IsFalse(AmiHii.TryReadStrings(Package(52, 60), out _));
        // An unknown block type is rejected.
        Assert.IsFalse(AmiHii.TryReadStrings(Package(52, 52, 0x99, 0x00), out _));
        // A UCS-2 string without a terminator is rejected.
        Assert.IsFalse(AmiHii.TryReadStrings(Package(52, 52, 0x14, 0x41, 0x00, 0x42), out _));
        // One string block followed by the end marker is accepted.
        Assert.IsTrue(AmiHii.TryReadStrings(
            Package(52, 52, 0x14, 0x41, 0x00, 0x00, 0x00, 0x00), out List<string?> strings));
        Assert.AreEqual(2, strings.Count);
        Assert.AreEqual("A", strings[1]);
    }

    [TestMethod]
    public void FormsetWithUnclosedScopeIsRejected()
    {
        static byte[] Op(byte code, bool scope, params byte[] data) =>
            [(byte)code, (byte)((data.Length + 2) | (scope ? 0x80 : 0)), .. data];
        byte[] package = [0, 0, 0, 0x02]; // HII package header: the parser starts after it
        byte[] formSet = Op(0x0E, true, new byte[16]);
        byte[] store = Op(0x24, false, [.. new byte[16], 1, 0, 0x20, 0, .. "IntelSetup\0"u8]);
        byte[] oneOf = Op(0x05, true, [1, 0, 0, 0, 0x10, 0, 1, 0, 0x10, 0, 0, 0, 1, 0]);
        byte[] option = Op(0x09, false, [2, 0, 0, 0, 1]);
        byte[] end = Op(0x29, false);
        byte[] balanced = [.. package, .. formSet, .. store, .. oneOf, .. option, .. end, .. end];
        List<string?> strings = [null, "Prompt", "Label"];
        var matches = new List<HiiSetupQuestion>();
        AmiSetupPackageScanner.ReadFormset(balanced, 0, strings, default, null, matches, false, null, null);
        Assert.AreEqual(1, matches.Count);
        Assert.AreEqual((ushort)0x10, matches[0].Offset);
        Assert.AreEqual("Label", matches[0].Options.Single().Label);

        matches.Clear();
        byte[] unclosed = balanced[..^2]; // the formset scope is never closed
        AmiSetupPackageScanner.ReadFormset(unclosed, 0, strings, default, null, matches, false, null, null);
        Assert.AreEqual(0, matches.Count);
    }
}
