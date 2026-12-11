using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Gpu;

namespace PreySense.Tests;

[TestClass]
public sealed class VulkanDriverFilterTests
{
    [TestMethod]
    public void WithNvidiaHidden_AddsNvidiasFilter_KeepingTheUsersOwn()
    {
        Assert.AreEqual("*nv-vk*", VulkanDriverFilter.WithNvidiaHidden(null));
        Assert.AreEqual("*nv-vk*", VulkanDriverFilter.WithNvidiaHidden("  "));
        Assert.AreEqual("*amd*,*nv-vk*", VulkanDriverFilter.WithNvidiaHidden("*amd*"));
        Assert.AreEqual("*amd*,*nv-vk*", VulkanDriverFilter.WithNvidiaHidden("*amd*, "));
        Assert.AreEqual("*amd*, *NV-VK*", VulkanDriverFilter.WithNvidiaHidden("*amd*, *NV-VK*"), "already there: unchanged");
    }

    [TestMethod]
    public void ShouldRestore_OnlyUndoesWhatPreySenseWrote()
    {
        Assert.IsTrue(VulkanDriverFilter.ShouldRestore("*nv-vk*", null));
        Assert.IsTrue(VulkanDriverFilter.ShouldRestore("*amd*,*nv-vk*", "*amd*"));
        Assert.IsFalse(VulkanDriverFilter.ShouldRestore("*intel*", null), "changed by the user since");
        Assert.IsFalse(VulkanDriverFilter.ShouldRestore(null, null), "already back");
        Assert.IsFalse(VulkanDriverFilter.ShouldRestore("*nv-vk*", "*nv-vk*"), "the user hid it themself");
    }
}
