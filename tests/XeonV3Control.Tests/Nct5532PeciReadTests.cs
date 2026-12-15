using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class Nct5532PeciReadTests
{
    [TestMethod]
    public void ReadCommandsRestoreRoutineAndBuffersAndNeverIssueCpuWrites()
    {
        var state = new FakeRegisters();
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report);
        Assert.IsTrue(report.Executed);
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
        Assert.AreEqual(2, report.Responses.Count(item => item.Command == "LT_CONTROL"));
        Assert.IsTrue(report.Responses.Where(item => item.Command == "LT_CONTROL").All(item => item.ConfigDword == 9));
        Assert.IsTrue(report.Responses.All(item => item.Request[0] is 1 or 0xE1 or 0xF7));
    }

    [TestMethod]
    public void FailedCommandSetupRestoresAutonomousPollingAndAllBuffers()
    {
        var state = new FakeRegisters { FailFirstCommandWrite = true };
        var report = new Nct5532PeciReport();
        Assert.ThrowsExactly<IOException>(() => Nct5532PeciRead.Run(state.Read, state.Write, report));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void ActiveManualEngineIsRejectedBeforeAnyWrite()
    {
        var state = new FakeRegisters();
        state.Registers[1] |= 2;
        var report = new Nct5532PeciReport();
        Assert.ThrowsExactly<InvalidOperationException>(() => Nct5532PeciRead.Run(state.Read, state.Write, report));
        Assert.AreEqual(0, state.WriteCount);
        Assert.IsFalse(report.Executed);
    }

    [TestMethod]
    public void VerifiedHostPermissionsAvoidUnsupportedPeciMsrRead()
    {
        var state = new FakeRegisters { DownstreamWritePermission = 0 };
        var report = new Nct5532PeciReport();
        report.HostWritePermissions.Add(0x30, 1);
        report.HostWritePermissions.Add(0x31, 1);
        Nct5532PeciRead.Run(state.Read, state.Write, report, () => uint.MaxValue, downstreamLtTest: true);
        Assert.IsFalse(report.Responses.Any(item => item.Request[0] == 0xB1));
        Assert.IsTrue(report.Responses.Any(item => item.Request[0] == 0x65));
        Assert.IsTrue(report.LtTransaction!.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DisabledDownstreamPermissionDoesNotWriteCpuRegisters()
    {
        var state = new FakeRegisters { DownstreamWritePermission = 0 };
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, () => uint.MaxValue, downstreamLtTest: true);
        Assert.IsFalse(report.Responses.Any(item => item.Request[0] is 0x65 or 0xE5));
        Assert.AreEqual(2, report.Responses.Count(item => item.MsrValue == 0));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DownstreamCanaryFailureDoesNotChangeTarget()
    {
        var state = new FakeRegisters { RejectLtWrites = true };
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, () => uint.MaxValue, downstreamLtTest: true);
        Assert.AreEqual(1, report.Responses.Count(item => item.Request[0] == 0x65));
        Assert.IsFalse(report.LtTransaction!.CanaryAccepted);
        Assert.IsTrue(report.LtTransaction.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DownstreamWritableTargetsRestoreBothCpuTargetsAndAdditionalBuffer()
    {
        var state = new FakeRegisters { PermitLtWrites = true };
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report,
            () => state.Lt.All(value => value == 8) ? 0x001B15D1u : uint.MaxValue, downstreamLtTest: true);
        Assert.IsTrue(report.LtTransaction!.TargetChanged);
        Assert.AreEqual(0x001B15D1u, report.LtTransaction.Observations.Single(item => item.Phase == "BothTargetsTested").TpmDidVid);
        Assert.IsTrue(report.LtTransaction.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
        Assert.IsTrue(report.SavedRegisters.ContainsKey(0x13));
        CollectionAssert.AreEqual(new uint[] { 9, 9 }, state.Lt);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DownstreamReadsUseAssignedBusAndRestoreAllCommandBuffers()
    {
        var state = new FakeRegisters();
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, downstreamRead: true);
        Assert.AreEqual(2, report.Responses.Count(item => item.Command == "Downstream LT_CONTROL"));
        Assert.IsTrue(report.Responses.Where(item => item.Command == "Downstream LT_CONTROL").All(item => item.ConfigDword == 9));
        Assert.IsTrue(report.Responses.All(item => item.Request[0] is 0xF7 or 0x61));
        var requests = report.Responses.Where(item => item.Command == "Downstream IOSAD identity").ToArray();
        CollectionAssert.AreEqual(new byte[] { 0x61, 0, 0, 0xD0, 0xF7, 7 }, requests[0].Request);
        CollectionAssert.AreEqual(new byte[] { 0x61, 0, 0, 0xD0, 0xF7, 15 }, requests[1].Request);
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DownstreamUnavailableRegistersAreNotTreatedAsValidData()
    {
        var state = new FakeRegisters { RejectDownstreamReads = true };
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, downstreamRead: true);
        Assert.IsFalse(report.Responses.Any(item => item.Command == "Downstream LT_CONTROL"));
        Assert.IsTrue(report.Responses.Where(item => item.Request[0] == 0x61).All(item => item.CompletionCode == 0x90 && item.ConfigDword is null));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void SameValueWriteControlDoesNotModifyBusAssignmentOrLt()
    {
        var state = new FakeRegisters();
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, writeCheck: true);
        Assert.AreEqual(2, report.WriteChecks.Count);
        Assert.IsTrue(report.WriteChecks.All(item => item.Accepted));
        Assert.IsNull(report.LtTransaction);
        CollectionAssert.AreEqual(new uint[] { 9, 9 }, state.Lt);
        CollectionAssert.AreEqual(state.Original, state.Registers);
        Assert.IsTrue(report.RestorationVerified);
    }

    [TestMethod]
    public void DownstreamSameValueControlUsesBothAssignedBusesAndRestoresEveryBuffer()
    {
        var state = new FakeRegisters();
        var report = new Nct5532PeciReport();
        report.HostWritePermissions.Add(0x30, 1);
        report.HostWritePermissions.Add(0x31, 1);
        Nct5532PeciRead.Run(state.Read, state.Write, report, downstreamWriteCheck: true);
        Assert.AreEqual(2, report.WriteChecks.Count);
        Assert.IsTrue(report.WriteChecks.All(item => item.Accepted));
        var writes = report.Responses.Where(item => item.Request[0] == 0x65).ToArray();
        CollectionAssert.AreEqual(new byte[] { 0x65, 0, 8, 0x81, 2, 0, 0, 0x7F, 1, 0 }, writes[0].Request);
        CollectionAssert.AreEqual(new byte[] { 0x65, 0, 8, 0x81, 2, 8, 0x80, 0xFF, 1, 0 }, writes[1].Request);
        Assert.IsNull(report.LtTransaction);
        CollectionAssert.AreEqual(new uint[] { 9, 9 }, state.Lt);
        Assert.IsTrue(report.SavedRegisters.ContainsKey(0x13));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DownstreamSameValueControlRequiresHostPermissionBeforeCpuWrites()
    {
        var state = new FakeRegisters();
        var report = new Nct5532PeciReport();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Nct5532PeciRead.Run(state.Read, state.Write, report, downstreamWriteCheck: true));
        Assert.IsFalse(report.Responses.Any(item => item.Request[0] == 0x65));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void DownstreamUnavailableControlDoesNotAttemptWrite()
    {
        var state = new FakeRegisters { RejectDownstreamReads = true };
        var report = new Nct5532PeciReport();
        report.HostWritePermissions.Add(0x30, 1);
        report.HostWritePermissions.Add(0x31, 1);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Nct5532PeciRead.Run(state.Read, state.Write, report, downstreamWriteCheck: true));
        Assert.IsFalse(report.Responses.Any(item => item.Request[0] == 0x65));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void RejectedDownstreamControlIsReportedAndRestoresRegisters()
    {
        var state = new FakeRegisters { RejectDownstreamControlWrites = true };
        var report = new Nct5532PeciReport();
        report.HostWritePermissions.Add(0x30, 1);
        report.HostWritePermissions.Add(0x31, 1);
        Nct5532PeciRead.Run(state.Read, state.Write, report, downstreamWriteCheck: true);
        Assert.AreEqual(2, report.WriteChecks.Count);
        Assert.IsTrue(report.WriteChecks.All(item => !item.Accepted && item.CompletionCode == 0x90));
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void RejectedLtCanaryDoesNotAttemptTargetChange()
    {
        var state = new FakeRegisters { RejectLtWrites = true, PermitLtWrites = true };
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, () => uint.MaxValue);
        Assert.IsFalse(report.LtTransaction!.CanaryAccepted);
        Assert.IsFalse(report.LtTransaction.TargetChanged);
        Assert.AreEqual(1, report.Responses.Count(item => item.Request[0] == 0xE5));
        CollectionAssert.AreEqual(new uint[] { 9, 9 }, state.Lt);
        Assert.IsTrue(report.LtTransaction.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
    }

    [TestMethod]
    public void AcceptedButIgnoredLockedLtWritesDoNotClaimTargetChanged()
    {
        var state = new FakeRegisters();
        var report = new Nct5532PeciReport();
        Nct5532PeciRead.Run(state.Read, state.Write, report, () => uint.MaxValue);
        Assert.IsTrue(report.LtTransaction!.CanaryAccepted);
        Assert.IsFalse(report.LtTransaction.TargetChanged);
        Assert.IsTrue(report.LtTransaction.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    [TestMethod]
    public void WritableTargetsAreTestedTogetherThenBothRestored()
    {
        var state = new FakeRegisters { PermitLtWrites = true };
        var report = new Nct5532PeciReport();
        uint Tpm() => state.Lt.All(value => value == 8) ? 0x001B15D1u : uint.MaxValue;
        Nct5532PeciRead.Run(state.Read, state.Write, report, Tpm);
        Assert.IsTrue(report.LtTransaction!.TargetChanged);
        Assert.AreEqual(0x001B15D1u, report.LtTransaction.Observations.Single(item => item.Phase == "BothTargetsTested").TpmDidVid);
        Assert.AreEqual(uint.MaxValue, report.LtTransaction.Observations.Last().TpmDidVid);
        CollectionAssert.AreEqual(new uint[] { 9, 9 }, state.Lt);
        Assert.IsTrue(report.LtTransaction.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
    }

    [TestMethod]
    public void FailedTpmReadAfterChangedTargetRestoresCpuAndHwm()
    {
        var state = new FakeRegisters { PermitLtWrites = true };
        var report = new Nct5532PeciReport();
        bool injected = false;
        uint Tpm()
        {
            if (!injected && state.Lt[0] == 8) { injected = true; throw new IOException("Injected TPM read failure"); }
            return uint.MaxValue;
        }
        Assert.ThrowsExactly<IOException>(() => Nct5532PeciRead.Run(state.Read, state.Write, report, Tpm));
        CollectionAssert.AreEqual(new uint[] { 9, 9 }, state.Lt);
        Assert.IsTrue(report.LtTransaction!.CpuRestorationVerified);
        Assert.IsTrue(report.RestorationVerified);
        CollectionAssert.AreEqual(state.Original, state.Registers);
    }

    private sealed class FakeRegisters
    {
        public byte[] Registers { get; } = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        public byte[] Original { get; }
        public bool FailFirstCommandWrite { get; set; }
        public int WriteCount { get; private set; }
        public bool PermitLtWrites { get; init; }
        public bool RejectLtWrites { get; init; }
        public bool RejectDownstreamReads { get; init; }
        public bool RejectDownstreamControlWrites { get; init; }
        public ulong DownstreamWritePermission { get; init; } = 1;
        public uint[] Lt { get; } = [9, 9];
        private readonly byte[] response = new byte[9];

        public FakeRegisters()
        {
            Registers[1] = 0x95;
            Original = (byte[])Registers.Clone();
        }

        public byte Read(byte index) => index switch
        {
            0x25 => 0,
            >= 0x2A and <= 0x32 => response[index - 0x2A],
            _ => Registers[index]
        };

        public void Write(byte index, byte value)
        {
            WriteCount++;
            if (index == 8 && FailFirstCommandWrite)
            {
                FailFirstCommandWrite = false;
                throw new IOException("Injected command buffer failure");
            }
            Registers[index] = value;
            if (index != 1 || (value & 2) == 0) return;
            Registers[1] &= 0xFD;
            Array.Clear(response);
            if (Registers[8] == 0xF7) { response[1] = 0; response[2] = 0x35; return; }
            if (Registers[8] == 0xB1)
            {
                Assert.AreEqual(5, Registers[6]);
                Assert.AreEqual(9, Registers[7]);
                Assert.AreEqual(0x54, Registers[0x0D]);
                response[0] = 0x40;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(response.AsSpan(1, 8), DownstreamWritePermission);
                return;
            }
            if (Registers[8] == 0x65)
            {
                Assert.AreEqual(11, Registers[6]);
                Assert.AreEqual(1, Registers[7]);
                uint controlAddress = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Registers.AsSpan(0x0C, 4));
                if ((controlAddress & 0xFFFFFF) == 0x028108)
                {
                    Assert.AreEqual(Registers[5] == 0x30 ? 0x028108u : 0x08028108u, controlAddress);
                    Assert.AreEqual(Registers[5] == 0x30 ? 0x17F00u : 0x1FF80u,
                        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Registers.AsSpan(0x10, 4)));
                    response[0] = RejectDownstreamControlWrites ? (byte)0x90 : (byte)0x40;
                    return;
                }
                Assert.AreEqual(Registers[5] == 0x30 ? 7 : 15, Registers[0x0F]);
                response[0] = RejectLtWrites ? (byte)0x90 : (byte)0x40;
                if (!RejectLtWrites && PermitLtWrites) Lt[Registers[5] - 0x30] = Registers[0x10];
                return;
            }
            if (Registers[8] == 0x61)
            {
                Assert.AreEqual(6, Registers[6]);
                Assert.AreEqual(5, Registers[7]);
                response[0] = RejectDownstreamReads ? (byte)0x90 : (byte)0x40;
                uint downstreamAddress = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Registers.AsSpan(0x0C, 4));
                uint downstreamValue = (downstreamAddress & 0xFFFFFF) switch
                {
                    0x028000 => 0x2F288086u,
                    0x028108 => Registers[5] == 0x30 ? 0x17F00u : 0x1FF80u,
                    0x0F8000 => 0x8D448086u,
                    0xF7D000 => 0x2FFD8086u,
                    0xF7D0D0 => Lt[Registers[5] - 0x30],
                    _ => uint.MaxValue
                };
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(5, 4), downstreamValue);
                return;
            }
            if (Registers[8] == 0xE5)
            {
                Assert.AreEqual(10, Registers[6]);
                Assert.AreEqual(1, Registers[7]);
                response[0] = 0x40;
                if (Registers[0x0C] == 8 && Registers[0x0D] == 0x81 && Registers[0x0E] == 2)
                {
                    uint original = Registers[5] == 0x30 ? 0x17F00u : 0x1FF80u;
                    Assert.AreEqual(original, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Registers.AsSpan(0x0F, 4)));
                    return;
                }
                if (RejectLtWrites) { response[0] = 0x90; return; }
                if (PermitLtWrites) Lt[Registers[5] - 0x30] = Registers[0x0F];
                return;
            }
            if (Registers[8] != 0xE1) return;
            response[0] = 0x40;
            uint address = (uint)(Registers[0x0C] | Registers[0x0D] << 8 | Registers[0x0E] << 16);
            uint result = address switch
            {
                0x028000 => 0x2F288086u,
                0x028108 => Registers[5] == 0x30 ? 0x17F00u : 0x1FF80u,
                0x17D000 => 0x2FFD8086u,
                0x1F3000 => 0x2FC08086u,
                0x17D0D0 => Lt[Registers[5] - 0x30],
                0x17D0F4 => (uint)(Registers[5] - 0x30),
                0x17D0F0 => Registers[5] == 0x30 ? 0x1040u : 0x1240u,
                _ => 0x80000000u
            };
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(5, 4), result);
        }
    }
}
