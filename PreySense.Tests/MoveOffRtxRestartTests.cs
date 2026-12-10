using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Frontend.Services;

namespace PreySense.Tests;

[TestClass]
public sealed class MoveOffRtxRestartTests
{
    [TestMethod]
    public void RelaunchArguments_KeepTheAppsOwn_AndRestoreChromiumTabs()
    {
        Assert.AreEqual("--restore-last-session --profile-directory=Default",
            AppRestarter.RelaunchArguments(@"""C:\Program Files\Brave\brave.exe"" --profile-directory=Default", chromium: true));
        Assert.AreEqual("--restore-last-session",
            AppRestarter.RelaunchArguments(@"""C:\Program Files\Brave\brave.exe""", chromium: true));
        Assert.IsNull(AppRestarter.RelaunchArguments(@"C:\Tools\app.exe", chromium: false));
        Assert.AreEqual(@"-file ""a b.txt""", AppRestarter.RelaunchArguments(@"C:\Tools\app.exe -file ""a b.txt""", chromium: false));
        Assert.AreEqual("--restore-last-session", AppRestarter.RelaunchArguments(@"""C:\b.exe"" --restore-last-session", chromium: true),
            "Not added twice.");
    }

    [TestMethod]
    public void StripProgram_HandlesQuotedAndBarePaths()
    {
        Assert.AreEqual(" --a", AppRestarter.StripProgram(@"""C:\x y\a.exe"" --a"));
        Assert.AreEqual("--a", AppRestarter.StripProgram(@"C:\a.exe --a"));
        Assert.AreEqual(string.Empty, AppRestarter.StripProgram(@"C:\a.exe"));
        Assert.AreEqual(string.Empty, AppRestarter.StripProgram(@"""C:\a.exe"));
    }

    [TestMethod]
    public void ChromiumGraphicsProcess_IsRecognizedFromItsCommandLine()
    {
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.IsChromiumGpuProcess(
            @"""C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe"" --type=gpu-process --gpu-preferences=x"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.IsChromiumGpuProcess(
            @"""C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe"" --type=renderer"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.IsChromiumGpuProcess(null));
    }

    [TestMethod]
    public void Compositor_IsRestartedOnlyWhenWindowsAloneHoldsTheRtx()
    {
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.ShouldRestartDwm(new[] { "dwm" }));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.ShouldRestartDwm(new[] { "dwm", "csrss", "process 42" }));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.ShouldRestartDwm(new[] { "dwm", "steam" }), "An app would keep it awake anyway.");
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.ShouldRestartDwm(new[] { "SearchHost" }), "No compositor, nothing to restart.");
    }

    [TestMethod]
    public void WindowsHostsThatRestartThemselves_IncludeStartAndSearch()
    {
        foreach (string name in new[] { "StartMenuExperienceHost", "SearchHost", "CrossDeviceResume" })
            Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.RestartableWindowsHosts.Contains(name), name);
        foreach (string name in new[] { "explorer", "dwm", "csrss", "winlogon", "lsass" })
            Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.RestartableWindowsHosts.Contains(name), name);
    }

    [TestMethod]
    [TestCategory("Interactive")]
    public void ShellLauncher_StartsAProgramThroughTheDesktopShell()
    {
        // Needs a signed-in desktop with Explorer running; build servers have none.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" || Environment.GetEnvironmentVariable("CI") == "true")
            Assert.Inconclusive("No interactive desktop on the build server.");
        var before = Process.GetProcessesByName("notepad").Select(p => p.Id).ToHashSet();
        Assert.IsTrue(ShellLauncher.Start("notepad.exe", null));
        Process? started = null;
        for (int i = 0; i < 50 && started is null; i++)
        {
            Thread.Sleep(100);
            started = Process.GetProcessesByName("notepad").FirstOrDefault(p => !before.Contains(p.Id));
        }
        try { Assert.IsNotNull(started, "Notepad should have started."); }
        finally { try { started?.Kill(); } catch { } }
    }
}
