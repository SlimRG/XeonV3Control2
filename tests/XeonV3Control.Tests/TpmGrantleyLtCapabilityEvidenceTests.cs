using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmGrantleyLtCapabilityEvidenceTests
{
    [TestMethod]
    public void CoherentEnabledLayersDoNotReportSplitCapability()
    {
        TpmGrantleyLtCapabilityCorrelation correlation =
            TpmGrantleyLtCapabilityEvidence.BuildCorrelation(new[]
            {
                Snapshot(127, nativeTxtEnabled: true, ltFeatureLayersEnabled: true),
                Snapshot(255, nativeTxtEnabled: true, ltFeatureLayersEnabled: true)
            });

        Assert.IsTrue(correlation.EvidenceAvailable);
        Assert.IsTrue(correlation.AllSocketsNativeTxtEnabled);
        Assert.IsTrue(correlation.AllSocketsLtFeatureLayersEnabled);
        Assert.IsFalse(correlation.AnySocketMemoryLtSupportDisabled);
        Assert.IsFalse(correlation.AnySocketIioLtDisabled);
        Assert.IsFalse(correlation.AnySocketIioLtSxDisabled);
        Assert.IsFalse(correlation.SocketAsymmetryObserved);
        Assert.IsTrue(correlation.CapabilityLayersConsistentOnAllSockets);
        Assert.IsFalse(correlation.SplitCapabilityStateObserved);
    }

    [TestMethod]
    public void NativeTxtWithIioLtDisabledReportsSplitCapability()
    {
        TpmGrantleyLtCapabilityCorrelation correlation =
            TpmGrantleyLtCapabilityEvidence.BuildCorrelation(new[]
            {
                Snapshot(127, nativeTxtEnabled: true, ltFeatureLayersEnabled: false, iioLtDisabled: true),
                Snapshot(255, nativeTxtEnabled: true, ltFeatureLayersEnabled: false, iioLtDisabled: true)
            });

        Assert.IsTrue(correlation.EvidenceAvailable);
        Assert.IsTrue(correlation.AllSocketsNativeTxtEnabled);
        Assert.IsFalse(correlation.AllSocketsLtFeatureLayersEnabled);
        Assert.IsTrue(correlation.AnySocketIioLtDisabled);
        Assert.IsFalse(correlation.SocketAsymmetryObserved);
        Assert.IsFalse(correlation.CapabilityLayersConsistentOnAllSockets);
        Assert.IsTrue(correlation.SplitCapabilityStateObserved);
    }

    [TestMethod]
    public void DifferentLtFeatureDisableStateReportsSocketAsymmetry()
    {
        TpmGrantleyLtCapabilityCorrelation correlation =
            TpmGrantleyLtCapabilityEvidence.BuildCorrelation(new[]
            {
                Snapshot(127, nativeTxtEnabled: true, ltFeatureLayersEnabled: true),
                Snapshot(255, nativeTxtEnabled: true, ltFeatureLayersEnabled: false, iioLtSxDisabled: true)
            });

        Assert.IsTrue(correlation.EvidenceAvailable);
        Assert.IsTrue(correlation.SocketAsymmetryObserved);
        Assert.IsTrue(correlation.AnySocketIioLtSxDisabled);
        Assert.IsTrue(correlation.SplitCapabilityStateObserved);
    }

    [TestMethod]
    public void MissingCapabilityReadRemainsNonConclusive()
    {
        TpmGrantleyTxtCapabilitySnapshot incomplete = Snapshot(
            127,
            nativeTxtEnabled: true,
            ltFeatureLayersEnabled: true) with
        {
            Capid2 = null,
            IioLtDisabled = null,
            IioLtSxDisabled = null,
            LtFeatureLayersEnabled = null,
            CapabilityLayersConsistent = null
        };

        TpmGrantleyLtCapabilityCorrelation correlation =
            TpmGrantleyLtCapabilityEvidence.BuildCorrelation(new[] { incomplete });

        Assert.IsFalse(correlation.EvidenceAvailable);
        Assert.IsFalse(correlation.SplitCapabilityStateObserved);
    }

    private static TpmGrantleyTxtCapabilitySnapshot Snapshot(
        byte uncoreBus,
        bool nativeTxtEnabled,
        bool ltFeatureLayersEnabled,
        bool memoryLtSupportDisabled = false,
        bool iioLtDisabled = false,
        bool iioLtSxDisabled = false)
    {
        bool layersConsistent = nativeTxtEnabled == ltFeatureLayersEnabled;
        return new TpmGrantleyTxtCapabilitySnapshot(
            IioBus: uncoreBus == 127 ? (byte)0 : (byte)128,
            UncoreBus: uncoreBus,
            VendorDevice: 0x12348086u,
            Capid0: 0x00188104u,
            Capid1: memoryLtSupportDisabled ? 1u << 30 : 0u,
            Capid2: (iioLtDisabled ? 1u << 16 : 0u) | (iioLtSxDisabled ? 1u << 17 : 0u),
            TwoSocketSku: true,
            FitBootEnabled: nativeTxtEnabled,
            VmxEnabled: true,
            SmxEnabled: nativeTxtEnabled,
            LtProduction: nativeTxtEnabled,
            LtSxEnabled: nativeTxtEnabled,
            MemoryLtSupportDisabled: memoryLtSupportDisabled,
            IioLtDisabled: iioLtDisabled,
            IioLtSxDisabled: iioLtSxDisabled,
            LtFeatureLayersEnabled: ltFeatureLayersEnabled,
            TxtEnableTripletConsistent: true,
            NativeTxtCapabilityEnabled: nativeTxtEnabled,
            CapabilityLayersConsistent: layersConsistent,
            Error: null);
    }
}
