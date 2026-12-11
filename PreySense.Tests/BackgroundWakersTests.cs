using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
public sealed class BackgroundWakersTests
{
    [TestMethod]
    public void PausedTasks_AreOfficesAndNvidiasOnly()
    {
        Assert.IsTrue(BackgroundWakers.IsPausedTask(@"\Microsoft\Office\Office Feature Updates"));
        Assert.IsTrue(BackgroundWakers.IsPausedTask(@"\Microsoft\Office\Office Automatic Updates 2.0"));
        Assert.IsTrue(BackgroundWakers.IsPausedTask(@"\NvDriverUpdateCheckDaily_{B2FE1952-0186-46C3-BAEC-A80AA35AC5B8}"));
        Assert.IsTrue(BackgroundWakers.IsPausedTask(@"\NVIDIA App SelfUpdate_{B2FE1952-0186-46C3-BAEC-A80AA35AC5B8}"));

        Assert.IsFalse(BackgroundWakers.IsPausedTask(@"\PreySense"));
        Assert.IsFalse(BackgroundWakers.IsPausedTask(@"\PreySense Boot"));
        Assert.IsFalse(BackgroundWakers.IsPausedTask(@"\Microsoft\Windows\Defrag\ScheduledDefrag"));
        Assert.IsFalse(BackgroundWakers.IsPausedTask(@"\Microsoft\OfficeTools\Other"), "only the Office folder itself");
    }

    [TestMethod]
    public void WebView2Flag_IsAddedToTheUsersArguments_AndOnlyOurChangeIsUndone()
    {
        const string flag = "--disable-gpu-process-for-dx12-info-collection";
        Assert.AreEqual(flag, BackgroundWakers.WithSkipDx12Info(null));
        Assert.AreEqual("--foo " + flag, BackgroundWakers.WithSkipDx12Info("--foo "));
        Assert.AreEqual("--foo " + flag, BackgroundWakers.WithSkipDx12Info("--foo " + flag), "already there: unchanged");

        Assert.IsTrue(BackgroundWakers.ShouldRestoreWebView2(flag, null));
        Assert.IsTrue(BackgroundWakers.ShouldRestoreWebView2("--foo " + flag, "--foo"));
        Assert.IsFalse(BackgroundWakers.ShouldRestoreWebView2("--bar", null), "changed by the user since");
        Assert.IsFalse(BackgroundWakers.ShouldRestoreWebView2(null, null), "already back");
    }
}
