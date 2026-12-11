using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Gpu;

namespace PreySense.Tests;

[TestClass]
public sealed class RtxGuardOverrideFilterTests
{
    [TestMethod]
    public void NvidiaDisplayContainer_IsTheOnlyDriverComponentLetThrough()
    {
        Assert.IsTrue(RtxGuard.IsOverridableEntry(
            @"C:\WINDOWS\System32\DriverStore\FileRepository\nvacegpu.inf_amd64_c2eddbdb82d77829\Display.NvContainer\NVDisplay.Container.exe"));
        Assert.IsTrue(RtxGuard.IsOverridableEntry(
            @"C:\Windows\System32\DriverStore\FileRepository\nv_dispi.inf_amd64_0123\Display.NvContainer\NVDisplay.Container.exe"));

        Assert.IsFalse(RtxGuard.IsOverridableEntry(
            @"C:\WINDOWS\System32\DriverStore\FileRepository\nvacegpu.inf_amd64_c2eddbdb82d77829\nvcplui.exe"));
        Assert.IsFalse(RtxGuard.IsOverridableEntry(
            @"C:\Program Files\NVIDIA Corporation\NvContainer\nvcontainer.exe"));
        Assert.IsFalse(RtxGuard.IsOverridableEntry(
            @"C:\Program Files\NVIDIA Corporation\Display.NvContainer\NVDisplay.Container.exe"),
            "only the driver's own copy, from the DriverStore");
        Assert.IsFalse(RtxGuard.IsOverridableEntry("DirectXUserGlobalSettings"));
        Assert.IsFalse(RtxGuard.IsOverridableEntry(@"C:\Users\me\Desktop\PreySense\PreySense.exe"));
        Assert.IsTrue(RtxGuard.IsOverridableEntry(@"D:\Games\Hearts of Iron IV\hoi4.exe"));
    }
}
