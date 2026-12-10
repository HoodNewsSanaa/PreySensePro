using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Gpu;

namespace PreySense.Tests;

[TestClass]
public sealed class NvidiaPreferredGpuTests
{
    [TestMethod]
    public void DriverSettingLayout_MatchesNvdrsSettingV1()
    {
        // NVDRS_SETTING_V1: 4 + 2048*2 + 5*4 + 4100 + 4100 bytes; the version word carries this size.
        Assert.AreEqual(12320, Marshal.SizeOf<NvidiaPreferredGpu.Setting>());
    }

    [TestMethod]
    public void Choice_IsIntegratedOnlyForTheIntegratedValue()
    {
        Assert.IsTrue(new NvidiaPreferredGpu.Choice(new(NvidiaPreferredGpu.Integrated, false), new(0, false)).IsIntegrated);
        Assert.IsFalse(new NvidiaPreferredGpu.Choice(new(NvidiaPreferredGpu.HighPerformance, false), new(1, false)).IsIntegrated);
    }

    /// <summary>Live: sets the driver's global choice to Integrated and back. Run by hand on an NVIDIA laptop only.</summary>
    [TestMethod]
    [TestCategory("Hardware")]
    public void LiveRoundTrip_SetsIntegratedAndPutsTheOriginalBack()
    {
        if (!NvidiaPreferredGpu.TryRead(out var original))
            Assert.Inconclusive("No NVIDIA driver settings here.");
        try
        {
            Assert.IsTrue(NvidiaPreferredGpu.TrySetIntegrated());
            Assert.IsTrue(NvidiaPreferredGpu.TryRead(out var integrated));
            Assert.IsTrue(integrated.IsIntegrated);
        }
        finally
        {
            Assert.IsTrue(NvidiaPreferredGpu.TryRestore(original));
        }
        Assert.IsTrue(NvidiaPreferredGpu.TryRead(out var restored));
        Assert.AreEqual(original.McCompat.Current, restored.McCompat.Current);
        Assert.AreEqual(original.RenderingMode.Current, restored.RenderingMode.Current);
    }
}
