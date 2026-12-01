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
    /// <summary>
    /// Fork: while PreySense sleeps in the background the guard looks every 5 seconds. The wake trace still sees
    /// every program that opens or wakes the RTX as it happens; the tick only has to notice the RTX awake.
    /// </summary>
    private static readonly TimeSpan RtxGuardBackgroundInterval = TimeSpan.FromSeconds(5);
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
            var config = TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent();
            var tuning = config.Tuning;
            bool wanted = ProfileForMode(tuning, mode).RtxGuard == true || BatteryMaxOnIntel(config, mode);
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
            if (screenOnRtx != false || GpuSwitchUnsettled()) return; // try again later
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
            var interval = _backgroundAsleep ? RtxGuardBackgroundInterval : RtxGuardInterval;
            _rtxGuardTimer.Change(interval, interval);
            if (!ScreenOnRtxCached) StartWakeTracer(); // nothing to trace while the RTX drives the screen
        }
        else
        {
            _rtxGuardTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            StopWakeTracer();
        }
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
        var stopped = (TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning.RtxGuardStoppedServices;
        if (!_rtxGuardActive && stopped is not { Count: > 0 }) return false;
        // Fork: start every service the guard stopped, not only the Display Container. Newer builds stop the
        // LocalSystem Container instead, which NVIDIA's display-switch API also needs: with it stopped, NvCplApiInit
        // failed and the GPU mode could neither be read nor changed while a guarded mode was on.
        var startAndWait = GuardServiceStartAndWait ?? RtxGuard.StartAndWait;
        var started = ServicesToStartForSwitch(stopped).Where(name => startAndWait(name, TimeSpan.FromSeconds(15))).ToList();
        if (started.Count == 0) return false;
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices?.RemoveAll(name =>
            started.Contains(name, StringComparer.OrdinalIgnoreCase)));
        if (GuardServiceStartAndWait is null) Thread.Sleep(3000); // let NVIDIA's API come up
        return true;
    }

    /// <summary>Test seam for starting one NVIDIA service and waiting for it (true when it was started).</summary>
    internal Func<string, TimeSpan, bool>? GuardServiceStartAndWait { get; set; }

    /// <summary>The services to start before a GPU mode switch: the ones the guard stopped, and the Display Container.</summary>
    internal static List<string> ServicesToStartForSwitch(IEnumerable<string>? stoppedByGuard) =>
        (stoppedByGuard ?? Enumerable.Empty<string>()).Append(RtxGuard.DisplayContainerService)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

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
                StopWakeTracer();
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
            if (GpuSwitchUnsettled()) return; // leave the GPU alone while it switches and settles
            // Fork: while the RTX drives the screen it is meant to be awake and every app is meant to be on it, so
            // there is nothing to watch: the wake trace pauses and the tick ends here (it's back once Intel has the
            // screen again).
            bool screenOnRtx = ScreenOnRtxCached;
            SyncWakeTracer(!screenOnRtx);
            if (screenOnRtx)
            {
                _rtxHolders.Clear();
                _rtxGuardSawAsleep = false;
                return;
            }
            if (_rtxGuardActive && _rtxGuardServicesPending)
                lock (_rtxGuardGate)
                    if (_rtxGuardActive && _rtxGuardServicesPending) TryStopGuardServices();
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            bool awake = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") == 1;
            HandleTracedWakes(awake);
            if (!awake)
            {
                _rtxGuardSawAsleep = true; // asleep or off: nothing to do
                _rtxHolders.Clear();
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
            LearnRtxAdapterForTracer(_rtxLuids);
            // Fork: Store apps and Windows' own apps are tracked too: they restart from their Start menu entry.
            TrackRtxHolders(MoveAppsToIntegrated(pids), DateTime.UtcNow);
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

    // ── Wake tracing (fork) ──────────────────────────────────────────────────

    private RtxWakeTracer? _wakeTracer;
    private readonly List<RtxWakeTracer.Culprit> _pendingCulprits = new();
    private DateTime _rtxLastSeenAwakeUtc = DateTime.MinValue;

    /// <summary>A traced program counts only if the RTX was seen awake this close to it (the trace and the 2-second
    /// power check aren't in step, and a mistaken adapter guess must not move apps that only used Intel).</summary>
    internal static readonly TimeSpan TracedWakeWindow = TimeSpan.FromSeconds(15);

    private void StartWakeTracer()
    {
        if (RtxGuardServiceStopper is not null || _dispatcher is null) return; // tests
        try { (_wakeTracer ??= new RtxWakeTracer()).Start(); }
        catch (Exception ex) { AppLogger.Error("[RTX wake trace] " + ex.Message); }
    }

    /// <summary>
    /// Fork: where the screen was at the last display change (cheap: no display enumeration), or moving to the RTX.
    /// Never true in tests.
    /// </summary>
    private bool ScreenOnRtxCached => TuningConfigurationReader is null && _dispatcher is not null
        && (_screenMovingToRtx || _lastScreenOnRtx == true);

    /// <summary>Fork: runs the wake trace only while it can be useful (guard on, screen on Intel).</summary>
    private void SyncWakeTracer(bool wanted)
    {
        bool running = _wakeTracer is { IsRunning: true };
        if (wanted && !running)
        {
            lock (_rtxGuardGate)
                if (WatcherWanted) StartWakeTracer();
        }
        else if (!wanted && running)
        {
            StopWakeTracer();
            _pendingCulprits.Clear();
        }
    }

    private void StopWakeTracer()
    {
        try { _wakeTracer?.Stop(); }
        catch (Exception ex) { AppLogger.Error("[RTX wake trace] " + ex.Message); }
    }

    /// <summary>
    /// Every guard tick: programs the trace saw opening or waking the RTX are moved like those found in the GPU
    /// counters, once the RTX has been seen awake near that moment. Only while Intel drives the screen.
    /// </summary>
    private void HandleTracedWakes(bool awake)
    {
        if (_wakeTracer is not { IsRunning: true } tracer) return;
        DateTime now = DateTime.UtcNow;
        if (awake) _rtxLastSeenAwakeUtc = now;
        _pendingCulprits.AddRange(tracer.TakeCulprits());
        if (_pendingCulprits.Count == 0) return;
        var confirmed = ConfirmedWakes(_pendingCulprits, _rtxLastSeenAwakeUtc, now, out var expired);
        _pendingCulprits.RemoveAll(c => confirmed.Contains(c) || expired.Contains(c));
        if (confirmed.Count == 0) return;
        if (ScreenOnRtxNow() || PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA") != false) return;
        foreach (var culprit in confirmed)
            AppLogger.Log($"[RTX wake trace] {Path.GetFileName(culprit.Path)} {culprit.Reason}.");
        MoveAppPathsToIntegrated(confirmed.Select(c => c.Path));
    }

    /// <summary>Traced programs seen within <see cref="TracedWakeWindow"/> of an observed wake; older ones expire.</summary>
    internal static List<RtxWakeTracer.Culprit> ConfirmedWakes(IEnumerable<RtxWakeTracer.Culprit> pending,
        DateTime lastSeenAwakeUtc, DateTime nowUtc, out List<RtxWakeTracer.Culprit> expired)
    {
        var confirmed = new List<RtxWakeTracer.Culprit>();
        expired = new List<RtxWakeTracer.Culprit>();
        foreach (var culprit in pending)
        {
            if ((culprit.SeenUtc - lastSeenAwakeUtc).Duration() <= TracedWakeWindow) confirmed.Add(culprit);
            else if (nowUtc - culprit.SeenUtc > TracedWakeWindow + TimeSpan.FromSeconds(5)) expired.Add(culprit);
        }
        return confirmed;
    }

    /// <summary>While the trace hasn't confirmed which kernel adapter is the RTX, processes only on the RTX tell it.</summary>
    private void LearnRtxAdapterForTracer(ISet<string> rtxLuids)
    {
        if (_wakeTracer is not { IsRunning: true, IsConfirmed: false } tracer) return;
        var pairs = RtxGuard.ProcessesByAdapter();
        if (pairs is null) return;
        var rtxOnly = pairs.GroupBy(p => p.Pid)
            .Where(g => g.All(p => rtxLuids.Contains(p.Luid)))
            .Select(g => g.Key);
        tracer.Learn(rtxOnly);
    }

    // ── Apps keeping the RTX awake (fork) ────────────────────────────────────

    /// <summary>Apps seen on the RTX at every look since it woke, with when they were first seen.</summary>
    private readonly Dictionary<string, DateTime> _rtxHolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rtxHolderOffered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long an app may keep the RTX awake before PreySense offers to restart it on Intel.</summary>
    internal static readonly TimeSpan RtxHolderOfferAfter = TimeSpan.FromSeconds(60);

    private void TrackRtxHolders(List<string> onRtx, DateTime nowUtc)
    {
        var due = UpdateRtxHolders(_rtxHolders, _rtxHolderOffered, onRtx, nowUtc);
        if (due is null || _dispatcher is null || TuningConfigurationReader is not null) return;
        _ = System.Threading.Tasks.Task.Run(() => OfferToRestartRtxHolderAsync(due));
    }

    /// <summary>
    /// Keeps the apps that stayed on the RTX at every look; returns one that has done so for
    /// <see cref="RtxHolderOfferAfter"/> and hasn't been offered yet this session (each app is offered once).
    /// </summary>
    internal static string? UpdateRtxHolders(Dictionary<string, DateTime> holders, HashSet<string> offered,
        IReadOnlyCollection<string> onRtx, DateTime nowUtc)
    {
        foreach (string gone in holders.Keys.Where(k => !onRtx.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
            holders.Remove(gone);
        foreach (string path in onRtx)
            holders.TryAdd(path, nowUtc);
        string? due = holders.Where(h => nowUtc - h.Value >= RtxHolderOfferAfter && !offered.Contains(h.Key))
            .Select(h => h.Key).FirstOrDefault();
        if (due is not null) offered.Add(due);
        return due;
    }

    private async System.Threading.Tasks.Task OfferToRestartRtxHolderAsync(string path)
    {
        try
        {
            string name = ShortAppName(path);
            // Fork: the mode's "Move apps off the RTX" choice applies here too: "Don't move apps" never offers, and
            // "Automatically" restarts it without asking (once per few minutes, like the other automatic restarts).
            byte mode = ActivePowerMode;
            if (NeverMoveAppsFor(mode)) return;
            if (AutoMoveAppsOffRtxFor(mode))
            {
                if (RestartedRecently(path, DateTime.UtcNow)) return;
                AppLogger.Error($"[RTX guard] {name} kept the RTX awake for over a minute; restarting it on the integrated GPU.");
                NoteRestarted(path);
            }
            else
            {
                string message = PreySense.Frontend.Services.LocalizationService.Format(
                    "{0} has kept the RTX awake for over a minute. Restart it so it moves to the integrated GPU? It will close and open again, so save your work first.",
                    name);
                if (!await AskOnUiAsync(message, "Restart app")) return;
            }
            // Still guarded with the screen on Intel? Otherwise moving it would be wrong now.
            if (!(_rtxGuardActive || _autoMoveActive) || ScreenOnRtxNow()) return;
            SetPowerSavingBeforeRestart(new List<string> { path });
            bool restarted = await System.Threading.Tasks.Task.Run(() => RestartApp(path));
            SetDiagnosticFromAnyThread(restarted
                ? PreySense.Frontend.Services.LocalizationService.Format("Apps restarted on {0}.",
                    PreySense.Frontend.Services.LocalizationService.Translate("the integrated GPU"))
                : PreySense.Frontend.Services.LocalizationService.Format("Close these from their tray icon to move them: {0}.", name));
        }
        catch (Exception ex) { AppLogger.Error("[RTX guard] restart offer: " + ex.Message); }
    }

    /// <returns>The apps found (program paths), whether or not their setting changed.</returns>
    private List<string> MoveAppsToIntegrated(IEnumerable<int> pids)
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var paths = new List<string>();
        foreach (int pid in pids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId || process.SessionId == 0) continue;
                if (process.MainModule?.FileName is not string path) continue;
                paths.Add(AppEntryFor(process, path, windowsDir));
            }
            catch { }
        }
        return MoveAppPathsToIntegrated(paths);
    }

    /// <summary>
    /// Fork: what an app is moved under. A Store app (Phone Link, …) or one of Windows' own packaged apps (Settings,
    /// Photos, …) goes under its app ID: Windows keeps their graphics choice there, and a Store app's WindowsApps
    /// folder changes with each update. Every other program goes under its path.
    /// </summary>
    internal static string AppEntryFor(Process process, string path, string windowsDir) =>
        (path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
        && RtxGuard.PackagedAppId(process) is string appId ? appId : path;

    private List<string> MoveAppPathsToIntegrated(IEnumerable<string> paths)
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var moved = new List<string>();
        var caught = new List<string>();
        foreach (string? path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsMovableApp(path, windowsDir)) continue;
            caught.Add(path!);
            if (RtxGuard.SetPowerSaving(path!))
            {
                moved.Add(path!);
                AppLogger.Log($"[RTX guard] {ShortAppName(path!)} was on the RTX; set to Power saving.");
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
        if (moved.Count == 0) return caught;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardMovedApps ??= new();
            foreach (string path in moved)
                if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
        });
        string names = string.Join(", ", moved.Select(ShortAppName));
        var message = PreySense.Frontend.Services.LocalizationService.Format(
            "RTX guard: {0} woke the RTX and now uses the integrated GPU. Restart it to finish moving it.", names);
        if (_dispatcher is null) DiagnosticMessage = message;
        else _dispatcher.BeginInvoke(() => DiagnosticMessage = message);
        return caught;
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

    /// <summary>
    /// Fork: Windows' own programs that are never moved: the desktop, taskbar, Start, sign-in and the background
    /// pieces every app shares. Restarting them would take the desktop or other apps down with them.
    /// </summary>
    private static readonly HashSet<string> ProtectedWindowsPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "csrss", "smss", "wininit", "winlogon", "services", "lsass", "svchost", "fontdrvhost", "sihost",
        "ctfmon", "explorer", "ApplicationFrameHost", "ShellExperienceHost", "StartMenuExperienceHost", "ShellHost",
        "SearchHost", "SearchApp", "TextInputHost", "LockApp", "LogonUI", "RuntimeBroker", "dllhost", "conhost",
        "taskhostw", "audiodg", "WmiPrvSE", "consent", "smartscreen", "backgroundTaskHost", "WUDFHost", "spoolsv",
        "SearchIndexer", "SearchProtocolHost", "SearchFilterHost", "MsMpEng", "SecurityHealthService",
        "SecurityHealthSystray", "SecurityHealthHost", "rundll32", "dasHost", "UserOOBEBroker", "SystemSettingsBroker",
        "CompPkgSrv", "WidgetService", "CrossDeviceResume", "LsaIso", "Registry", "MemCompression",
        "SgrmBroker", "NisSrv", "PreySense",
    };

    /// <summary>Fork: true for a process name that is part of Windows (never restarted as an app).</summary>
    internal static bool ProtectedWindowsProgramName(string processName) => ProtectedWindowsPrograms.Contains(processName);

    /// <summary>Fork: Windows' own packaged shell pieces (app ID prefixes) that are never moved.</summary>
    private static readonly string[] ProtectedWindowsPackages =
    {
        "MicrosoftWindows.Client.CBS_", "MicrosoftWindows.Client.Core_", "MicrosoftWindows.Client.FileExp_",
        "MicrosoftWindows.Client.LKG_", "MicrosoftWindows.Client.AIX_", "MicrosoftWindows.LKG.",
        "Microsoft.Windows.ShellExperienceHost_", "Microsoft.Windows.StartMenuExperienceHost_", "Microsoft.Windows.Search_",
        "Microsoft.Windows.CloudExperienceHost_", "Microsoft.Windows.ContentDeliveryManager_", "Microsoft.LockApp_",
        "Microsoft.Windows.AssignedAccessLockApp_", "Microsoft.Windows.XGpuEjectDialog_", "Microsoft.Windows.CapturePicker_",
        "Microsoft.Windows.PinningConfirmationDialog_", "Microsoft.Windows.PeopleExperienceHost_",
        "Microsoft.Windows.OOBENetworkCaptivePortal_", "Microsoft.Windows.OOBENetworkConnectionFlow_",
        "Microsoft.AAD.BrokerPlugin_", "Microsoft.Win32WebViewHost_", "Microsoft.CredDialogHost_", "Microsoft.ECApp_",
        "Microsoft.AsyncTextService_", "Microsoft.Windows.Apprep.ChxApp_", "Microsoft.Windows.CallingShellApp_",
        "Microsoft.Windows.PrintQueueActionCenter_", "Microsoft.Windows.ParentalControls_",
    };

    /// <summary>
    /// Apps that can be moved: user programs and Windows' own apps (Settings, Photos, Task Manager, …), but not the
    /// Windows pieces the desktop runs on, NVIDIA's programs or PreySense.
    /// </summary>
    internal static bool IsMovableApp(string? path, string windowsDir)
    {
        // Store apps and Windows' packaged apps come as app IDs: all but NVIDIA's own and the shell's can be moved.
        if (RtxGuard.IsPackagedAppId(path))
            return !path!.StartsWith("NVIDIACorp.", StringComparison.OrdinalIgnoreCase)
                && !ProtectedWindowsPackages.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return false;
        if (path.Contains("\\NVIDIA Corporation\\", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase)) return false; // moved by app ID
        if (ProtectedWindowsPrograms.Contains(Path.GetFileNameWithoutExtension(path))) return false;
        if (path.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
        {
            string inWindows = path[windowsDir.Length..];
            // The shell's packaged pieces (Start, search, lock screen) and drivers' programs (NVIDIA's container).
            if (inWindows.StartsWith("SystemApps\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (inWindows.Contains("\\DriverStore\\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>Running programs (other than the caught ones) whose file is inside a caught app's install folder.</summary>
    private static List<string> RunningHelpersOf(IReadOnlyCollection<string> caught, string windowsDir)
    {
        // Fork: Windows' own folders hold unrelated programs, so a Windows app (Task Manager) takes no helpers along.
        var folders = caught.Select(InstallFolderFor).Where(f => f is not null).Select(f => f!)
            .Where(f => !f.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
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
