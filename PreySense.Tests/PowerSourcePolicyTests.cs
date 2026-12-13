using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Core.Hardware;
using PreySense.Core.Services;

namespace PreySense.Tests;

[TestClass]
public sealed class PowerSourcePolicyTests
{
    [TestMethod]
    public void UsbCChargeMode_TurnsUsbCPowerIntoBattery_Only()
    {
        Assert.AreEqual(PowerSourceKind.Battery, PowerSourcePolicy.Effective(PowerSourceKind.Ac, true, PowerInletKind.UsbCPd));

        Assert.AreEqual(PowerSourceKind.Ac, PowerSourcePolicy.Effective(PowerSourceKind.Ac, true, PowerInletKind.Barrel),
            "the barrel charger is always plugged in");
        Assert.AreEqual(PowerSourceKind.Ac, PowerSourcePolicy.Effective(PowerSourceKind.Ac, false, PowerInletKind.UsbCPd),
            "setting off");
        Assert.AreEqual(PowerSourceKind.Ac, PowerSourcePolicy.Effective(PowerSourceKind.Ac, true, null),
            "inlet unknown: plugged in");
        Assert.AreEqual(PowerSourceKind.Battery, PowerSourcePolicy.Effective(PowerSourceKind.Battery, true, PowerInletKind.UsbCPd));
        Assert.AreEqual(PowerSourceKind.Unknown, PowerSourcePolicy.Effective(PowerSourceKind.Unknown, true, PowerInletKind.UsbCPd));
    }

    [TestMethod]
    public void InletStillSettling_OnlyWhilePluggedInWithTheModeOn()
    {
        Assert.IsTrue(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Ac, true, null));
        Assert.IsTrue(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Ac, true, PowerInletKind.Unknown));
        Assert.IsTrue(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Ac, true, PowerInletKind.Battery));

        Assert.IsFalse(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Ac, true, PowerInletKind.UsbCPd));
        Assert.IsFalse(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Ac, true, PowerInletKind.Barrel));
        Assert.IsFalse(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Ac, false, null));
        Assert.IsFalse(PowerSourcePolicy.InletStillSettling(PowerSourceKind.Battery, true, null));
    }
}
