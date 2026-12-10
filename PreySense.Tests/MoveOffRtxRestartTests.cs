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
    [TestCategory("Interactive")]
    public void ShellLauncher_StartsAProgramThroughTheDesktopShell()
    {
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
