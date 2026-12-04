using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PreySense.Core.Configuration;
using PreySense.Frontend.Services;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Fork: one GPU at a time. Running an app on one GPU while the other drives the screen means copying every
/// frame across, which feels slower. So when the GPU tile changes:
/// <list type="bullet">
/// <item>NVIDIA's preferred GPU follows the screen: NVIDIA while the RTX drives it (Advanced Optimus, dGPU Only),
/// otherwise the mode's own Preferred GPU setting;</item>
/// <item>Power saving choices PreySense made are taken back while the RTX drives the screen, and put back after;</item>
/// <item>apps still running on the other GPU are listed, and PreySense offers to restart them so they move.</item>
/// </list>
/// </summary>
public partial class MainViewModel
{
    /// <summary>True when the GPU tile puts the screen on the RTX (Advanced Optimus or BIOS dGPU Only).</summary>
    private bool ScreenOnRtxSelected()
    {
        try
        {
            if (IsBiosDiscreteGpuActive) return true;
            // Fork: the screen itself first. The saved GPU mode goes stale when the mode is switched with NVIDIA's
            // own tools (or by Auto); PreySense then kept apps on Intel while the RTX drove the screen, and every
            // frame those apps drew had to be copied across (laggy scrolling in NVIDIA GPU only mode).
            return ScreenOnRtx(PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA"),
                ConfigurationService.Instance.GetCurrent().Session.GpuModePreference);
        }
        catch { return false; }
    }

    /// <summary>Where the screen is: what Windows reports when it can tell, else the GPU mode PreySense last set.</summary>
    internal static bool ScreenOnRtx(bool? desktopOnNvidia, int gpuModePreference) =>
        desktopOnNvidia ?? gpuModePreference == 2;

    /// <summary>Which GPU drove the screen at the last display change (null before the first look).</summary>
    private bool? _lastScreenOnRtx;

    /// <summary>
    /// Fork: called on every display change. When the screen has moved to the other GPU without PreySense switching
    /// it (NVIDIA's widget or app, Auto), does what a switch made in PreySense does: re-applies what follows the
    /// screen and offers to restart the apps left drawing on the other GPU.
    /// </summary>
    private void NoticeScreenGpuChange()
    {
        bool? now = PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA");
        if (now is null) return;
        bool? before = _lastScreenOnRtx;
        _lastScreenOnRtx = now;
        if (!ScreenMovedWithoutPreySense(before, now.Value, Volatile.Read(ref _gpuSwitchInProgress) != 0)) return;
        AppLogger.Error($"[GPU follow] The screen moved to {(now.Value ? "the RTX" : "Intel")} outside PreySense; following it.");
        OnGpuModeSwitched();
    }

    internal static bool ScreenMovedWithoutPreySense(bool? before, bool now, bool preySenseSwitching) =>
        before is bool was && was != now && !preySenseSwitching;

    /// <summary>
    /// Set while a switch that puts the screen on the RTX is under way, so everything that follows the screen is
    /// already handed back to the RTX when it takes over (instead of a few seconds after).
    /// </summary>
    private volatile bool _screenMovingToRtx;

    /// <summary>Screen on the RTX right now (never in tests that run without a dispatcher or with a config seam).</summary>
    private bool ScreenOnRtxNow() => TuningConfigurationReader is null && _dispatcher is not null
        && (_screenMovingToRtx || ScreenOnRtxSelected());

    /// <summary>Re-applies everything that follows which GPU drives the screen.</summary>
    private void ApplyScreenFollowingSettings(byte mode)
    {
        // The GPU clock cap and PCIe link saving are for an idle RTX: off while it drives the screen.
        ApplyPcieLinkPowerSavingForMode(mode);
        ApplyGpuClockLockForMode(mode);
        ApplyPreferredGpuForMode(mode);
        ApplyRtxGuardForMode(mode);
    }

    /// <summary>
    /// How long the display is left alone after a GPU switch before NVIDIA's driver is touched again (clock cap,
    /// preferred GPU, PCIe link saving, NVIDIA's services). Doing that while the driver was still moving the screen
    /// over was followed by full system lockups.
    /// </summary>
    internal static readonly TimeSpan GpuSwitchSettleTime = TimeSpan.FromSeconds(6);

    /// <summary>When the last GPU switch ended (Environment.TickCount64), or 0.</summary>
    private long _gpuSwitchEndedAt;

    private void MarkGpuSwitchEnded() => Interlocked.Exchange(ref _gpuSwitchEndedAt, Environment.TickCount64);

    /// <summary>True while a GPU switch is queued or runs, or has ended less than <see cref="GpuSwitchSettleTime"/> ago.</summary>
    private bool GpuSwitchUnsettled()
    {
        if (Volatile.Read(ref _gpuSwitchInProgress) != 0 || _gpuSwitchQueued) return true;
        long ended = Interlocked.Read(ref _gpuSwitchEndedAt);
        return ended != 0 && Environment.TickCount64 - ended < (long)GpuSwitchSettleTime.TotalMilliseconds;
    }

    /// <summary>Waits (at most a minute) until no GPU switch is running and the display has had time to settle.</summary>
    private async Task WaitForGpuSwitchToSettleAsync()
    {
        await Task.Delay(250); // the switch marks its end after this is called
        for (int waited = 0; GpuSwitchUnsettled() && waited < 240 && !_disposed; waited++)
            await Task.Delay(250);
    }

    /// <summary>Blocking version for background threads (mode extras).</summary>
    private void WaitForGpuSwitchToSettle()
    {
        for (int waited = 0; GpuSwitchUnsettled() && waited < 240 && !_disposed; waited++)
            Thread.Sleep(250);
    }

    /// <summary>The preferred GPU to use now: NVIDIA while the RTX drives the screen, else the mode's own setting.</summary>
    internal int? EffectivePreferredGpu(TuningConfig tuning, byte mode)
    {
        if (ScreenOnRtxNow())
            return (int)NvidiaPreferredGpu.Nvidia;
        if (BatteryMaxOnIntel(mode)) return (int)NvidiaPreferredGpu.Integrated;
        return ProfileForMode(tuning, mode).PreferredGpu;
    }

    private int _gpuFollowGeneration;

    /// <summary>Called after a GPU tile switch: re-applies what follows the GPU, then offers to move stragglers.</summary>
    private void OnGpuModeSwitched()
    {
        byte mode = ActivePowerMode;
        int generation = Interlocked.Increment(ref _gpuFollowGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                // Called while the switch still holds the display: nothing touches NVIDIA's driver until it's done.
                await WaitForGpuSwitchToSettleAsync();
                if (_disposed) return;
                ApplyScreenFollowingSettings(mode);
                // Fork: the panel can keep content-based dimming (darker corners) from the other GPU.
                if (TuningConfigurationReader is null && _dispatcher is not null) // not in tests
                    PreySense.Helpers.ContentBrightness.ReapplySoon("GPU switch");
                await Task.Delay(TimeSpan.FromSeconds(2)); // let apps redraw
                if (generation != Volatile.Read(ref _gpuFollowGeneration) || _disposed) return;
                bool toRtx = ScreenOnRtxSelected();
                int preference = ConfigurationService.Instance.GetCurrent().Session.GpuModePreference;
                if (!toRtx && preference == 1)
                {
                    // Auto: offer only when it has put the screen on the RTX; on Intel the RTX guard moves apps.
                    if (PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA") != true) return;
                    toRtx = true;
                }
                // Fork: with the RTX driving the screen there is never a reason to leave an app on Intel (each of its
                // frames is copied across), so apps move to the RTX without asking.
                await MoveAppsUntilCleanAsync(toRtx, AskBeforeMovingApps(toRtx, AutoMoveAppsOffRtxFor(mode)), generation, afterSwitch: true);
            }
            catch (Exception ex) { AppLogger.Error("[GPU follow] " + ex.Message); }
        });
    }

    /// <summary>
    /// Fork: when PreySense starts with the RTX already driving the screen, apps that started on Intel (Explorer often
    /// does, early in sign-in) are moved onto it once sign-in has settled.
    /// </summary>
    /// <summary>
    /// Fork: how long after PreySense starts the sweep runs: sign-in has mostly settled by then (PreySense itself
    /// starts with sign-in), and an app on Intel isn't left lagging for long.
    /// </summary>
    internal static readonly TimeSpan StartupSweepDelay = TimeSpan.FromSeconds(15);

    private void MoveAppsOntoRtxAfterStart()
    {
        if (_lastScreenOnRtx != true || TuningConfigurationReader is not null || _dispatcher is null) return;
        int generation = Volatile.Read(ref _gpuFollowGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(StartupSweepDelay);
                if (_disposed || generation != Volatile.Read(ref _gpuFollowGeneration)) return; // a switch took over
                await WaitForGpuSwitchToSettleAsync();
                if (_disposed || _lastScreenOnRtx != true) return;
                await MoveAppsUntilCleanAsync(toRtx: true, ask: false, generation);
            }
            catch (Exception ex) { AppLogger.Error("[GPU follow] " + ex.Message); }
        });
    }

    /// <summary>How a mode moves apps between the GPUs: <see cref="AppMoveAsk"/>, <see cref="AppMoveAuto"/> or <see cref="AppMoveNever"/>.</summary>
    internal const int AppMoveAsk = 0, AppMoveAuto = 1, AppMoveNever = 2;

    internal int AppMoveForModeIndex(int modeIndex) => AppMoveFrom(SavedTuningMode(modeIndex).AutoMoveAppsOffRtx);

    private static int AppMoveFrom(bool? setting) => setting switch { true => AppMoveAuto, false => AppMoveNever, _ => AppMoveAsk };

    internal void SetAppMoveForModeIndex(int modeIndex, int choice)
    {
        byte mode = ModeIndexToByte(modeIndex);
        bool? value = choice switch { AppMoveAuto => true, AppMoveNever => false, _ => null };
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).AutoMoveAppsOffRtx = value);
    }

    /// <summary>Fork: true when the mode is set to never move apps between the GPUs (no prompt, no restarts).</summary>
    private bool NeverMoveAppsFor(byte mode)
    {
        try { return ProfileForMode((TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning, mode).AutoMoveAppsOffRtx == false; }
        catch { return false; }
    }

    /// <summary>Fork: true when the mode restarts the apps still on the RTX without asking when it's switched to.</summary>
    private bool AutoMoveAppsOffRtxFor(byte mode)
    {
        try { return ProfileForMode((TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning, mode).AutoMoveAppsOffRtx == true; }
        catch { return false; }
    }

    /// <summary>Called once a mode switch is confirmed: a mode set to move apps automatically does so a few seconds later.</summary>
    private void MoveAppsOffRtxIfModeWantsIt(byte mode)
    {
        if (AutoMoveAppsOffRtxFor(mode)) OfferToMoveOffRtxSoon();
    }

    /// <summary>
    /// Called when a mode starts keeping apps on Intel (RTX guard or Integrated graphics preferred, screen on Intel):
    /// a few seconds later, apps still holding the RTX are listed and PreySense offers to restart them on Intel.
    /// </summary>
    private void OfferToMoveOffRtxSoon()
    {
        if (TuningConfigurationReader is not null || _dispatcher is null) return; // tests
        int generation = Interlocked.Increment(ref _gpuFollowGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3)); // let the mode switch finish first
                if (generation != Volatile.Read(ref _gpuFollowGeneration) || _disposed) return;
                if (ScreenOnRtxNow() || PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA") != false) return;
                await MoveAppsUntilCleanAsync(toRtx: false, ask: !AutoMoveAppsOffRtxFor(ActivePowerMode), generation);
            }
            catch (Exception ex) { AppLogger.Error("[GPU follow] " + ex.Message); }
        });
    }

    /// <param name="ask">False for a mode set to move apps off the RTX automatically: they are restarted without a
    /// prompt (each is closed as with its own close button, so an app with unsaved work can still keep itself open).</param>
    /// <summary>Fork: how often the apps are checked again while some are still on the wrong GPU.</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Fork: checking goes on at least this long, also when the first look is clean: Chromium-based apps (Claude,
    /// browsers) follow the screen to the other GPU by themselves some seconds after a switch, or don't.
    /// </summary>
    internal static readonly TimeSpan SweepMinWatch = TimeSpan.FromSeconds(30);
    /// <summary>Fork: checking stops after this long whatever is left, so a stuck case can't keep it running.</summary>
    internal static readonly TimeSpan SweepTimeLimit = TimeSpan.FromMinutes(3);
    /// <summary>Fork: an app that goes straight back to the wrong GPU is restarted at most this often per switch.</summary>
    internal const int MaxRestartsPerSweep = 2;

    /// <summary>Fork: one round of checks after a switch: the restarts done, and what the user agreed to.</summary>
    private sealed class AppSweep
    {
        public readonly Dictionary<string, int> Restarts = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>"Ask first": the apps the user agreed to move (later checks restart only these, without asking).</summary>
        public HashSet<string>? Approved;
        public bool Declined;
        public string? LastSkipped;
        public int Check;
        /// <summary>Fork: the last check found Windows' compositor (dwm) still on the GPU the screen left.</summary>
        public bool DwmLeftBehind;
        public bool DwmRestarted;
        /// <summary>Fork: apps whose graphics process was ended this round (tried once per app, before a restart).</summary>
        public readonly HashSet<string> GpuProcessReset = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Fork: Chromium's graphics process (browsers, Claude, Discord, Steam's web helper, WebView2).</summary>
    internal static bool IsChromiumGpuProcess(string? commandLine) =>
        commandLine is not null && commandLine.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fork: the Chromium graphics processes among the given processes.</summary>
    private static List<int> ChromiumGpuProcesses(IEnumerable<int> pids)
    {
        var result = new List<int>();
        var ids = pids.Distinct().ToList();
        if (ids.Count == 0) return result;
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE " + string.Join(" OR ", ids.Select(id => "ProcessId=" + id)));
            using var rows = searcher.Get();
            foreach (System.Management.ManagementBaseObject row in rows)
                using (row)
                    if (IsChromiumGpuProcess(row["CommandLine"] as string))
                        result.Add(Convert.ToInt32(row["ProcessId"]));
        }
        catch (Exception ex) { AppLogger.Error("[GPU follow] Could not read command lines: " + ex.Message); }
        return result;
    }

    /// <summary>
    /// Fork: whether an app found on the wrong GPU gets its graphics process ended instead of a restart: a Chromium-based
    /// app (it has one), not yet tried this round of checks.
    /// </summary>
    internal static bool ShouldResetGpuProcess(bool hasGpuProcess, bool triedThisSweep) => hasGpuProcess && !triedThisSweep;

    /// <summary>
    /// Fork: after a GPU switch, dwm is restarted once when it is still on the GPU the screen left: until then it
    /// can keep drawing there, and the whole desktop lags (every frame copied across), apps already moved included.
    /// </summary>
    internal static bool ShouldRestartDwmAfterSwitch(bool afterSwitch, bool dwmLeftBehind, bool alreadyRestarted) =>
        afterSwitch && dwmLeftBehind && !alreadyRestarted;

    /// <summary>Fork: done when a check found nothing left to restart and the first moments after a switch are over.</summary>
    internal static bool SweepDone(int restarted, TimeSpan elapsed) => restarted == 0 && elapsed >= SweepMinWatch;

    /// <summary>
    /// Fork: checks for apps on the wrong GPU and restarts them, again every <see cref="SweepInterval"/> until a check
    /// finds nothing left to restart (each app at most <see cref="MaxRestartsPerSweep"/> times; what can't be moved
    /// doesn't count), and then stops. Stops early on another switch or when the screen moves to the other GPU.
    /// </summary>
    private async Task MoveAppsUntilCleanAsync(bool toRtx, bool ask, int generation, bool afterSwitch = false)
    {
        var sweep = new AppSweep();
        var started = Stopwatch.StartNew();
        string tag = toRtx ? "[GPU follow] " : "[Move off RTX] ";
        while (true)
        {
            int restarted = await OfferToMoveStragglersAsync(toRtx, ask, sweep);
            if (sweep.Declined) return;
            if (ShouldRestartDwmAfterSwitch(afterSwitch, sweep.DwmLeftBehind, sweep.DwmRestarted)
                && generation == Volatile.Read(ref _gpuFollowGeneration) && !_disposed
                && ScreenOnRtxNow() == toRtx && !GpuSwitchUnsettled())
            {
                sweep.DwmRestarted = true;
                AppLogger.Error(tag + $"dwm is still on {(toRtx ? "Intel" : "the RTX")}; restarting the desktop compositor (the screen blinks once).");
                await Task.Run(RestartDwm);
            }
            if (SweepDone(restarted, started.Elapsed))
            {
                if (sweep.Restarts.Count > 0 || sweep.GpuProcessReset.Count > 0)
                    AppLogger.Error(tag + $"Done after {sweep.Check + 1} checks: "
                        + string.Join(", ", sweep.Restarts.Select(r => $"{ShortAppName(r.Key)} x{r.Value}")
                            .Concat(sweep.GpuProcessReset.Select(e => $"{ShortAppName(e)} (graphics only)"))));
                // Fork: off the RTX, the last thing holding it is often Windows' own compositor (dwm), with memory
                // from when the RTX had the screen. Restarting dwm lets go of it without restarting the RTX's driver
                // (which would break GPU mode switching and the brightness keys until Windows restarts).
                if (!toRtx && !ask && generation == Volatile.Read(ref _gpuFollowGeneration) && !_disposed)
                    await LetGoOfRtxAsync();
                return;
            }
            if (started.Elapsed + SweepInterval > SweepTimeLimit)
            {
                AppLogger.Error(tag + "Stopped checking after 3 minutes; some apps are still on the wrong GPU.");
                return;
            }
            sweep.Check++;
            await Task.Delay(SweepInterval);
            if (generation != Volatile.Read(ref _gpuFollowGeneration) || _disposed) return;
            if (ScreenOnRtxNow() != toRtx) return; // the screen moved again meanwhile
        }
    }

    /// <summary>Fork: how long the RTX gets to fall asleep once nothing should be holding it.</summary>
    internal static readonly TimeSpan RtxSleepWait = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Fork: once the apps are off the RTX, checks that it falls asleep. If it stays awake and Windows' compositor
    /// still holds it, dwm is restarted once (the screen blinks; Windows starts it again by itself), and the result is
    /// logged with whatever still holds the RTX.
    /// </summary>
    private async Task LetGoOfRtxAsync()
    {
        try
        {
            if (await RtxAsleepWithinAsync(RtxSleepWait)) { AppLogger.Error("[Move off RTX] The RTX is asleep."); return; }
            var holders = RtxHolderNames();
            if (!ShouldRestartDwm(holders) || ScreenOnRtxNow() || GpuSwitchUnsettled())
            {
                AppLogger.Error("[Move off RTX] The RTX is still awake; held by: " + string.Join(", ", holders));
                return;
            }
            AppLogger.Error("[Move off RTX] Only Windows holds the RTX (" + string.Join(", ", holders) + "); restarting the desktop compositor.");
            await Task.Run(RestartDwm);
            AppLogger.Error(await RtxAsleepWithinAsync(RtxSleepWait)
                ? "[Move off RTX] The RTX is asleep."
                : "[Move off RTX] The RTX is still awake; held by: " + string.Join(", ", RtxHolderNames()));
        }
        catch (Exception ex) { AppLogger.Error("[Move off RTX] " + ex.Message); }
    }

    /// <summary>
    /// Fork: dwm is restarted only when it holds the RTX and every other holder is part of Windows too: an app still
    /// on the RTX would keep it awake anyway.
    /// </summary>
    internal static bool ShouldRestartDwm(IReadOnlyCollection<string> holders) =>
        holders.Contains("dwm", StringComparer.OrdinalIgnoreCase)
        && holders.All(h => ProtectedWindowsProgramName(h) || h.StartsWith("process ", StringComparison.Ordinal));

    private async Task<bool> RtxAsleepWithinAsync(TimeSpan wait)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < wait)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            int? state = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE");
            if (state is int d && d != 1) return true; // D3: asleep
        }
        return false;
    }

    /// <summary>Names of the processes with work or memory on the RTX now ("process 123" when unreadable).</summary>
    private static List<string> RtxHolderNames()
    {
        var nvidia = RtxGuard.NvidiaAdapterLuids();
        var pids = nvidia.Count == 0 ? null : RtxGuard.ProcessesOnAdapters(nvidia);
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int pid in pids ?? new HashSet<int>())
        {
            try { using var p = Process.GetProcessById(pid); names.Add(p.ProcessName); }
            catch { names.Add("process " + pid); }
        }
        return names.ToList();
    }

    /// <summary>Fork: restarts Windows' desktop compositor in this session; Windows starts it again by itself.</summary>
    private static void RestartDwm()
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcessesByName("dwm"))
            using (process)
                try { if (process.SessionId == sessionId) process.Kill(); } catch (Exception ex) { AppLogger.Error("[Move off RTX] dwm: " + ex.Message); }
        for (int waited = 0; waited < 40; waited++)
        {
            Thread.Sleep(250);
            bool back = Process.GetProcessesByName("dwm").Any(p => { using (p) try { return p.SessionId == sessionId; } catch { return false; } });
            if (back) return;
        }
        AppLogger.Error("[Move off RTX] dwm hasn't come back after 10 s.");
    }

    /// <returns>How many apps (Explorer included) were restarted; 0 when nothing was left to restart.</returns>
    private async Task<int> OfferToMoveStragglersAsync(bool toRtx, bool ask = true, AppSweep? sweep = null)
    {
        bool later = sweep is { Check: > 0 };
        // "Don't move apps" is about moving them off the RTX; apps always follow the screen onto it.
        if (!toRtx && NeverMoveAppsFor(ActivePowerMode))
        {
            AppLogger.Log($"[GPU follow] {GetModeTitle(ActivePowerMode)} is set not to move apps between the GPUs.");
            return 0;
        }
        var nvidia = RtxGuard.NvidiaAdapterLuids();
        if (nvidia.Count == 0) return 0;
        var pairs = RtxGuard.ProcessesByAdapter();
        if (pairs is null) return 0;

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var stragglers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // exe path → name
        var stragglerPids = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var byHand = new SortedSet<string>(StringComparer.OrdinalIgnoreCase); // can't be restarted from here
        bool restartExplorer = false;
        // Fork: moving onto the RTX, an app counts as left on Intel when it draws mostly there, also if it has a little
        // on the RTX too (Explorer, Steam): "nothing on the RTX at all" missed those.
        IEnumerable<int> candidates = toRtx && RtxGuard.GraphicsMemoryByAdapter() is { } memory
            ? DrawingMostlyOnIntel(memory, nvidia)
            : StragglerPids(pairs, nvidia, toRtx, toRtx ? null : RtxGuard.ProcessesOnAdapters(nvidia));
        var stragglerNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // entry → process name
        // Fork: every app found on the wrong GPU and left there, with why, logged once at the end.
        var skipped = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sweep is not null) sweep.DwmLeftBehind = false;
        foreach (int pid in candidates)
        {
            string? path = null;
            string? entry = null;
            string processName = "";
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId) continue;
                if (process.SessionId == 0) { skipped.Add(process.ProcessName + " (Windows service)"); continue; }
                processName = process.ProcessName;
                if (sweep is not null && processName.Equals("dwm", StringComparison.OrdinalIgnoreCase)) sweep.DwmLeftBehind = true;
                path = process.MainModule?.FileName;
                if (path is not null) entry = AppEntryFor(process, path, windowsDir);
            }
            catch { }
            // Fork: Explorer (taskbar, desktop, folders) on the wrong GPU is restarted the way Task Manager does it:
            // onto the RTX always, off it when the mode moves apps automatically (it started while the RTX had the
            // screen and keeps it awake after a switch to Optimus).
            if (IsShellExplorer(path, windowsDir))
            {
                if (toRtx || !ask) restartExplorer = true;
                else skipped.Add("explorer (restarted automatically only in modes that move apps automatically)");
                continue;
            }
            // Fork: Store apps and Windows' own apps (Settings, …) come as app IDs and restart from the Start menu.
            if (IsMovableApp(entry, windowsDir))
            {
                stragglers[entry!] = RtxGuard.IsPackagedAppId(entry) && processName.Length > 0
                    ? processName : Path.GetFileNameWithoutExtension(entry!);
                if (!stragglerPids.TryGetValue(entry!, out var list)) stragglerPids[entry!] = list = new List<int>();
                list.Add(pid);
                stragglerNames[entry!] = processName;
            }
            else if (ByHandName(path, processName, toRtx) is { } name)
            {
                byHand.Add(name);
                skipped.Add(name + " (can't be restarted from here)");
            }
            else
                skipped.Add((processName.Length > 0 ? processName : "process " + pid) + (path is null ? " (no access)" : " (part of Windows)"));
        }
        // Fork: Chromium-based apps (browsers, Claude, Discord, Steam, WebView2) draw in a graphics process of their own
        // and start it again by themselves when it ends, on the GPU Windows gives them. Ending only that process moves
        // the app in a second without closing anything (a new window, a tab being typed into, a call are all kept),
        // so it's done without asking, also for helpers with no window. Tried once per app per round of checks: one
        // that is still on the wrong GPU at the next check is restarted (or offered) as before.
        int gpuResets = 0;
        if (sweep is not null)
        {
            var resetPids = new List<int>();
            var resetEntries = new List<string>();
            foreach (string entry in stragglers.Keys.ToList())
            {
                // Also not within a few minutes of the last time: Chromium gives up on the GPU (software drawing until
                // the app restarts) when its graphics process ends several times in a short while.
                bool tried = sweep.GpuProcessReset.Contains(entry) || RestartedRecently(entry + GpuResetKeySuffix, DateTime.UtcNow);
                var gpuPids = tried ? new List<int>()
                    : ChromiumGpuProcesses(AppProcessIds(entry, stragglerNames[entry], stragglerPids[entry]));
                if (!ShouldResetGpuProcess(gpuPids.Count > 0, tried)) continue;
                sweep.GpuProcessReset.Add(entry);
                NoteRestarted(entry + GpuResetKeySuffix);
                resetEntries.Add(entry);
                resetPids.AddRange(gpuPids);
            }
            if (resetEntries.Count > 0)
            {
                // Off the RTX, Power saving first, so the new graphics process starts on Intel.
                if (!toRtx) await Task.Run(() => SetPowerSavingBeforeRestart(resetEntries));
                AppLogger.Error((toRtx ? "[GPU follow] " : "[Move off RTX] ") + (later ? $"Check {sweep.Check + 1}: " : "")
                    + "Restarting only the graphics process (no window closes): "
                    + string.Join(", ", resetEntries.Select(e => stragglers[e]).Distinct(StringComparer.OrdinalIgnoreCase)));
                foreach (int pid in resetPids.Distinct())
                    try { using var gpuProcess = Process.GetProcessById(pid); gpuProcess.Kill(); }
                    catch (Exception ex) { AppLogger.Error($"[GPU follow] Graphics process {pid}: {ex.Message}"); }
                foreach (string entry in resetEntries) stragglers.Remove(entry);
                gpuResets = resetEntries.Count;
            }
        }
        // Fork: only apps with a window of their own are restarted. A helper with no window (a browser's web view,
        // a background host) is started again by its app, and restarting it on its own would open a bare copy.
        foreach (string entry in stragglers.Keys.ToList())
            if (!HasVisibleWindow(AppProcessIds(entry, stragglerNames[entry], stragglerPids[entry])))
            {
                skipped.Add(stragglers[entry] + " (no window of its own)");
                stragglers.Remove(entry);
            }
        // Fork: an app restarted automatically isn't restarted again within a few minutes. (Brave and Settings were
        // restarted twice, 25 s apart, when a second switch or sweep followed the first.)
        // Within one round of checks, each app is restarted at most MaxRestartsPerSweep times instead: one that goes
        // straight back won't stay off by restarting it again. "Ask first": later checks restart only what was agreed.
        if (sweep?.Approved is { } approved)
            foreach (string entry in stragglers.Keys.Where(e => !approved.Contains(e)).ToList())
                stragglers.Remove(entry);
        if (!ask || sweep?.Approved is not null)
        {
            DateTime now = DateTime.UtcNow;
            foreach (string entry in stragglers.Keys.ToList())
            {
                int times = sweep?.Restarts.GetValueOrDefault(entry) ?? 0;
                if (times >= MaxRestartsPerSweep)
                {
                    skipped.Add(stragglers[entry] + $" (won't stay off: restarted {times} times)");
                    stragglers.Remove(entry);
                }
                else if (times == 0 && RestartedRecently(entry, now))
                {
                    skipped.Add(stragglers[entry] + " (restarted a moment ago)");
                    stragglers.Remove(entry);
                }
            }
            if (restartExplorer)
            {
                int times = sweep?.Restarts.GetValueOrDefault(ExplorerRestartKey) ?? 0;
                if (times >= MaxRestartsPerSweep || (times == 0 && RestartedRecently(ExplorerRestartKey, now)))
                {
                    skipped.Add(times > 0 ? $"explorer (won't stay off: restarted {times} times)" : "explorer (restarted a moment ago)");
                    restartExplorer = false;
                }
            }
        }
        // Fork: restarting Explorer ends a file copy or move it is running, so it waits for the next switch.
        if (restartExplorer && IsExplorerCopyingFiles())
        {
            AppLogger.Error("[GPU follow] Windows Explorer is copying files; it isn't restarted now.");
            restartExplorer = false;
        }
        // Logged when it changes, not at every check.
        string skippedText = string.Join(", ", skipped);
        if (skipped.Count > 0 && skippedText != sweep?.LastSkipped)
            AppLogger.Error((toRtx ? "[GPU follow] " : "[Move off RTX] ") + (later ? $"Check {sweep!.Check + 1}: " : "")
                + "left on " + (toRtx ? "Intel" : "the RTX") + ": " + skippedText);
        if (sweep is not null) sweep.LastSkipped = skippedText;
        string gpuName = LocalizationService.Translate(toRtx ? "the RTX" : "the integrated GPU");
        if (restartExplorer)
        {
            AppLogger.Error(toRtx ? "[GPU follow] Restarting Windows Explorer on the RTX." : "[Move off RTX] Restarting Windows Explorer on the integrated GPU.");
            NoteRestarted(ExplorerRestartKey);
            if (sweep is not null) sweep.Restarts[ExplorerRestartKey] = sweep.Restarts.GetValueOrDefault(ExplorerRestartKey) + 1;
            await Task.Run(RestartExplorer);
            _ = Task.Run(RestoreNvidiaTrayIconAfterExplorer);
        }
        string byHandText = byHand.Count == 0 ? "" :
            LocalizationService.Format("Close and reopen these to move them: {0}.", string.Join(", ", byHand));
        int explorerRestarted = (restartExplorer ? 1 : 0) + gpuResets;
        if (stragglers.Count == 0)
        {
            if (byHandText.Length > 0 && !later) SetDiagnosticFromAnyThread(byHandText);
            else if (restartExplorer) SetDiagnosticFromAnyThread(LocalizationService.Format("Apps restarted on {0}.", gpuName));
            return explorerRestarted;
        }

        string otherName = LocalizationService.Translate(toRtx ? "the integrated GPU" : "the RTX");
        string message = LocalizationService.Format(
            "These apps are still running on {0}: {1}. Restart them so they move to {2}? They will close and open again, so save your work first.",
            otherName, string.Join(", ", stragglers.Values.Distinct(StringComparer.OrdinalIgnoreCase)), gpuName);
        if (byHandText.Length > 0) message += "\n\n" + byHandText;
        if (ask && sweep?.Approved is null)
        {
            if (!await AskOnUiAsync(message, "Restart apps"))
            {
                if (sweep is not null) sweep.Declined = true;
                return explorerRestarted;
            }
            if (sweep is not null) sweep.Approved = new HashSet<string>(stragglers.Keys, StringComparer.OrdinalIgnoreCase);
        }
        else
            AppLogger.Error((toRtx ? "[GPU follow] Restarting automatically on the RTX: " : "[Move off RTX] Restarting automatically on the integrated GPU: ")
                + (later ? $"(check {sweep!.Check + 1}) " : "")
                + string.Join(", ", stragglers.Values.Distinct(StringComparer.OrdinalIgnoreCase)));

        // Moving off the RTX while apps are kept on Intel: set them to Power saving first, so they start on Intel.
        // Moving automatically, always: otherwise an app could pick the RTX again as it restarts.
        if (!toRtx && (_movedAppsApplied == true || !ask))
            await Task.Run(() => SetPowerSavingBeforeRestart(stragglers.Keys.ToList()));
        var notRestarted = new List<string>();
        foreach (var (path, name) in stragglers)
        {
            NoteRestarted(path);
            if (sweep is not null) sweep.Restarts[path] = sweep.Restarts.GetValueOrDefault(path) + 1;
            if (!await Task.Run(() => RestartApp(path))) notRestarted.Add(name);
        }
        string result = notRestarted.Count == 0
            ? LocalizationService.Format("Apps restarted on {0}.", gpuName)
            : LocalizationService.Format("Close these from their tray icon to move them: {0}.", string.Join(", ", notRestarted));
        SetDiagnosticFromAnyThread(byHandText.Length > 0 ? result + " " + byHandText : result);
        // An app that wouldn't close isn't counted: checking again would only ask it to close again.
        return stragglers.Count - notRestarted.Count + explorerRestarted;
    }

    /// <summary>
    /// Processes on the wrong GPU. Moving to the RTX: those only on Intel. Moving off it: every process with work
    /// or video memory on the RTX (<paramref name="onRtx"/>, the RTX guard's own test), also when it's on Intel
    /// too: with Intel driving the screen, an app drawing on the RTX always has its frames copied to Intel as well.
    /// </summary>
    internal static IEnumerable<int> StragglerPids(IEnumerable<(int Pid, string Luid)> pairs, ISet<string> nvidia,
        bool toRtx, ISet<int>? onRtx)
    {
        if (!toRtx) return onRtx ?? (IEnumerable<int>)Array.Empty<int>();
        var list = pairs.ToList();
        var onTarget = new HashSet<int>(list.Where(p => nvidia.Contains(p.Luid)).Select(p => p.Pid));
        return list.Where(p => !onTarget.Contains(p.Pid)).Select(p => p.Pid).Distinct();
    }

    /// <summary>
    /// The name to show for a program on the wrong GPU that PreySense can't restart (Store apps, Windows Explorer),
    /// or null when it shouldn't be mentioned (the compositor and the rest of Windows, NVIDIA's own programs).
    /// </summary>
    internal static string? ByHandName(string? path, string processName, bool toRtx)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrEmpty(processName) ? Path.GetFileNameWithoutExtension(path) : processName;
        // Explorer drawing the taskbar and folders on Intel while the RTX drives the screen copies every frame across.
        if (toRtx && string.Equals(Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Translate("Windows Explorer (Task Manager → Restart)");
        return null;
    }

    private void SetPowerSavingBeforeRestart(List<string> paths)
    {
        var moved = new List<string>();
        foreach (string path in paths)
        {
            if (RtxGuard.SetPowerSaving(path)) moved.Add(path);
            else TryOverrideCaughtApp(path); // a choice of its own: switched only if it was High performance
        }
        if (moved.Count == 0) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardMovedApps ??= new();
            foreach (string path in moved)
                if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
        });
    }

    /// <summary>Graphics memory (bytes) an app must have on Intel before it counts as drawing there.</summary>
    internal const ulong IntelDrawingMinBytes = 16UL * 1024 * 1024;

    /// <summary>
    /// Fork: processes drawing mostly on Intel: at least <see cref="IntelDrawingMinBytes"/> of graphics memory there,
    /// and more than on the RTX. (A browser keeps a few MB on Intel for video while it draws on the RTX.)
    /// </summary>
    internal static List<int> DrawingMostlyOnIntel(IEnumerable<(int Pid, string Luid, ulong Bytes)> memory, ISet<string> nvidia)
    {
        var byPid = new Dictionary<int, (ulong Intel, ulong Rtx)>();
        foreach (var (pid, luid, bytes) in memory)
        {
            byPid.TryGetValue(pid, out var sum);
            byPid[pid] = nvidia.Contains(luid) ? (sum.Intel, sum.Rtx + bytes) : (sum.Intel + bytes, sum.Rtx);
        }
        return byPid.Where(p => p.Value.Intel >= IntelDrawingMinBytes && p.Value.Intel > p.Value.Rtx)
            .Select(p => p.Key).OrderBy(p => p).ToList();
    }

    /// <summary>
    /// Fork: every running process of an app, not only the ones found drawing: Chromium-based apps (Claude, Steam,
    /// browsers) draw in a GPU process with no window, while their windows belong to the main process.
    /// </summary>
    private static List<int> AppProcessIds(string entry, string processName, List<int> found)
    {
        var ids = new HashSet<int>(found);
        if (string.IsNullOrEmpty(processName)) return ids.ToList();
        bool packaged = RtxGuard.IsPackagedAppId(entry);
        foreach (var process in Process.GetProcessesByName(processName))
            using (process)
                try
                {
                    if (packaged || string.Equals(process.MainModule?.FileName, entry, StringComparison.OrdinalIgnoreCase))
                        ids.Add(process.Id);
                }
                catch { }
        return ids.ToList();
    }

    /// <summary>Fork: moving onto the RTX never asks; moving off it asks unless the mode moves apps automatically.</summary>
    internal static bool AskBeforeMovingApps(bool toRtx, bool autoMoveOffRtx) => !toRtx && !autoMoveOffRtx;

    /// <summary>Fork: an app restarted automatically isn't restarted again for this long.</summary>
    internal static readonly TimeSpan RestartCooldown = TimeSpan.FromMinutes(3);
    private const string ExplorerRestartKey = "explorer";
    private const string GpuResetKeySuffix = "|graphics";
    private static readonly Dictionary<string, DateTime> LastRestarted = new(StringComparer.OrdinalIgnoreCase);

    private static void NoteRestarted(string entry)
    {
        lock (LastRestarted) LastRestarted[entry] = DateTime.UtcNow;
    }

    private static bool RestartedRecently(string entry, DateTime now)
    {
        lock (LastRestarted)
            return LastRestarted.TryGetValue(entry, out DateTime at) && WithinRestartCooldown(at, now);
    }

    internal static bool WithinRestartCooldown(DateTime restartedAt, DateTime now) =>
        now >= restartedAt && now - restartedAt < RestartCooldown;

    /// <summary>
    /// Fork: true while Explorer shows a file operation (copy, move, delete): its progress window, open or minimized.
    /// </summary>
    private static bool IsExplorerCopyingFiles() => FindWindow("OperationStatusWindow", null) != IntPtr.Zero;

    /// <summary>Fork: the Windows shell's Explorer (C:\Windows\explorer.exe).</summary>
    internal static bool IsShellExplorer(string? path, string windowsDir) =>
        path is not null && string.Equals(path, windowsDir + "explorer.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fork: restarts Windows Explorer as Task Manager's Restart does: ends it, and Windows starts the shell again by
    /// itself (started here if it hasn't come back after 5 s). Open folder windows close.
    /// </summary>
    private static void RestartExplorer()
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcessesByName("explorer"))
            using (process)
                try { if (process.SessionId == sessionId) process.Kill(); } catch { }
        for (int waited = 0; waited < 20; waited++)
        {
            Thread.Sleep(250);
            bool back = Process.GetProcessesByName("explorer").Any(p => { using (p) try { return p.SessionId == sessionId; } catch { return false; } });
            if (back) return;
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true }); }
        catch (Exception ex) { AppLogger.Error("[GPU follow] Could not start Windows Explorer: " + ex.Message); }
    }

    /// <summary>
    /// Fork: after Explorer restarts, the taskbar is new and every tray icon must be added again by its program.
    /// NVIDIA's display container doesn't do that (its GPU activity icon was gone), so once the taskbar is back it's
    /// restarted, only when its icon is turned on and the service is running.
    /// </summary>
    private void RestoreNvidiaTrayIconAfterExplorer()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\NVIDIA Corporation\Global\CoprocManager");
            if (key?.GetValue("ShowTrayIcon") is not int shown || shown == 0) return;
            for (int waited = 0; waited < 40 && FindWindow("Shell_TrayWnd", null) == IntPtr.Zero; waited++)
                Thread.Sleep(250);
            Thread.Sleep(TimeSpan.FromSeconds(3)); // let the taskbar finish starting
            if (GpuSwitchUnsettled()) return; // never next to a display switch
            using var service = new System.ServiceProcess.ServiceController(RtxGuard.DisplayContainerService);
            if (service.Status != System.ServiceProcess.ServiceControllerStatus.Running) return;
            service.Stop();
            service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            service.Start();
            service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            AppLogger.Error("[GPU follow] Restarted NVIDIA's display container so its tray icon comes back.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("[GPU follow] NVIDIA tray icon: " + ex.Message);
            try { RtxGuard.StartAndWait(RtxGuard.DisplayContainerService, TimeSpan.FromSeconds(15)); } catch { }
        }
    }

    /// <summary>
    /// Fork: true when one of the processes shows a window: a visible top-level window of its own, or (classic Store
    /// apps such as Settings) a window inside one of Windows' app frames.
    /// </summary>
    private static bool HasVisibleWindow(IReadOnlyCollection<int> processIds)
    {
        var pids = new HashSet<uint>(processIds.Select(p => (uint)p));
        bool found = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pids.Contains(pid)) { found = true; return false; }
            var className = new System.Text.StringBuilder(64);
            if (GetClassName(hwnd, className, className.Capacity) > 0 && className.ToString() == "ApplicationFrameWindow")
                EnumChildWindows(hwnd, (child, _) =>
                {
                    GetWindowThreadProcessId(child, out uint childPid);
                    if (pids.Contains(childPid)) { found = true; return false; }
                    return true;
                }, IntPtr.Zero);
            return !found;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Closes every window of the app, waits for it to exit, then starts it again as the signed-in user. Takes a
    /// program path, or (fork) the app ID of a Store app or one of Windows' own apps.
    /// </summary>
    private static bool RestartApp(string exePath)
    {
        if (RtxGuard.IsPackagedAppId(exePath)) return RestartPackagedApp(exePath);
        string name = Path.GetFileNameWithoutExtension(exePath);
        List<Process> processes = Process.GetProcessesByName(name).Where(p =>
        {
            try { return string.Equals(p.MainModule?.FileName, exePath, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }).ToList();
        if (processes.Count == 0) return RtxGuard.LaunchAsUser(exePath);
        if (!CloseAndWait(processes, endWindowless: false)) return false; // still running (tray)
        Thread.Sleep(500);
        return RtxGuard.LaunchAsUser(exePath);
    }

    /// <summary>
    /// Fork: restarts a Store app or one of Windows' own apps (Settings, …) by its app ID. Classic Windows Store
    /// apps draw inside Windows' frame host and have no window of their own to close; they are built to be ended at
    /// any time (Windows does so to suspended apps), so those are ended. Started again from their Start menu entry.
    /// </summary>
    private static bool RestartPackagedApp(string appId)
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        var processes = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            bool match = false;
            try
            {
                match = process.SessionId == sessionId && process.Id != Environment.ProcessId
                    && string.Equals(RtxGuard.PackagedAppId(process), appId, StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            if (match) processes.Add(process);
            else process.Dispose();
        }
        if (processes.Count > 0 && !CloseAndWait(processes, endWindowless: true)) return false;
        Thread.Sleep(500);
        return RtxGuard.LaunchAsUser("shell:AppsFolder\\" + appId);
    }

    /// <summary>Posts Close to the processes' visible windows (ending those without one if asked) and waits up to 15 s.</summary>
    private static bool CloseAndWait(List<Process> processes, bool endWindowless)
    {
        var pids = new HashSet<uint>(processes.Select(p => (uint)p.Id));
        var withWindow = new HashSet<uint>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pids.Contains(pid) && IsWindowVisible(hwnd))
            {
                withWindow.Add(pid);
                PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
            return true;
        }, IntPtr.Zero);
        if (endWindowless)
            foreach (var p in processes.Where(p => !withWindow.Contains((uint)p.Id)))
                try { p.Kill(); } catch { }
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        foreach (var p in processes)
        {
            try
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !p.WaitForExit((int)left.TotalMilliseconds))
                {
                    foreach (var rest in processes) rest.Dispose();
                    return false;
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return true;
    }

    private Task<bool> AskOnUiAsync(string message, string confirm)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null) return Task.FromResult(false);
        return app.Dispatcher.InvokeAsync(() =>
        {
            bool previousSuppression = App.SuppressAutoHide;
            App.SuppressAutoHide = true;
            try
            {
                var owner = app.MainWindow is { IsVisible: true } main && main.WindowState != WindowState.Minimized ? main : null;
                var dialog = new Views.CustomModalDialog
                {
                    Owner = owner,
                    Topmost = owner is null,
                    WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                    Title = "PreySense Pro — " + LocalizationService.Translate("Move apps"),
                    HeaderSubtitle = " — " + LocalizationService.Translate("Move apps"),
                    Message = message,
                    ConfirmText = LocalizationService.Translate(confirm),
                    CancelText = LocalizationService.Translate("Not now"),
                    ShowCancelButton = true
                };
                return dialog.ShowDialog() == true;
            }
            finally { App.SuppressAutoHide = previousSuppression; }
        }).Task;
    }

    private void SetDiagnosticFromAnyThread(string message)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess()) DiagnosticMessage = message;
        else _dispatcher.BeginInvoke(() => DiagnosticMessage = message);
    }

    private const uint WmClose = 0x0010;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? className, string? windowName);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
