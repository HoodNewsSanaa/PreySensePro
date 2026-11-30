using PreySense.Frontend.Services;
using PreySense.Helpers;

namespace PreySense.Tests;

/// <summary>Fork: holding the Predator key switches the screen off.</summary>
[TestClass]
public class PredatorLongPressTests
{
    [TestMethod]
    public void ShortTap_IsNotLongPress()
    {
        Assert.IsFalse(KeyboardHook.IsPredatorLongPress(10_000, 10_150));
        Assert.IsFalse(KeyboardHook.IsPredatorLongPress(10_000, 10_000 + KeyboardHook.PredatorLongPressMs - 1));
    }

    [TestMethod]
    public void HoldingPastThreshold_IsLongPress()
    {
        Assert.IsTrue(KeyboardHook.IsPredatorLongPress(10_000, 10_000 + KeyboardHook.PredatorLongPressMs));
        Assert.IsTrue(KeyboardHook.IsPredatorLongPress(10_000, 12_500));
    }

    [TestMethod]
    public async Task ScreenOff_WaitsForInputToSettle_ThenSwitchesOff()
    {
        int calls = 0;
        ScreenPower.SwitchOffOverride = () => { calls++; return true; };
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Assert.IsTrue(await ScreenPower.TurnOffAfterSettleAsync());
            Assert.AreEqual(1, calls);
            Assert.IsTrue(started.Elapsed >= ScreenPower.SettleDelay - TimeSpan.FromMilliseconds(30));
        }
        finally { ScreenPower.SwitchOffOverride = null; }
    }
}
