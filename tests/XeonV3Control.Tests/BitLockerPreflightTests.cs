using Microsoft.VisualStudio.TestTools.UnitTesting;
using XeonV3Control.Core;

namespace XeonV3Control.Tests;

[TestClass]
public sealed class BitLockerPreflightTests
{
    [TestMethod]
    public void EvaluateReturnsNotEncryptedWhenAllVolumesAreUnprotected()
    {
        Assert.AreEqual(BitLockerProtectionStatus.NotEncrypted,
            BitLockerPreflight.Evaluate(new[] { 0, 0 }, querySucceeded: true));
    }

    [TestMethod]
    public void EvaluateReturnsEncryptedWhenAnyVolumeIsProtected()
    {
        Assert.AreEqual(BitLockerProtectionStatus.Encrypted,
            BitLockerPreflight.Evaluate(new[] { 0, 1, 0 }, querySucceeded: true));
    }

    [TestMethod]
    public void EvaluateReturnsUnknownWhenQueryFails()
    {
        Assert.AreEqual(BitLockerProtectionStatus.Unknown,
            BitLockerPreflight.Evaluate(new[] { 0, 0 }, querySucceeded: false));
    }

    [TestMethod]
    public void EvaluateReturnsUnknownForUnknownOrEmptyStatuses()
    {
        Assert.AreEqual(BitLockerProtectionStatus.Unknown,
            BitLockerPreflight.Evaluate(Array.Empty<int>(), querySucceeded: true));
        Assert.AreEqual(BitLockerProtectionStatus.Unknown,
            BitLockerPreflight.Evaluate(new[] { 0, 2 }, querySucceeded: true));
        Assert.AreEqual(BitLockerProtectionStatus.Unknown,
            BitLockerPreflight.Evaluate(new[] { 99 }, querySucceeded: true));
    }
}
