using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Battery;

namespace PreySense.Tests;

[TestClass]
public sealed class ChargeLimitCheckTests
{
    [TestMethod]
    public void FirmwareAtFull_WithTheLimitOn_SendsItAgain()
    {
        Assert.AreEqual(ChargeLimitCheck.Action.Resend, ChargeLimitCheck.Decide(true, BatteryHealthControlState.Full));
        Assert.AreEqual(ChargeLimitCheck.Action.None, ChargeLimitCheck.Decide(true, BatteryHealthControlState.Optimized));
    }

    [TestMethod]
    public void LimitOff_OrCalibration_OrUnreadable_LeavesTheFirmwareAlone()
    {
        Assert.AreEqual(ChargeLimitCheck.Action.None, ChargeLimitCheck.Decide(false, BatteryHealthControlState.Full));
        Assert.AreEqual(ChargeLimitCheck.Action.LeaveAlone, ChargeLimitCheck.Decide(true, BatteryHealthControlState.Calibration));
        Assert.AreEqual(ChargeLimitCheck.Action.LeaveAlone, ChargeLimitCheck.Decide(true, BatteryHealthControlState.Unknown));
        Assert.AreEqual(ChargeLimitCheck.Action.LeaveAlone, ChargeLimitCheck.Decide(true, BatteryHealthControlState.TemporarilyInaccessible));
    }
}
