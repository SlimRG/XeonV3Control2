using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class UndervoltProfileTests
{
    [TestMethod]
    public void ManualOffsetsWithoutImageTopologyRoundTripAsCommonOffsets()
    {
        UndervoltProfile manual = UndervoltProfile.CreateManual(null, -40, -60, -20);
        Assert.IsTrue(manual.AppliesToAllPackages);
        Assert.AreEqual(-20, manual.P0.SaMv);
        Assert.IsTrue(UndervoltProfile.TryParse(manual.ToBytes(), out UndervoltProfile restored));
        Assert.AreEqual(manual, restored);
        Assert.IsFalse(UndervoltCheckpoint.SupportsResult(manual, UndervoltCheckpoint.CurrentSearchVersion));
        Assert.IsFalse((manual with { Count = 2, P1 = new(3, -30, -50) }).IsValid);
    }

    [TestMethod]
    public void ManualOffsetsKeepExistingPackageIdsOrClearTheProfile()
    {
        UndervoltProfile installed = UndervoltProfile.Create([new(3, -10, -20), new(11, -15, -35)]);
        UndervoltProfile manual = UndervoltProfile.CreateManual(installed, -40, -60, -20);
        Assert.AreEqual(new UndervoltPackage(3, -40, -60, -20), manual.P0);
        Assert.AreEqual(new UndervoltPackage(11, -40, -60, -20), manual.P1);
        Assert.AreEqual(UndervoltProfile.Disabled, UndervoltProfile.CreateManual(installed, 0, 0, 0));
    }

    [TestMethod]
    public void ProfilesRoundTripForOneThroughFourPackages()
    {
        for (int count = 1; count <= 4; count++)
        {
            var entries = Enumerable.Range(0, count).Select(i => new UndervoltPackage((uint)(2*i+1), -10-i*5, -20-i*5)).ToArray();
            var profile = UndervoltProfile.Create(entries.Reverse());
            Assert.AreEqual(count, profile.Count);
            Assert.IsTrue(profile.IsValid);
            byte[] bytes = profile.ToBytes();
            Assert.AreEqual(68, bytes.Length);
            Assert.IsTrue(UndervoltProfile.TryParse(bytes, out var decoded));
            Assert.AreEqual(profile, decoded);
            for (int i = 0; i < count; i++) Assert.AreEqual(entries[i], decoded.Entry(i));
        }
    }

    [TestMethod]
    public void InvalidProfilesCannotBeEncoded()
    {
        var profile = UndervoltProfile.Create([new(3, -20, -40), new(7, -30, -60)]);
        Assert.IsFalse((profile with { Count = 5 }).IsValid);
        Assert.IsFalse(profile.WithOffset(1, 2, -65).IsValid); // SA is limited to -60
        Assert.IsFalse(profile.WithOffset(0, 0, 5).IsValid);
        Assert.IsFalse(profile.WithEntry(1, profile.P1 with { Id = 3 }).IsValid);
        Assert.IsFalse((profile with { Count = 1 }).IsValid);
        byte[] bytes = profile.ToBytes();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), -25);
        Assert.IsTrue(UndervoltProfile.TryParse(bytes, out var withSa));
        Assert.AreEqual(-25, withSa.Entry(0).SaMv);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), -61);
        Assert.IsFalse(UndervoltProfile.TryParse(bytes, out _));
    }

    [TestMethod]
    public void OffsetEncodingUsesSignedElevenBitField()
    {
        Assert.AreEqual(0xFD800000u, UndervoltProfile.EncodeOffset(-20));
        for (int mv = -150; mv <= 0; mv++)
        {
            uint payload = UndervoltProfile.EncodeOffset(mv);
            Assert.AreEqual(0u, payload & ~UndervoltProfile.OffsetMask);
            Assert.IsTrue(Math.Abs(UndervoltProfile.DecodeOffset(payload) - mv) < 0.5);
        }
    }

    [TestMethod]
    public void InterruptedTrialRejectsOnlyItsCoordinateAndKeepsOtherOffsets()
    {
        var passed = UndervoltProfile.Create([new(1, -70, -30), new(3, -45, -20), new(5, -55, -40), new(7, -65, -50)]);
        var zero = UndervoltProfile.Create(Enumerable.Range(0, passed.Count).Select(i => new UndervoltPackage(passed.Entry(i).Id, 0, 0)));
        var trial = passed.WithOffset(2, 1, -45);
        var checkpoint = new UndervoltCheckpoint(UndervoltStage.Trial, 6, trial, passed, "hardware", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "session");
        var roundTrip = JsonSerializer.Deserialize<UndervoltCheckpoint>(JsonSerializer.Serialize(checkpoint));
        Assert.IsNotNull(roundTrip);
        Assert.AreEqual(checkpoint, roundTrip);
        Assert.AreEqual("session", roundTrip.SessionId);
        var (recovered, next) = roundTrip.Resume(zero);
        Assert.AreEqual(7, next);
        Assert.AreEqual(passed.WithOffset(2, 1, -25), recovered);
        // A restore checkpoint is an unfinished session: resume restarts from zero.
        Assert.AreEqual((zero, 0), (checkpoint with { Stage = UndervoltStage.Restoring }).Resume(zero));
        Assert.AreEqual((zero, 0), (checkpoint with { Stage = UndervoltStage.Final, Coordinate = 12, Candidate = passed }).Resume(zero));
        Assert.AreEqual((passed, 6), (checkpoint with { Stage = UndervoltStage.Paused, Candidate = passed }).Resume(zero));
        Assert.IsFalse((checkpoint with { Candidate = trial.WithEntry(2, trial.P2 with { Id = 6 }) }).IsValid);
    }

    [TestMethod]
    public void StageInvariantsRejectImpossibleCheckpoints()
    {
        var passed = UndervoltProfile.Create([new(1, -70, -30), new(3, -45, -20), new(5, -55, -40), new(7, -65, -50)]);
        var trial = passed.WithOffset(2, 1, -45);
        var stamp = DateTimeOffset.UnixEpoch;
        var checkpoint = new UndervoltCheckpoint(UndervoltStage.Trial, 6, trial, passed, "hardware", stamp, stamp);
        Assert.IsTrue(checkpoint.IsValid);
        // A trial is exactly one step below the last passed vector on its coordinate.
        Assert.IsFalse((checkpoint with { Candidate = passed }).IsValid);
        Assert.IsFalse((checkpoint with { Coordinate = 8 }).IsValid);
        // A guard carries the last passed vector plus margin on its coordinate.
        Assert.IsFalse((checkpoint with { Stage = UndervoltStage.Guard }).IsValid);
        Assert.IsTrue((checkpoint with { Stage = UndervoltStage.Guard, Candidate = UndervoltCheckpoint.Guard(passed, 6) }).IsValid);
        // Ready, Paused and Final never carry an unscreened candidate.
        Assert.IsFalse((checkpoint with { Stage = UndervoltStage.Ready }).IsValid);
        Assert.IsTrue((checkpoint with { Stage = UndervoltStage.Ready, Candidate = passed }).IsValid);
        Assert.IsFalse((checkpoint with { Stage = UndervoltStage.Final, Candidate = passed }).IsValid);
        Assert.IsFalse((checkpoint with { Stage = UndervoltStage.Final, Coordinate = 8, Candidate = passed }).IsValid);
        Assert.IsTrue((checkpoint with { Stage = UndervoltStage.Final, Coordinate = 12, Candidate = passed }).IsValid);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(4)]
    public void InterruptedSaTrialPreservesPackageIdentityAndRequiresZeroBaseline(int count)
    {
        var zero = UndervoltProfile.Create(Enumerable.Range(0, count).Select(i => new UndervoltPackage((uint)i * 2, 0, 0)));
        int last = count - 1;
        int coordinate = count * 3 - 1;
        int floor = UndervoltCheckpoint.Limit(2);
        Assert.AreEqual(-60, floor);
        var passed = zero.WithOffset(last, 2, floor + UndervoltCheckpoint.StepMv);
        var trial = passed.WithOffset(last, 2, floor);
        var checkpoint = new UndervoltCheckpoint(UndervoltStage.Trial, coordinate, trial, passed, "cpu",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var parsed = UndervoltCheckpoint.ParseJournal(JsonSerializer.SerializeToUtf8Bytes(checkpoint));
        Assert.AreEqual((zero.WithOffset(last, 2, -40), coordinate + 1), parsed.Resume(zero));
        Assert.ThrowsExactly<InvalidDataException>(() => parsed.Resume(passed));
        Assert.IsFalse(UndervoltCheckpoint.SupportsResult(passed, 0));
        Assert.IsTrue(UndervoltCheckpoint.SupportsResult(passed, UndervoltCheckpoint.CurrentSearchVersion));
        Assert.IsFalse(UndervoltCheckpoint.SupportsResult(passed, int.MaxValue));
    }

    [TestMethod]
    public void LegacyTwoDomainFinalDoesNotBecomeSaProgress()
    {
        var passed = UndervoltProfile.Create([new(3, -60, -45)]);
        var zero = UndervoltProfile.Create([new(3, 0, 0)]);
        var checkpoint = new UndervoltCheckpoint(UndervoltStage.Final, 2, passed, passed, "cpu",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "session");
        var legacy = JsonSerializer.SerializeToNode(checkpoint)!.AsObject();
        legacy.Remove("SearchVersion");
        var migrated = UndervoltCheckpoint.ParseJournal(JsonSerializer.SerializeToUtf8Bytes(legacy));
        Assert.AreEqual(UndervoltStage.Baseline, migrated.Stage);
        Assert.AreEqual((zero, 0), migrated.Resume(zero));
        Assert.AreEqual("session", migrated.SessionId);
        Assert.IsTrue(UndervoltCheckpoint.SupportsResult(passed, 0));
        legacy["SearchVersion"] = int.MaxValue;
        Assert.ThrowsExactly<InvalidDataException>(() =>
            UndervoltCheckpoint.ParseJournal(JsonSerializer.SerializeToUtf8Bytes(legacy)));
    }

    [TestMethod]
    [DataRow(UndervoltStage.Trial, UndervoltStage.Baseline)]
    [DataRow(UndervoltStage.Paused, UndervoltStage.Paused)]
    public void LegacyThreeDomainJournalRestartsTheSearch(UndervoltStage previous, UndervoltStage next)
    {
        var passed = UndervoltProfile.Create([new(3, -40, -30)]);
        var zero = UndervoltProfile.Create([new(3, 0, 0)]);
        var checkpoint = new UndervoltCheckpoint(previous, 2, passed, passed, "hardware", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, "session");
        JsonObject legacy = JsonSerializer.SerializeToNode(checkpoint)!.AsObject();
        legacy["SearchSa"] = true;
        legacy["Candidate"]!["P0"]!["SaMv"] = previous == UndervoltStage.Trial ? -15 : -10;
        legacy["LastPassed"]!["P0"]!["SaMv"] = -10;

        var migrated = UndervoltCheckpoint.ParseJournal(JsonSerializer.SerializeToUtf8Bytes(legacy));

        Assert.IsTrue(migrated.IsValid);
        Assert.AreEqual(checkpoint with { Stage = next, Coordinate = 0, Candidate = zero, LastPassed = zero }, migrated);
        Assert.AreEqual((zero, 0), migrated.Resume(zero));
    }

    [TestMethod]
    public void AllEmbeddedDriversAcceptOnlyTheirValidatedProfileBlock()
    {
        var profile = UndervoltProfile.Create([new(1, -30, -40), new(5, -55, -80), new(7, -20, -45), new(11, -35, -60)]);
        foreach (string file in new[] { "XeonV3TurboUnlock.ffs", "XeonV3TurboUnlock.v14.ffs", "XeonV3TurboUnlock.v13.ffs", "XeonV3TurboUnlockS3_1C.v13.ffs", "XeonV3TurboUnlockS3_1B.v13.ffs", "XeonV3TurboUnlockS3_11.v13.ffs" })
        {
            byte[] template = File.ReadAllBytes(RepositoryTestFiles.Find("src", "XeonV3Control.Core", "Firmware", "TurboUnlock", file));
            byte[] customized = UndervoltFfsProfile.Customize(template, profile, CancellationToken.None);
            Assert.IsTrue(UndervoltFfsProfile.TryRecognize(customized, template, CancellationToken.None, out var decoded));
            Assert.AreEqual(profile, decoded);
            Assert.IsNotNull(TurboBoostUnlockImageUpdater.RecognizeProfile(customized, CancellationToken.None));
            customized[23] = 7;
            Assert.IsTrue(UndervoltFfsProfile.TryRecognize(customized, template, CancellationToken.None, out decoded));
            Assert.AreEqual(profile, decoded);
            customized[16] ^= 1;
            Assert.IsFalse(UndervoltFfsProfile.TryRecognize(customized, template, CancellationToken.None, out _));
        }
    }

    [TestMethod]
    public void PolicyIsCarriedInTheDriverImageWithoutMaskingOtherChanges()
    {
        byte[] template = TurboBoostUnlockImageUpdater.Driver.TemplateBytes;
        byte[] driver = UndervoltFfsProfile.Customize(template, default, false, 0, default, null, 1, 3);
        Assert.IsTrue(UndervoltFfsProfile.TryRecognize(driver, template, default,
            out var profile, out _, out _, out _));
        Assert.AreEqual(UndervoltProfile.Disabled, profile);
        byte[] appearance = UndervoltFfsProfile.Customize(template, default, false, 0, default, new(true, 5));
        Assert.IsFalse(UndervoltFfsProfile.TryRecognize(driver, appearance, default, out _));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            UndervoltFfsProfile.Customize(template, default, false, 0, default, null, 3, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            UndervoltFfsProfile.Customize(template, default, false, 0, default, null, 0, 4));
    }

    [TestMethod]
    public void BootAppearanceHasStrictBoundsAndCannotMaskOtherDriverChanges()
    {
        byte[] template = TurboBoostUnlockImageUpdater.Driver.TemplateBytes;
        foreach (byte seconds in new byte[] { 0, 2, 5, 10 })
        {
            foreach (bool compact in new[] { true, false })
            {
                var display = new TurboBootAppearance(compact, seconds);
                byte[] driver = UndervoltFfsProfile.Customize(template, default, false, 0, default, display);
                Assert.IsTrue(UndervoltFfsProfile.TryRecognize(driver, template, default,
                    out var profile, out bool cut, out uint setpoint, out var recognized));
                Assert.AreEqual(display, recognized);
                Assert.AreEqual(UndervoltProfile.Disabled, profile);
                Assert.IsFalse(cut);
                Assert.AreEqual(0u, setpoint);
            }
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            UndervoltFfsProfile.Customize(template, default, false, 0, default, new(true, 3)));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            UndervoltFfsProfile.Customize(template, default, false, 0, new CancellationToken(true)));
        Assert.IsTrue(AmiLzmaFfsEditor.TryDecodeExpandedSectionStream(template, default, out byte[] expanded,
            out _, out _, out _));
        ReadOnlySpan<byte> marker = "SLIMRG_DISPLAY1\0"u8;
        int index = expanded.AsSpan().IndexOf(marker);
        Assert.IsTrue(index >= 0);
        foreach ((int offset, byte value) in new (int, byte)[] { (0, 2), (1, 11), (-1, 1), (2, 255) })
        {
            byte[] changed = expanded.ToArray();
            changed[index + marker.Length + offset] = value;
            byte[] driver = AmiLzmaFfsEditor.RepackFinalGuidedSection(template, changed, default);
            Assert.IsNull(TurboBoostUnlockImageUpdater.RecognizeProfile(driver, default));
        }
    }

    [TestMethod]
    public async Task DisplayAndPerCpuSettingsSurviveBiosEdits()
    {
        byte[] source = await File.ReadAllBytesAsync(RepositoryTestFiles.Find("tests", "8DPV11.bin"));
        byte[] prepared = TurboBoostSetupImageUpdater.Apply(source,
            TurboBoostSetupImageUpdater.Plan(source, BiosImageLoader.Analyze(source)));
        DirectoryInfo temp = Directory.CreateTempSubdirectory("turbo-display-");
        try
        {
            string input = Path.Combine(temp.FullName, "prepared.bin");
            string compact = Path.Combine(temp.FullName, "compact.bin");
            string tuned = Path.Combine(temp.FullName, "tuned.bin");
            string full = Path.Combine(temp.FullName, "full.bin");
            await File.WriteAllBytesAsync(input, prepared);
            var mode = new TurboBootAppearance(true, 5);
            var bios = await TurboBoostUnlockImageUpdater.InstallFileAsync(input, compact,
                BiosImageLoader.Analyze(prepared).Sha256, UndervoltProfile.Disabled, false, 0, appearance: mode);
            Assert.AreEqual(mode, TurboBoostUnlockImageUpdater.InstalledBootAppearance(bios));
            var profile = UndervoltProfile.Create([new(1, -60, -50), new(3, -35, -30)]);
            bios = await TurboBoostUnlockImageUpdater.InstallFileAsync(compact, tuned, bios.Sha256,
                profile, true, UndervoltVccin.Minimum);
            Assert.AreEqual(mode, TurboBoostUnlockImageUpdater.InstalledBootAppearance(bios));
            bios = await TurboBoostUnlockImageUpdater.InstallFileAsync(tuned, full, bios.Sha256,
                profile, true, UndervoltVccin.Minimum, appearance: TurboBootAppearance.Default);
            Assert.AreEqual(TurboBootAppearance.Default, TurboBoostUnlockImageUpdater.InstalledBootAppearance(bios));
            Assert.AreEqual(profile, TurboBoostUnlockImageUpdater.InstalledUndervolt(bios));
            Assert.AreEqual(UndervoltVccin.Minimum, TurboBoostUnlockImageUpdater.InstalledVccin(bios));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void Version28ImageIsRecognizedAsOwn()
    {
        byte[] ffs = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", "v28", "XeonV3TurboUnlock.v28.ffs"));
        Assert.IsTrue(UndervoltFfsProfile.TryRecognizePreviousFingerprint(ffs, CancellationToken.None, out _));
        Assert.IsNotNull(TurboBoostUnlockImageUpdater.RecognizeProfile(ffs, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("v049")]
    [DataRow("v050")]
    public void PreviousImageRetainsItsProfileForUpgrade(string version)
    {
        byte[] original = File.ReadAllBytes(RepositoryTestFiles.Find("tests", "TurboUnlock", version, $"XeonV3TurboUnlock.{version}.ffs"));
        UndervoltProfile profile = UndervoltProfile.Create([new(0, -90, -90)]);
        byte[] configured = UndervoltFfsProfile.Customize(original, profile, CancellationToken.None);

        Assert.IsTrue(UndervoltFfsProfile.TryRecognizePreviousFingerprint(configured, CancellationToken.None, out var decoded));
        Assert.AreEqual(profile, decoded);
        Assert.IsNotNull(TurboBoostUnlockImageUpdater.RecognizeProfile(configured, CancellationToken.None));
    }
}
