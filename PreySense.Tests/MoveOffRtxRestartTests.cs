using System;
using System.Collections.Generic;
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
    public void GraphicsWorkerRequiresAProcessRoleRatherThanAnEmbeddedArgument()
    {
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.IsChromiumGpuProcess(
            @"C:\random.exe --type=gpu-process-other"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.IsChromiumGpuProcess(
            @"C:\random.exe --url=https://example.org/--type=gpu-process"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.IsChromiumGpuProcess(
            @"C:\random.exe --type=gpu-process --other"));
    }

    [TestMethod]
    public void PackageHelperCanHaveItsOwnPreferenceWithoutTargetingShellPackages()
    {
        const string helper = @"C:\Program Files\WindowsApps\Vendor.Package_1\bin\helper.exe";
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.ShouldPinPackageExecutable(
            helper, "Vendor.Package_123!App", @"C:\Windows\"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.ShouldPinPackageExecutable(
            helper, helper, @"C:\Windows\"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.ShouldPinPackageExecutable(
            helper, "Microsoft.Windows.Search_123!App", @"C:\Windows\"));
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
        foreach (string name in new[] { "StartMenuExperienceHost", "SearchHost", "CrossDeviceResume", "ShellHost" })
            Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.RestartableWindowsHosts.Contains(name), name);
        foreach (string name in new[] { "explorer", "dwm", "csrss", "winlogon", "lsass", "ApplicationFrameHost" })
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
    [TestMethod]
    public void Steam_IsQuitAndStartedWithItsOwnCommands()
    {
        var steam = AppRestarter.OwnQuitFor(new[] { @"C:\Program Files (x86)\Steam\steam.exe" });
        Assert.IsNotNull(steam);
        Assert.AreEqual("-shutdown", steam.QuitArgs);
        Assert.AreEqual("-silent", steam.StartArgs);
        Assert.IsNull(AppRestarter.OwnQuitFor(new[] { @"C:\Program Files\Brave\brave.exe" }));
    }

    [TestMethod]
    public void EachApp_IsTriedAtMostTwicePerPress()
    {
        var tries = new System.Collections.Generic.Dictionary<string, int>();
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.TryOnceMore(tries, "brave"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.TryOnceMore(tries, "BRAVE"), "Case doesn't matter once the comparer is set.");
        var counted = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.TryOnceMore(counted, "brave"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.TryOnceMore(counted, "Brave"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.TryOnceMore(counted, "brave"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.TryOnceMore(counted, "steam"), "Other apps count separately.");
    }

    [TestMethod]
    public void WakeLine_ShowsThreeProgramsAndCountsTheRest()
    {
        var five = new[] { "LockApp", "SearchHost", "steam", "WhatsApp.Root", "dwm" };
        Assert.AreEqual("LockApp, SearchHost, steam +2", PreySense.Frontend.ViewModels.MainViewModel.WakeWhat(five, shortList: true));
        Assert.AreEqual(string.Join(", ", five), PreySense.Frontend.ViewModels.MainViewModel.WakeWhat(five, shortList: false));
        Assert.IsFalse(string.IsNullOrWhiteSpace(PreySense.Frontend.ViewModels.MainViewModel.WakeWhat(Array.Empty<string>(), shortList: true)));
    }

    [TestMethod]
    public void MoveToRtx_LeavesIntelsOwnSoftwareAlone()
    {
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.IsIntelSoftware(@"C:\Program Files\Intel\Intel Graphics Software\IntelGraphicsSoftware.exe"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.IsIntelSoftware(@"C:\Program Files\WindowsApps\AppUp.IntelGraphicsExperience_1.0_x64__8j3eq9eme6ctt\igcc.exe"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.IsIntelSoftware(@"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe"));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.IsIntelSoftware(null));
    }
    [TestMethod]
    public void MoveToRtx_PicksOnlyWhatDrawsMostlyOnIntel()
    {
        const ulong MB = 1024 * 1024;
        var intel = new System.Collections.Generic.HashSet<string> { "intel" };
        var memory = new[]
        {
            (1, "intel", 40 * MB),                      // explorer: all on Intel
            (2, "intel", 4 * MB), (2, "rtx", 300 * MB), // browser: a little video memory on Intel
            (3, "intel", 30 * MB), (3, "rtx", 80 * MB), // more on the RTX
            (4, "intel", 10 * MB),                      // too little to count
        };
        CollectionAssert.AreEqual(new[] { 1 }, PreySense.Frontend.ViewModels.MainViewModel.DrawingMostlyOnIntel(memory, intel));
        CollectionAssert.AreEqual(new[] { 1, 3 },
            PreySense.Frontend.ViewModels.MainViewModel.DrawingMostlyOnIntel(memory, intel, anyPart: new HashSet<int> { 2, 3, 4 }),
            "Windows' own parts count as soon as a real part of them is on Intel.");
    }
    [TestMethod]
    public void WhatsAppAndGameBar_AreHandledButOtherAppsArent()
    {
        Assert.IsTrue(AppRestarter.EndsSafelyFromTray("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App"));
        Assert.IsFalse(AppRestarter.EndsSafelyFromTray("Claude_pzs8sxrjxfjjc!Claude"));
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.ShouldRestartDwm(new[] { "csrss", "dwm", "System" }),
            "The kernel (System) on the RTX doesn't stop the compositor restart.");
    }
    [TestMethod]
    public void SleepInBackground_WaitsForStartupAndTheWindowToGoAway()
    {
        var hold = PreySense.Frontend.ViewModels.MainViewModel.StartupSleepHold;
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.ShouldSleepInBackground(true, hold, disposed: false));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.ShouldSleepInBackground(true, hold - TimeSpan.FromSeconds(1), disposed: false),
            "Not during the startup restore.");
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.ShouldSleepInBackground(false, hold, disposed: false));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.ShouldSleepInBackground(true, hold, disposed: true));
    }
    [TestMethod]
    public void RtxCountsAsFullyOff_OnlyWhenWindowsPowersItsSlotDown()
    {
        Assert.IsTrue(RtxPowerSensor.IsPowerDownObserved(4, 4, false));
        Assert.IsTrue(RtxPowerSensor.IsPowerDownObserved(4, 4, null));
        Assert.IsFalse(RtxPowerSensor.IsPowerDownObserved(4, 4, true));
        Assert.IsFalse(RtxPowerSensor.IsPowerDownObserved(1, null, false));
        Assert.IsFalse(RtxPowerSensor.IsPowerDownObserved(4, 1, false));
        Assert.IsFalse(RtxPowerSensor.IsPowerDownObserved(4, null, false));
        Assert.IsFalse(RtxPowerSensor.IsPowerDownObserved(null, 4, false));
        Assert.IsFalse(RtxPowerSensor.IsPowerDownObserved(3, 4, false));
    }
    [TestMethod, TestCategory("Hardware")]
    public void RtxSlotPowerState_ReadsFromWindows()
    {
        int? rtx = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE");
        if (rtx is null) Assert.Inconclusive("No NVIDIA display adapter.");
        int? slot = PreySense.Helpers.DeviceHelper.GetDisplayDeviceSlotPowerState("VEN_10DE");
        Console.WriteLine($"RTX D{rtx - 1}, slot D{slot - 1}");
        Assert.IsNotNull(slot);
        Assert.IsTrue(slot <= rtx || rtx == 1, "A slot is never in a deeper state than the device on it.");
    }
    [TestMethod]
    public void LaunchWatcher_ReadsAProgramPathRightAway()
    {
        string? path = PreySense.Frontend.ViewModels.MainViewModel.ImagePath(Environment.ProcessId);
        Assert.IsNotNull(path);
        Assert.AreEqual(Environment.ProcessPath, path, ignoreCase: true);
        Assert.IsNull(PreySense.Frontend.ViewModels.MainViewModel.ImagePath(int.MaxValue - 1), "A process that doesn't exist has no path.");
    }
    [TestMethod]
    public void PcieSaving_OnlyInBatteryMaxWithTheScreenOnIntel()
    {
        Assert.IsTrue(PreySense.Frontend.ViewModels.MainViewModel.WantsPcieSaving(PreySense.Mode.ProfileManager.BatteryMax, screenOnRtx: false));
        Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.WantsPcieSaving(PreySense.Mode.ProfileManager.BatteryMax, screenOnRtx: true),
            "The RTX's link sleeping between frames stutters the screen.");
        foreach (byte mode in new byte[] { 0x00, 0x04, 0x05, 0x06 })
            Assert.IsFalse(PreySense.Frontend.ViewModels.MainViewModel.WantsPcieSaving(mode, screenOnRtx: false));
    }

    [TestMethod]
    public void PcieSaving_SavedValuesSurviveSaveAndClone()
    {
        var tuning = new PreySense.Core.Configuration.TuningConfig
        {
            BatteryMaxPcieOriginal = new(0, 1), BatteryMaxTurnedBluetoothOff = true, BatteryMaxTurnedTransparencyOff = true
        };
        Assert.AreEqual(new PreySense.Core.Configuration.PcieSavingConfig(0, 1), tuning.Clone().BatteryMaxPcieOriginal);
        Assert.IsTrue(tuning.Clone().BatteryMaxTurnedBluetoothOff && tuning.Clone().BatteryMaxTurnedTransparencyOff,
            "What Battery Max turned off is remembered across saves, so it is turned back on even after a crash.");
        string json = System.Text.Json.JsonSerializer.Serialize(tuning);
        var back = System.Text.Json.JsonSerializer.Deserialize<PreySense.Core.Configuration.TuningConfig>(json)!;
        Assert.AreEqual(new PreySense.Core.Configuration.PcieSavingConfig(0, 1), back.BatteryMaxPcieOriginal);
    }

    [TestMethod, TestCategory("Hardware")]
    public void PcieSaving_ReadsThePlan()
    {
        var values = PreySense.Mode.PcieLinkPowerSaving.Read();
        if (values is null) Assert.Inconclusive("The active plan has no PCIe link power setting.");
        Console.WriteLine($"PCIe link power saving: {values.Value.Ac} plugged in, {values.Value.Dc} on battery");
        Assert.IsTrue(values.Value.Ac is >= 0 and <= 2 && values.Value.Dc is >= 0 and <= 2);
    }
}
