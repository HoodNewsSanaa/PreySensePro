using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Core.Services;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
public sealed class ManualModeOverrideTests
{
    private const byte Balanced = 0x01, Performance = 0x04, BatteryMax = ProfileManager.BatteryMax;

    [TestMethod]
    public void APick_StaysOnTheSourceItWasMadeOn()
    {
        var (mode, keep) = ManualModeOverride.Resolve(Balanced, (int)PowerSourceKind.Battery, PowerSourceKind.Battery, BatteryMax);
        Assert.AreEqual(Balanced, mode, "a repeated battery event must not put Battery Max back");
        Assert.IsTrue(keep);
    }

    [TestMethod]
    public void APick_GivesWayWhenThePowerSourceChanges()
    {
        var (mode, keep) = ManualModeOverride.Resolve(Performance, (int)PowerSourceKind.Ac, PowerSourceKind.Battery, BatteryMax);
        Assert.AreEqual(BatteryMax, mode, "unplugging lands in the battery mode");
        Assert.IsFalse(keep);
    }

    [TestMethod]
    public void NoPick_UsesTheSourceMode_AndUnknownSourceKeepsThePick()
    {
        Assert.AreEqual((BatteryMax, true), ManualModeOverride.Resolve(null, null, PowerSourceKind.Battery, BatteryMax));
        Assert.AreEqual((Balanced, true), ManualModeOverride.Resolve(Performance, (int)PowerSourceKind.Ac, PowerSourceKind.Unknown, Balanced));
    }

    [TestMethod]
    public void Record_SavesOnlyAPickThatDiffersFromTheSourceMode()
    {
        Assert.AreEqual(((byte?)Balanced, (int?)PowerSourceKind.Battery), ManualModeOverride.Record(Balanced, PowerSourceKind.Battery, BatteryMax));
        Assert.AreEqual(((byte?)null, (int?)null), ManualModeOverride.Record(BatteryMax, PowerSourceKind.Battery, BatteryMax));
        Assert.AreEqual(((byte?)null, (int?)null), ManualModeOverride.Record(Balanced, PowerSourceKind.Unknown, BatteryMax));
    }
}
