using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Frontend.Services;

namespace PreySense.Tests;

[TestClass]
public sealed class PredatorDoubleTapTests
{
    [TestMethod]
    public void SecondTapInsideTheWindow_IsADoubleTap()
    {
        var taps = new PredatorDoubleTap();
        Assert.IsFalse(taps.Register(1000));
        Assert.IsTrue(taps.Register(1000 + PredatorDoubleTap.WindowMs));
    }

    [TestMethod]
    public void SecondTapAfterTheWindow_StartsANewSingleTap()
    {
        var taps = new PredatorDoubleTap();
        Assert.IsFalse(taps.Register(1000));
        Assert.IsFalse(taps.Register(1000 + PredatorDoubleTap.WindowMs + 1));
        // ...and that one can still become a double tap.
        Assert.IsTrue(taps.Register(1000 + PredatorDoubleTap.WindowMs + 100));
    }

    [TestMethod]
    public void ThirdQuickTap_StartsOverRatherThanCountingAsAnotherDoubleTap()
    {
        var taps = new PredatorDoubleTap();
        Assert.IsFalse(taps.Register(0));
        Assert.IsTrue(taps.Register(100));
        Assert.IsFalse(taps.Register(200));
    }

    [TestMethod]
    public void AfterTheSingleTapIsActedOn_TheNextTapIsAFirstTap()
    {
        var taps = new PredatorDoubleTap();
        Assert.IsFalse(taps.Register(0));
        taps.Reset();
        Assert.IsFalse(taps.Register(100));
    }
}
