using System.Drawing;
using PreySense.Rgb;

namespace PreySense.Tests;

[TestClass]
public class WindowsDynamicLightingTests
{
    [TestMethod]
    public void SettingsColor_IsDecodedAsAbgr()
    {
        // Windows' default blue accent is stored as 0xFFD47800.
        var color = WindowsDynamicLightingState.FromAbgr(unchecked((int)0xFFD47800));
        Assert.AreEqual(Color.FromArgb(0x00, 0x78, 0xD4).ToArgb(), color.ToArgb());
    }

    [TestMethod]
    public void Gradient_SpansBothColorsAcrossFourZones()
    {
        var state = new WindowsDynamicLightingState(true, WindowsLightingEffect.Gradient,
            Color.FromArgb(0, 0, 0), Color.FromArgb(255, 30, 90), 100, 5);
        var zones = state.GradientZones();
        Assert.AreEqual(Color.FromArgb(0, 0, 0).ToArgb(), zones[0].ToArgb());
        Assert.AreEqual(Color.FromArgb(85, 10, 30).ToArgb(), zones[1].ToArgb());
        Assert.AreEqual(Color.FromArgb(255, 30, 90).ToArgb(), zones[3].ToArgb());
    }
}
