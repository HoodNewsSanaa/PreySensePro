using PreySense.Frontend.Services;
using PreySense.Frontend.Views;

namespace PreySense.Tests;

/// <summary>Fork: holding the Predator key blacks out the screens.</summary>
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
    public void Blackout_IgnoresTinyMouseMovement()
    {
        // Fork: a resting finger or a nudged desk (a few pixels) doesn't end the black screen; real movement does.
        long travelled = 0;
        Assert.IsFalse(ScreenBlackoutWindow.IsRealMouseMovement(ref travelled, 100, 100, 101, 100));
        Assert.IsFalse(ScreenBlackoutWindow.IsRealMouseMovement(ref travelled, 101, 100, 101, 102));
        Assert.IsTrue(ScreenBlackoutWindow.IsRealMouseMovement(ref travelled, 101, 102, 111, 102));
    }

    [TestMethod]
    public void LongPress_NeverAsksWindowsToSwitchTheDisplayOff()
    {
        // On Modern Standby laptops SC_MONITORPOWER puts the laptop to sleep and shows the lock screen on wake.
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "PreySense.Frontend"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "PreySense.Core"), "*.cs", SearchOption.AllDirectories)))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            StringAssert.DoesNotMatch(File.ReadAllText(file), new System.Text.RegularExpressions.Regex("SC_MONITORPOWER|0xF170"), file);
        }
    }
}
