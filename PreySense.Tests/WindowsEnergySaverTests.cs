using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
public sealed class WindowsEnergySaverTests
{
    [TestMethod]
    public void LeavingBatteryMax_TurnsEnergySaverOff_WheneverItIsOn()
    {
        Assert.IsTrue(WindowsEnergySaver.ShouldTurnOff(WindowsEnergySaver.On));
        Assert.IsFalse(WindowsEnergySaver.ShouldTurnOff(WindowsEnergySaver.Off), "already off");
        Assert.IsFalse(WindowsEnergySaver.ShouldTurnOff(null), "no switch on this Windows");
    }
}
