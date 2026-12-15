using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.App.Hardware;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class TpmTxtCapabilityTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HypervisorObservationsDoNotClassifyNativeFirmware(bool observedEnabled)
    {
        TpmTxtCapabilitySnapshot snapshot = Create(0xFFD3FB0Bu, true, true, observedEnabled);
        Assert.AreEqual(true, snapshot.HypervisorPresent);
        Assert.IsNull(snapshot.NativeTxtFeatureControlEnabled);
        Assert.AreEqual(observedEnabled, snapshot.TxtFeatureControlEnabled);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SuccessfulNativeObservationRetainsObservedState(bool observedEnabled)
    {
        TpmTxtCapabilitySnapshot snapshot = Create(0x7FD3FB0Bu, true, true, observedEnabled);
        Assert.AreEqual(false, snapshot.HypervisorPresent);
        Assert.AreEqual(observedEnabled, snapshot.NativeTxtFeatureControlEnabled);
    }

    [TestMethod]
    public void FailedCpuIdDoesNotImplyNativeExecution()
    {
        TpmTxtCapabilitySnapshot snapshot = Create(0, false, true, false);
        Assert.IsNull(snapshot.HypervisorPresent);
        Assert.IsNull(snapshot.NativeTxtFeatureControlEnabled);
    }

    [TestMethod]
    public void FailedMsrReadDoesNotImplyDisabledTxt()
    {
        TpmTxtCapabilitySnapshot snapshot = Create(0, true, false, false);
        Assert.AreEqual(false, snapshot.HypervisorPresent);
        Assert.IsNull(snapshot.NativeTxtFeatureControlEnabled);
    }

    [TestMethod]
    public void JsonPreservesRawStateAndUnknownNativeState()
    {
        TpmTxtCapabilitySnapshot snapshot = Create(4292539275u, true, true, false);
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(snapshot,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Assert.IsTrue(json.RootElement.GetProperty("hypervisorPresent").GetBoolean());
        Assert.IsFalse(json.RootElement.GetProperty("txtFeatureControlEnabled").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null,
            json.RootElement.GetProperty("nativeTxtFeatureControlEnabled").ValueKind);
        Assert.AreEqual(4292539275u, json.RootElement.GetProperty("cpuIdLeaf1Ecx").GetUInt32());
    }

    private static TpmTxtCapabilitySnapshot Create(uint ecx, bool cpuIdRead, bool msrRead, bool enabled) =>
        new(0, 0, 0, 0, ecx, cpuIdRead, enabled,
            msrRead ? 1UL : null, msrRead, msrRead, enabled,
            enabled ? (byte)0x7F : (byte)0, enabled, enabled, null);
}
