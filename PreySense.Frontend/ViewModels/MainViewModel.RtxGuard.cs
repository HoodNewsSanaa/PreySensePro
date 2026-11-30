using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using PreySense.Core.Configuration;
using PreySense.Gpu;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Fork: per-mode "RTX guard". While a guarded mode is active, NVIDIA's polling services are stopped,
/// and whenever the RTX wakes, the apps found on it are set to "Power saving" in Windows' graphics settings so they
/// don't use it again. Services come back and every check stops when a mode without the guard is selected or
/// PreySense quits. Moved apps stay moved until undone from Settings.
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan RtxGuardInterval = TimeSpan.FromSeconds(2);
    private static readonly object _rtxGuardGate = new();
    private Timer? _rtxGuardTimer;
    private bool _rtxGuardActive;
    private HashSet<string>? _rtxLuids;
    private int _rtxGuardChecking;
    private bool _rtxGuardSawAsleep = true;
    private DateTime _rtxGuardLastLook = DateTime.MinValue;

    /// <summary>
    /// Reading the GPU counters touches the RTX, and NVIDIA's driver only powers it down after about 5 seconds
    /// without any activity. So the guard looks once just after each wake, then at most every 30 seconds while
    /// the RTX stays awake; checking more often would itself keep it awake.
    /// </summary>
    private static readonly TimeSpan RtxGuardLookInterval = TimeSpan.FromSeconds(30);

    /// <summary>Test seams.</summary>
    internal Func<IEnumerable<string>, List<string>>? RtxGuardServiceStopper { get; set; }
    internal Action<IEnumerable<string>>? RtxGuardServiceStarter { get; set; }
    internal Func<bool, bool>? NvidiaAudioSetter { get; set; }

    /// <summary>
    /// The RTX's HDMI/DisplayPort audio controller shares the RTX's power switch, and Windows' audio system touches
    /// it whenever it lists audio outputs or an app (a browser tab, a game launcher) starts sound. In captures it was
    /// awake about twice as often as the GPU itself, waking the whole RTX each time. While guarded and the laptop
    /// screen is on Intel, PreySense turns it off; only sound through a monitor wired to the RTX is lost.
    /// </summary>
    private bool SetNvidiaAudio(bool enable)
    {
        if (NvidiaAudioSetter is not null) return NvidiaAudioSetter(enable);
        if (RtxGuardServiceStopper is not null) return true; // tests without an audio seam
        return PreySense.Helpers.DeviceHelper.SetNvidiaAudioEnabled(enable);
    }

    private void DisableNvidiaAudioForGuard()
    {
        if (TuningStore.GetCurrent().Tuning.RtxGuardDisabledAudio) return;
        if (NvidiaAudioSetter is null && RtxGuardServiceStopper is null
            && PreySense.Helpers.DeviceHelper.IsNvidiaAudioDisabled() != false)
            return; // none, or the user turned it off themselves: leave it alone
        if (!SetNvidiaAudio(false)) return;
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardDisabledAudio = true);
        AppLogger.Log("[RTX guard] RTX audio controller off.");
    }

    private void RestoreNvidiaAudioForGuard()
    {
        if (!TuningStore.GetCurrent().Tuning.RtxGuardDisabledAudio) return;
        SetNvidiaAudio(true);
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardDisabledAudio = false);
        AppLogger.Log("[RTX guard] RTX audio controller back on.");
    }

    internal bool IsRtxGuardActive => _rtxGuardActive;

    /// <summary>
    /// True while the active mode's preferred GPU is Integrated graphics: apps found on the RTX are moved off it
    /// automatically (set to Power saving, so they use Intel from their next start; the RTX is never restarted).
    /// </summary>
    private volatile bool _autoMoveActive;

    internal bool IsAutoMoveActive => _autoMoveActive;

    /// <summary>The watcher (timer) runs for the RTX guard and for automatic moving.</summary>
    private bool WatcherWanted => _rtxGuardActive || _autoMoveActive;

    internal bool RtxGuardForModeIndex(int modeIndex) => SavedTuningMode(modeIndex).RtxGuard == true;

    internal void SetRtxGuardForModeIndex(int modeIndex, bool enabled)
    {
        byte mode = ModeIndexToByte(modeIndex);
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).RtxGuard = enabled ? true : null);
        if (mode == ActivePowerMode)
            System.Threading.Tasks.Task.Run(() => ApplyRtxGuardForMode(mode));
    }

    /// <summary>Turns the guard on or off to match the mode.</summary>
    internal void ApplyRtxGuardForMode(byte mode)
    {
        try
        {
            if (!ProfileManager.IsSupportedMode(mode)) return;
            var tuning = (TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning;
            bool wanted = ProfileForMode(tuning, mode).RtxGuard == true;
            // Earlier builds also stopped NVIDIA's Display Container; give it back right away if they did.
            var noLongerStopped = tuning.RtxGuardStoppedServices?
                .Where(name => !RtxGuard.PollingServices.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
            if (noLongerStopped is { Count: > 0 })
            {
                (RtxGuardServiceStarter ?? RtxGuard.StartServices)(noLongerStopped);
                TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices?.RemoveAll(name =>
                    noLongerStopped.Contains(name, StringComparer.OrdinalIgnoreCase)));
            }
            bool autoMove = EffectivePreferredGpu(tuning, mode) == (int)NvidiaPreferredGpu.Integrated;
            lock (_rtxGuardGate)
            {
                if (wanted && !_rtxGuardActive) StartRtxGuardLocked(mode);
                else if (!wanted && (_rtxGuardActive || tuning.RtxGuardStoppedServices is { Count: > 0 } || tuning.RtxGuardDisabledAudio))
                    StopRtxGuardLocked(mode);
                if (autoMove != _autoMoveActive)
                {
                    _autoMoveActive = autoMove;
                    _rtxGuardSawAsleep = true; // look right away if the RTX is awake now
                    AppLogger.Log($"[RTX guard] {GetModeTitle(mode)}: automatic moving {(autoMove ? "on" : "off")}.");
                }
                UpdateWatcherTimerLocked();
                // Apps PreySense set to Power saving only stay on Intel while Intel is the GPU in use; with the RTX
                // driving the screen they go back to their own choice, so everything runs on one GPU.
                bool keepAppsOnIntel = (_rtxGuardActive || _autoMoveActive) && !ScreenOnRtxNow();
                // Entering such a mode (not at start): offer to restart apps that are holding the RTX awake.
                if (keepAppsOnIntel && _keptAppsOnIntel == false) OfferToMoveOffRtxSoon();
                _keptAppsOnIntel = keepAppsOnIntel;
                SyncMovedAppPreferences(keepAppsOnIntel);
                // Apps the user set to High performance would call the RTX at every start: switched while guarded.
                SyncHighPerformanceOverrides(keepAppsOnIntel);
                // Apps that look at every Vulkan device at start would load NVIDIA's driver and wake the RTX.
                SyncVulkanHide(keepAppsOnIntel);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX guard] " + ex.Message);
        }
    }

    /// <summary>The guard is on but hasn't stopped NVIDIA's services yet (the screen was on the RTX).</summary>
    private volatile bool _rtxGuardServicesPending;

    private void StartRtxGuardLocked(byte mode)
    {
        _rtxGuardActive = true;
        _rtxGuardServicesPending = true;
        TryStopGuardServices();
        AppLogger.Log($"[RTX guard] {GetModeTitle(mode)}: guard on.");
    }

    /// <summary>
    /// Stops NVIDIA's polling services, but only while the laptop screen is on Intel: the Display Container must
    /// keep running while the RTX drives the screen.
    /// </summary>
    private void TryStopGuardServices()
    {
        if (RtxGuardServiceStopper is null)
        {
            bool? screenOnRtx;
            try { screenOnRtx = PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA"); }
            catch { screenOnRtx = null; }
            if (screenOnRtx != false || Volatile.Read(ref _gpuSwitchInProgress) != 0) return; // try again later
        }
        var stopped = (RtxGuardServiceStopper ?? RtxGuard.StopServices)(RtxGuard.PollingServices);
        _rtxGuardServicesPending = false;
        try { DisableNvidiaAudioForGuard(); }
        catch (Exception ex) { AppLogger.Error("[RTX guard] audio: " + ex.Message); }
        if (stopped.Count == 0) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardStoppedServices ??= new();
            foreach (string name in stopped)
                if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        });
    }

    private void UpdateWatcherTimerLocked()
    {
        if (RtxGuardServiceStopper is not null) return; // tests
        if (WatcherWanted)
        {
            _rtxGuardTimer ??= new Timer(_ => RtxGuardTick(), null, Timeout.Infinite, Timeout.Infinite);
            _rtxGuardTimer.Change(RtxGuardInterval, RtxGuardInterval);
        }
        else _rtxGuardTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void StopRtxGuardLocked(byte? mode)
    {
        _rtxGuardActive = false;
        _rtxGuardServicesPending = false;
        UpdateWatcherTimerLocked();
        var tuning = (TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning;
        var services = tuning.RtxGuardStoppedServices?.ToList() ?? new List<string>();
        if (services.Count > 0)
        {
            (RtxGuardServiceStarter ?? RtxGuard.StartServices)(services);
            TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices = new());
        }
        try { RestoreNvidiaAudioForGuard(); }
        catch (Exception ex) { AppLogger.Error("[RTX guard] audio: " + ex.Message); }
        AppLogger.Log(mode is byte m ? $"[RTX guard] {GetModeTitle(m)}: guard off." : "[RTX guard] Guard off.");
    }

    /// <summary>
    /// NVIDIA's display switching needs the Display Container service. Before a GPU mode switch, starts it again if
    /// the guard stopped it; returns true when the guard should stop it again afterwards.
    /// </summary>
    internal bool ResumeNvidiaDisplayServiceForSwitch()
    {
        if (!_rtxGuardActive) return false;
        if (!RtxGuard.StartAndWait(RtxGuard.DisplayContainerService, TimeSpan.FromSeconds(15))) return false;
        Thread.Sleep(1500); // let NVIDIA's API come up
        return true;
    }

    /// <summary>After a GPU mode switch: the guard stops the Display Container again if it is still on.</summary>
    internal void PauseNvidiaDisplayServiceAfterSwitch(bool resumed)
    {
        if (!resumed || !_rtxGuardActive) return;
        // After the switch settles; TryStopGuardServices also skips this if the screen is now on the RTX.
        Thread.Sleep(3000);
        try
        {
            using var lease = PreySense.Core.Services.HardwareOperationGate.TryEnterNvidiaWork(TimeSpan.FromSeconds(30));
            if (lease is null) { _rtxGuardServicesPending = true; return; }
            lock (_rtxGuardGate)
                if (_rtxGuardActive) TryStopGuardServices();
        }
        catch (Exception ex) { AppLogger.Error("[RTX guard] " + ex.Message); }
    }

    /// <summary>At quit or Windows shutdown: give NVIDIA's services back.</summary>
    private void StopRtxGuardForExit()
    {
        // Runs on the UI thread at quit: never wait long for a guard change still in progress.
        bool locked = false;
        try
        {
            Monitor.TryEnter(_rtxGuardGate, TimeSpan.FromSeconds(2), ref locked);
            if (_rtxGuardActive || _autoMoveActive || !locked)
            {
                _rtxGuardActive = false;
                _autoMoveActive = false;
                _rtxGuardTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                var services = TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices?.ToList();
                if (services is { Count: > 0 })
                {
                    RtxGuard.StartServices(services); // Start() only sends the request: quick
                    TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices = new());
                }
                RestoreNvidiaAudioForGuard();
            }
            // Give the user's High performance choices back (also when only a crash-time record is left).
            _highPerformanceOverridden = false;
            RestoreHighPerformanceApps();
            _vulkanHidden = null; // force the restore below even if this session never hid it
            // The variable is saved at once; Windows' "environment changed" broadcast can be slow, so don't wait on it.
            System.Threading.Tasks.Task.Run(() => SyncVulkanHide(false)).Wait(TimeSpan.FromSeconds(2));
        }
        catch { }
        finally { if (locked) Monitor.Exit(_rtxGuardGate); }
    }

    /// <summary>Every 2 s while guarded: only reads Windows' cached RTX state; looks further only when it is awake.</summary>
    private void RtxGuardTick()
    {
        if (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0) return;
        try
        {
            if (!WatcherWanted || _disposed) return;
            if (Volatile.Read(ref _gpuSwitchInProgress) != 0) return; // leave the GPU alone while it switches
            if (_rtxGuardActive && _rtxGuardServicesPending)
                lock (_rtxGuardGate)
                    if (_rtxGuardActive && _rtxGuardServicesPending) TryStopGuardServices();
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            if (PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") != 1)
            {
                _rtxGuardSawAsleep = true; // asleep or off: nothing to do
                return;
            }
            DateTime now = DateTime.UtcNow;
            bool justWoke = _rtxGuardSawAsleep;
            _rtxGuardSawAsleep = false;
            if (!justWoke && now - _rtxGuardLastLook < RtxGuardLookInterval) return;
            if (justWoke)
            {
                // Let the app that woke it get going, so it shows up in the counters.
                Thread.Sleep(1000);
            }
            _rtxGuardLastLook = DateTime.UtcNow;

            // Awake: services that restarted themselves go again (never during a GPU switch).
            if (_rtxGuardActive && !_rtxGuardServicesPending && RtxGuard.AnyRunning(RtxGuard.PollingServices))
                lock (_rtxGuardGate)
                    if (_rtxGuardActive) TryStopGuardServices();

            // While the RTX drives the screen (dGPU, or Auto routing it there) every app runs on it by design:
            // moving them to Intel would copy every frame across and stutter.
            if (ScreenOnRtxNow() || PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA") != false) return;

            // Re-read every time: the RTX gets a new adapter ID whenever it is restarted (Move apps).
            _rtxLuids = RtxGuard.NvidiaAdapterLuids();
            if (_rtxLuids.Count == 0) return;
            var pids = RtxGuard.ProcessesOnAdapters(_rtxLuids);
            if (pids is null || pids.Count == 0) return;
            MoveAppsToIntegrated(pids);
            // No automatic RTX restart: restarting the RTX on this laptop can break the screen's brightness control
            // until Windows restarts. Apps are set to Power saving above and move at their next start; the RTX can
            // still be restarted by hand from Settings (Move apps off the RTX).
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX guard] " + ex.Message);
        }
        finally { Interlocked.Exchange(ref _rtxGuardChecking, 0); }
    }

    private void MoveAppsToIntegrated(IEnumerable<int> pids)
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var moved = new List<string>();
        var caught = new List<string>();
        foreach (int pid in pids)
        {
            string? path = null;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId || process.SessionId == 0) continue;
                path = process.MainModule?.FileName;
            }
            catch { }
            if (!IsMovableApp(path, windowsDir)) continue;
            caught.Add(path!);
            if (RtxGuard.SetPowerSaving(path!))
            {
                moved.Add(path!);
                AppLogger.Log($"[RTX guard] {Path.GetFileName(path)} was on the RTX; set to Power saving.");
            }
            else TryOverrideCaughtApp(path!); // it had a choice of its own: switched only if that was High performance
        }
        // Apps often draw through helper programs (Steam's built-in browser, a launcher's updater, Chromium's GPU
        // process). Running programs from the same install folder go with the one that was caught, so the whole
        // app moves at once instead of one helper per RTX wake.
        foreach (string helper in RunningHelpersOf(caught, windowsDir))
        {
            if (moved.Contains(helper, StringComparer.OrdinalIgnoreCase) || !RtxGuard.SetPowerSaving(helper)) continue;
            moved.Add(helper);
            AppLogger.Log($"[RTX guard] {Path.GetFileName(helper)} belongs to the same app; set to Power saving.");
        }
        if (moved.Count == 0) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardMovedApps ??= new();
            foreach (string path in moved)
                if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
        });
        string names = string.Join(", ", moved.Select(Path.GetFileNameWithoutExtension));
        var message = PreySense.Frontend.Services.LocalizationService.Format(
            "RTX guard: {0} woke the RTX and now uses the integrated GPU. Restart it to finish moving it.", names);
        if (_dispatcher is null) DiagnosticMessage = message;
        else _dispatcher.BeginInvoke(() => DiagnosticMessage = message);
    }

    private bool? _movedAppsApplied;

    /// <summary>Whether the last guard update kept apps on Intel (null before the first one, at start).</summary>
    private bool? _keptAppsOnIntel;

    /// <summary>Adds (or takes back) the Power saving choices PreySense made, keeping the list for next time.</summary>
    private void SyncMovedAppPreferences(bool apply)
    {
        if (_movedAppsApplied == apply || RtxGuardServiceStopper is not null) return;
        _movedAppsApplied = apply;
        var apps = (TuningStore.GetCurrent().Tuning.RtxGuardMovedApps ?? new()).ToList();
        foreach (string path in apps)
        {
            if (apply) RtxGuard.SetPowerSaving(path);
            else RtxGuard.RemovePowerSaving(path);
        }
        if (apps.Count > 0)
            AppLogger.Log($"[GPU follow] {(apply ? "Re-applied" : "Took back")} Power saving for {apps.Count} app(s).");
    }

    /// <summary>Windows' own processes that keep memory on a GPU (the desktop compositor and friends).</summary>
    internal static bool IsWindowsGpuHolder(string processName) =>
        processName.Equals("dwm", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("csrss", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase);

    /// <summary>Apps that can be moved: user programs only (not Windows' own, NVIDIA's or PreySense).</summary>
    internal static bool IsMovableApp(string? path, string windowsDir)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return false;
        if (path.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Contains("\\NVIDIA Corporation\\", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase)) return false;
        return !string.Equals(Path.GetFileName(path), "PreySense.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Running programs (other than the caught ones) whose file is inside a caught app's install folder.</summary>
    private static List<string> RunningHelpersOf(IReadOnlyCollection<string> caught, string windowsDir)
    {
        var folders = caught.Select(InstallFolderFor).Where(f => f is not null).Select(f => f!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var helpers = new List<string>();
        if (folders.Count == 0) return helpers;
        int sessionId = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? path = null;
                try
                {
                    if (process.SessionId != sessionId) continue;
                    path = process.MainModule?.FileName;
                }
                catch { continue; } // protected or already gone
                if (!IsMovableApp(path, windowsDir) || caught.Contains(path!, StringComparer.OrdinalIgnoreCase)) continue;
                if (folders.Any(f => path!.StartsWith(f, StringComparison.OrdinalIgnoreCase))
                    && !helpers.Contains(path!, StringComparer.OrdinalIgnoreCase))
                    helpers.Add(path!);
            }
        }
        return helpers;
    }

    /// <summary>
    /// The folder an app is installed in (the program's own folder, with a trailing backslash), or null when that
    /// folder is too broad to stand for one app: a drive, Program Files, the user's profile or AppData roots.
    /// </summary>
    internal static string? InstallFolderFor(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathRooted(exePath)) return null;
        string? dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir)) return null;
        dir = dir.TrimEnd('\\');
        var parts = dir.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null; // C:\
        string last = parts[^1];
        string[] broad =
        {
            "Program Files", "Program Files (x86)", "ProgramData", "Users", "AppData", "Local", "Roaming",
            "LocalLow", "Programs", "Desktop", "Downloads", "Documents", "bin", "Games", "Apps",
        };
        if (broad.Contains(last, StringComparer.OrdinalIgnoreCase)) return null;
        if (parts.Length == 3 && parts[1].Equals("Users", StringComparison.OrdinalIgnoreCase)) return null; // C:\Users\name
        return dir + "\\";
    }

    internal IReadOnlyList<string> RtxGuardMovedApps =>
        (TuningStore.GetCurrent().Tuning.RtxGuardMovedApps ?? new()).ToList();

    /// <summary>Gives every app the guard moved its old graphics choice back.</summary>
    internal int UndoRtxGuardMovedApps()
    {
        var apps = RtxGuardMovedApps;
        foreach (string path in apps) RtxGuard.RemovePowerSaving(path);
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardMovedApps = new());
        return apps.Count;
    }
}
