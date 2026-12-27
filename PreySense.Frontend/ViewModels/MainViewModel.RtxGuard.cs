using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using PreySense.Frontend.Services;
using PreySense.Gpu;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Per-mode "RTX Guard". While a guarded mode is active and the screen is on the integrated GPU, NVIDIA's polling
/// services and Display Container are stopped (once DDS routing is known), the RTX's HDMI/DisplayPort audio is turned
/// off, apps set to "High performance" are switched to "Power saving", and whenever the RTX wakes, the apps found on
/// it are set to "Power saving". Verified graphics workers can restart in place. Preferences return when a mode without
/// the guard is selected, when the RTX drives the screen, or when PreySense quits, and NVIDIA's services are
/// started again before GPU mode switches. Moved apps stay listed until undone from Settings.
/// The guard only reads Windows' own records of the RTX; it never asks NVIDIA's driver, so watching doesn't wake it.
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan RtxGuardInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Reading the GPU counters touches the RTX, and NVIDIA's driver only powers it down after about 5 seconds
    /// without any activity. So the guard looks once just after each wake, then at most every 30 seconds while
    /// the RTX stays awake; checking more often would itself keep it awake.
    /// </summary>
    private static readonly TimeSpan RtxGuardLookInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long after a GPU mode switch the guard leaves the RTX alone.</summary>
    private static readonly TimeSpan RtxGuardSwitchSettle = TimeSpan.FromSeconds(15);

    private static readonly object _rtxGuardGate = new();
    private Timer? _rtxGuardTimer;
    private volatile bool _rtxGuardActive;
    private volatile bool _guardExiting;
    private int _pendingGuardReconcile;
    private volatile bool _rtxGuardServicesPending;
    private int _rtxGuardChecking;
    private bool _rtxGuardSawAsleep = true;
    private readonly Dictionary<string, int> _guardWorkerTries = new(StringComparer.OrdinalIgnoreCase);
    private long _guardRetryWindow;
    private bool _guardAwaitingSleep;
    private DateTime _rtxGuardLastLook = DateTime.MinValue;
    private long _gpuSwitchSettlesAtTicks;
    private bool? _keptAppsOnIntel;
    private bool? _movedAppsApplied;
    private bool? _highPerformanceOverridden;
    private bool? _ecRtxPowered;
    private DateTime _ecRtxSince = DateTime.UtcNow;
    private bool _ecPoweredWhileAsleepLogged;

    /// <summary>
    /// The guard only touches the real system with the real hardware service: tests (fake hardware) never stop
    /// services, change graphics preferences or turn devices off.
    /// </summary>
    private bool RtxGuardEnabledHere => _hw is ProductionHardwareService && TuningConfigurationReader is null;

    internal bool IsRtxGuardActive => _rtxGuardActive;

    internal bool RtxGuardForModeIndex(int modeIndex) =>
        RtxGuardWanted(ModeIndexToByte(modeIndex), SavedTuningMode(modeIndex).RtxGuard);

    /// <summary>
    /// Whether a mode's saved setting turns RTX Guard on. Battery Max exists to save battery, so it guards unless turned
    /// off (saved as false); every other mode guards only when turned on.
    /// </summary>
    internal static bool RtxGuardWanted(byte mode, bool? saved) =>
        mode == ProfileManager.BatteryMax ? saved != false : saved == true;

    internal void SetRtxGuardForModeIndex(int modeIndex, bool enabled)
    {
        byte mode = ModeIndexToByte(modeIndex);
        bool? stored = enabled ? true : mode == ProfileManager.BatteryMax ? false : null;
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).RtxGuard = stored);
        if (mode == ActivePowerMode)
        {
            Interlocked.Increment(ref _moveOffRtxFollowUp);
            System.Threading.Tasks.Task.Run(() => ApplyRtxGuardForMode(mode));
        }
    }

    partial void OnActivePowerModeChanged(byte value)
    {
        if (!RtxGuardEnabledHere || _disposed) return;
        Interlocked.Increment(ref _moveOffRtxFollowUp);
        if (ActiveGpuMuxMode == 1)
        {
            BeginDisplayTransition();
            TriggerDisplayStateRefresh();
        }
        System.Threading.Tasks.Task.Run(() => ApplyRtxGuardForMode(value));
    }

    private readonly object _profileEffectsGate = new();

    internal void ApplyRtxGuardForMode(byte mode)
    {
        if (!RtxGuardEnabledHere || _guardExiting || _disposed || mode != ActivePowerMode) return;
        // Restore graphics first. An unrelated OEM service can take seconds to start.
        ApplyGraphicsGuard(mode);
        lock (_profileEffectsGate)
        {
            if (_disposed || mode != ActivePowerMode) return;
            ApplyPcieSavingForMode(mode);
            ApplyBatteryMaxExtrasForMode(mode);
            ApplyBatteryMaxSaversForMode(mode);
            if (_disposed || mode != ActivePowerMode) return;
            ApplyProcessTuningForMode(mode);
            if (!_disposed && mode == ActivePowerMode) ApplyWindowsExtrasForMode(mode);
        }
    }

    private void ApplyGraphicsGuard(byte mode)
    {
        RefreshMoveDirection();
        try
        {
            if (!ProfileManager.IsSupportedMode(mode)) return;
            lock (_rtxGuardGate)
            {
                if (_guardExiting || _disposed || mode != ActivePowerMode) return;
                if (Volatile.Read(ref _gpuSwitchInProgress) != 0)
                {
                    Interlocked.Exchange(ref _pendingGuardReconcile, 1);
                    if (Volatile.Read(ref _gpuSwitchInProgress) != 0) return;
                    Interlocked.Exchange(ref _pendingGuardReconcile, 0);
                }
                var tuning = TuningStore.GetCurrent().Tuning;
                bool wanted = RtxGuardWanted(mode, ProfileForMode(tuning, mode).RtxGuard);
                if (wanted && !_rtxGuardActive)
                {
                    _rtxGuardActive = true;
                    _rtxGuardServicesPending = true;
                    _guardAwaitingSleep = false;
                    _rtxGuardSawAsleep = true;
                    ResumeDisplayContainerForDiscoveryLocked();
                    TryStopGuardServices();
                    AppLogger.Log($"[RTX Guard] {GetModeTitle(mode)}: guard on.");
                }
                else if (!wanted && (_rtxGuardActive || tuning.RtxGuardStoppedServices is { Count: > 0 } || tuning.RtxGuardDisabledAudio))
                {
                    StopRtxGuardLocked();
                    AppLogger.Log($"[RTX Guard] {GetModeTitle(mode)}: guard off.");
                }
                UpdateRtxGuardTimerLocked();
                bool keepOnIntel = _rtxGuardActive && !ScreenOnRtx();
                SyncAppsOnIntelLocked(keepOnIntel);
                if (!keepOnIntel || mode != ProfileManager.BatteryMax)
                    RestoreNvidiaPreferredGpu();
                else if (tuning.RtxGuardNvidiaPreferredGpu is null)
                    SetNvidiaPreferredGpuToIntegrated();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX Guard] " + ex.Message);
        }
    }

    /// <summary>
    /// Apps PreySense set to Power saving only stay on Intel while Intel drives the screen; with the RTX driving it
    /// they go back to their own choice, so everything runs on one GPU instead of copying frames across.
    /// </summary>
    private void SyncAppsOnIntelLocked(bool keepAppsOnIntel)
    {
        _keptAppsOnIntel = keepAppsOnIntel;
        if (!keepAppsOnIntel)
        {
            StopLaunchWatcher();
            try { RestoreNvidiaAudioForGuard(); }
            catch (Exception ex) { AppLogger.Error("[RTX Guard] audio: " + ex.Message); }
            _rtxGuardServicesPending = _rtxGuardActive;
        }
        SyncMovedAppPreferences(keepAppsOnIntel);
        SyncHighPerformanceOverrides(keepAppsOnIntel);
        if (keepAppsOnIntel) StartLaunchWatcherLocked();
        // Apps that look at every Vulkan device when they start would load NVIDIA's driver and wake the RTX.
        SyncVulkanHide(keepAppsOnIntel);
    }

    // ---- NVIDIA's Vulkan driver, hidden from apps started while apps are kept on Intel ----

    private bool? _vulkanHidden;

    /// <summary>Hides NVIDIA's Vulkan driver from newly started apps, or puts the user's variable back. Under the guard lock.</summary>
    private void SyncVulkanHide(bool hide)
    {
        if (_vulkanHidden == hide) return;
        _vulkanHidden = hide;
        try
        {
            var tuning = TuningStore.GetCurrent().Tuning;
            string? current = VulkanDriverFilter.ReadUserValue();
            if (hide)
            {
                // After a crash the record still holds the user's original value: keep that one.
                string? original = tuning.RtxGuardVulkanHidden ? tuning.RtxGuardVulkanOriginal : current;
                string value = VulkanDriverFilter.WithNvidiaHidden(current);
                if (value != current) VulkanDriverFilter.WriteUserValue(value);
                if (!tuning.RtxGuardVulkanHidden)
                    TuningStore.Update(cfg =>
                    {
                        cfg.Tuning.RtxGuardVulkanHidden = true;
                        cfg.Tuning.RtxGuardVulkanOriginal = original;
                    });
                AppLogger.Log("[RTX Guard] NVIDIA's Vulkan driver hidden from apps started from now on.");
            }
            else RestoreVulkanDriver();
        }
        catch (Exception ex)
        {
            _vulkanHidden = null;
            AppLogger.Error("[RTX Guard] Vulkan driver filter: " + ex.Message);
        }
    }

    private void RestoreVulkanDriver()
    {
        var tuning = TuningStore.GetCurrent().Tuning;
        if (!tuning.RtxGuardVulkanHidden) return;
        string? original = tuning.RtxGuardVulkanOriginal;
        if (VulkanDriverFilter.ShouldRestore(VulkanDriverFilter.ReadUserValue(), original))
            VulkanDriverFilter.WriteUserValue(original);
        TuningStore.Update(cfg =>
        {
            cfg.Tuning.RtxGuardVulkanHidden = false;
            cfg.Tuning.RtxGuardVulkanOriginal = null;
        });
        AppLogger.Log("[RTX Guard] NVIDIA's Vulkan driver visible again to apps started from now on.");
    }

    /// <summary>True when a screen on the desktop is driven by the RTX (or the screens can't be listed).</summary>
    private static bool ScreenOnRtx() => RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != false;

    private bool GpuSwitchUnsettled() => DateTime.UtcNow.Ticks < Interlocked.Read(ref _gpuSwitchSettlesAtTicks);

    /// <summary>
    /// The Display Container is only stopped after this process has read the DDS state once (or confirmed the
    /// machine has no NVIDIA display-switch library), so startup GPU discovery always has NVIDIA's display API
    /// available.
    /// </summary>
    private bool CanStopDisplayContainerForGuard() =>
        _lastDdsStatus is not null
        || (_isDdsAvailable == false && !_ddsInitializationMayRecover);

    /// <summary>
    /// True while the guard has intentionally stopped the NVIDIA Display Container. Non-switch display reads use
    /// the cached DDS state instead of calling NVIDIA's display API while its service is stopped.
    /// </summary>
    private bool IsDisplayContainerStoppedByGuard =>
        _rtxGuardActive
        && TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices?.Contains(
            RtxGuard.DisplayContainerService, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>True when any service the guard keeps off is running again.</summary>
    private bool GuardServiceIsRunning()
    {
        if (RtxGuard.AnyRunning(RtxGuard.PollingServices)) return true;
        return CanStopDisplayContainerForGuard()
            && RtxGuard.AnyRunning([RtxGuard.DisplayContainerService]);
    }

    /// <summary>
    /// Stops NVIDIA's background services (including the Display Container), but only while the screen is on Intel
    /// and no GPU switch is settling. The Display Container is left running until DDS state is known, and is
    /// started again before GPU switches or when the RTX drives the screen.
    /// </summary>
    private void TryStopGuardServices()
    {
        if (ScreenOnRtx() || GpuSwitchUnsettled() || DeferBackgroundNvidiaAccess()) return; // tried again on the next tick
        var targets = CanStopDisplayContainerForGuard()
            ? RtxGuard.GuardedServices
            : RtxGuard.PollingServices;
        var stopped = RtxGuard.StopServices(targets);
        _rtxGuardServicesPending = false;
        try { DisableNvidiaAudioForGuard(); }
        catch (Exception ex) { AppLogger.Error("[RTX Guard] audio: " + ex.Message); }
        if (stopped.Count == 0) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardStoppedServices ??= new();
            foreach (string name in stopped)
                if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        });
    }

    /// <summary>
    /// After a crash a previous run may have left the Display Container stopped while this process hasn't read the
    /// DDS state yet. Start it once for startup discovery; the guard stops it again once the state is known.
    /// </summary>
    private void ResumeDisplayContainerForDiscoveryLocked()
    {
        if (_lastDdsStatus is not null) return;
        if (TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices?.Contains(
                RtxGuard.DisplayContainerService, StringComparer.OrdinalIgnoreCase) != true) return;
        bool running = RtxGuard.AnyRunning([RtxGuard.DisplayContainerService])
            || RtxGuard.StartAndWait(RtxGuard.DisplayContainerService, TimeSpan.FromSeconds(15));
        if (!running) return;
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices?.RemoveAll(name =>
            name.Equals(RtxGuard.DisplayContainerService, StringComparison.OrdinalIgnoreCase)));
        AppLogger.Log("[RTX Guard] Started the NVIDIA Display Container for startup GPU discovery.");
    }

    /// <summary>
    /// When the RTX starts driving the screen while the display container is still recorded as stopped, start it
    /// (NVIDIA's display switching needs it); the guard stops it again after the screen returns to Intel.
    /// </summary>
    private void EnsureDisplayContainerForScreenOnRtxLocked()
    {
        if (TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices?.Contains(
                RtxGuard.DisplayContainerService, StringComparer.OrdinalIgnoreCase) != true) return;
        bool running = RtxGuard.AnyRunning([RtxGuard.DisplayContainerService])
            || RtxGuard.StartAndWait(RtxGuard.DisplayContainerService, TimeSpan.FromSeconds(15));
        if (!running) return;
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices?.RemoveAll(name =>
            name.Equals(RtxGuard.DisplayContainerService, StringComparison.OrdinalIgnoreCase)));
        AppLogger.Log("[RTX Guard] NVIDIA Display Container started for the RTX-driven screen.");
    }

    private void StopRtxGuardLocked()
    {
        _rtxGuardActive = false;
        _rtxGuardServicesPending = false;
        var services = TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices?.ToList() ?? new List<string>();
        if (services.Count > 0)
        {
            var failed = RtxGuard.StartServices(services); // stays recorded: tried again at the next mode change or start
            TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices = failed.Count > 0 ? failed : null);
        }
    }

    private void UpdateRtxGuardTimerLocked()
    {
        if (_rtxGuardActive)
        {
            _rtxGuardTimer ??= new Timer(_ => RtxGuardTick(), null, Timeout.Infinite, Timeout.Infinite);
            _rtxGuardTimer.Change(CurrentRtxGuardInterval, CurrentRtxGuardInterval);
        }
        else
        {
            _rtxGuardTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    // ---- The RTX's HDMI/DisplayPort audio ----
    // It shares the RTX's power switch, and Windows' audio system touches it whenever it lists audio outputs or an app
    // starts sound, waking the whole RTX each time. While guarded with the screen on Intel, PreySense turns it off;
    // only sound through a monitor wired to the RTX is lost.

    private void DisableNvidiaAudioForGuard()
    {
        if (TuningStore.GetCurrent().Tuning.RtxGuardDisabledAudio) return;
        if (RtxGuard.IsNvidiaAudioDisabled() != false) return; // none, or the user turned it off: leave it alone
        if (!RtxGuard.SetNvidiaAudioEnabled(false)) return;
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardDisabledAudio = true);
    }

    private void RestoreNvidiaAudioForGuard()
    {
        if (!TuningStore.GetCurrent().Tuning.RtxGuardDisabledAudio) return;
        if (!RtxGuard.SetNvidiaAudioEnabled(true))
        {
            AppLogger.Error("[RTX Guard] Audio restoration pending. Will retry on the next transition.");
            return;
        }
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardDisabledAudio = false);
    }

    // ---- GPU mode switches ----

    /// <summary>
    /// NVIDIA's display switching API needs its services. Before a GPU mode switch, starts the ones the guard stopped
    /// (and the Display Container); returns true when the guard should stop them again afterwards.
    /// </summary>
    internal bool ResumeNvidiaServicesForSwitch()
    {
        if (!RtxGuardEnabledHere) return false;
        Interlocked.Exchange(ref _gpuSwitchSettlesAtTicks, (DateTime.UtcNow + TimeSpan.FromMinutes(2)).Ticks);
        var stopped = TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices;
        if (!_rtxGuardActive && stopped is not { Count: > 0 }) return false;
        var started = (stopped ?? new List<string>()).Append(RtxGuard.DisplayContainerService)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => RtxGuard.StartAndWait(name, TimeSpan.FromSeconds(15)))
            .ToList();
        if (started.Count == 0) return _rtxGuardActive;
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices?.RemoveAll(name =>
            started.Contains(name, StringComparer.OrdinalIgnoreCase)));
        Thread.Sleep(3000); // let NVIDIA's API come up
        return true;
    }

    /// <summary>After a GPU mode switch: once it settles, the guard stops the services again (if the screen is on Intel).</summary>
    internal void PauseNvidiaServicesAfterSwitch(bool resumed)
    {
        if (!RtxGuardEnabledHere) return;
        Interlocked.Exchange(ref _gpuSwitchSettlesAtTicks, (DateTime.UtcNow + RtxGuardSwitchSettle).Ticks);
        if (!resumed) return;
        lock (_rtxGuardGate)
            if (_rtxGuardActive) _rtxGuardServicesPending = true; // the tick stops them once the switch has settled
    }

    /// <summary>At quit: give NVIDIA's services, the audio controller and the user's High performance choices back.</summary>
    private void StopRtxGuardForExit()
    {
        if (!RtxGuardEnabledHere) return;
        _guardExiting = true;
        Interlocked.Increment(ref _moveOffRtxFollowUp);
        // Runs on the UI thread at quit: never wait long for a guard change still in progress.
        bool locked = false;
        try
        {
            Monitor.TryEnter(_rtxGuardGate, ExitLockTimeout, ref locked);
            if (!locked)
            {
                // Never mutate/restore guard state concurrently with a running apply: the persisted ownership
                // stays in preysense.json so the next start can clean it up.
                AppLogger.Error("[RTX Guard] exit cleanup skipped: a guard change is still running.");
                return;
            }
            _rtxGuardTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _rtxGuardTimer?.Dispose();
            _rtxGuardTimer = null;
            _rtxGuardActive = false;
            StopLaunchWatcher();
            SyncMovedAppPreferences(false);
            var services = TuningStore.GetCurrent().Tuning.RtxGuardStoppedServices?.ToList();
            if (services is { Count: > 0 })
            {
                var failed = RtxGuard.StartServices(services); // Start() only sends the request: quick
                TuningStore.Update(cfg => cfg.Tuning.RtxGuardStoppedServices = failed.Count > 0 ? failed : null);
            }
            RestoreNvidiaAudioForGuard();
            _highPerformanceOverridden = false;
            RestoreHighPerformanceApps();
            RestoreNvidiaPreferredGpu(); // Battery Max sets it again at the next start
            _vulkanHidden = false;
            try { RestoreVulkanDriver(); }
            catch (Exception ex) { AppLogger.Error("[RTX Guard] Vulkan driver filter at exit: " + ex.Message); }
        }
        catch (Exception ex) { AppLogger.Error("[RTX Guard] exit: " + ex.Message); }
        finally { if (locked) Monitor.Exit(_rtxGuardGate); }
    }

    /// <summary>Every 2 s while guarded: reads Windows' cached RTX power state; looks further only when it is awake.</summary>
    private void RtxGuardTick()
    {
        if (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0) return;
        try
        {
            if (!_rtxGuardActive || _guardExiting || _disposed || GpuSwitchUnsettled() || DeferBackgroundNvidiaAccess()) return;

            // Follow the screen: apps go back to their own choice while the RTX drives it, and come back to Intel after.
            bool keepOnIntel = !ScreenOnRtx();
            if (keepOnIntel != _keptAppsOnIntel)
                lock (_rtxGuardGate)
                    if (_rtxGuardActive)
                    {
                        SyncAppsOnIntelLocked(keepOnIntel);
                        // NVIDIA's preferred GPU follows the screen: hand it back when the RTX drives it, and
                        // set Integrated again when Battery Max returns to an Intel-driven screen.
                        if (!keepOnIntel)
                            RestoreNvidiaPreferredGpu();
                        else if (ActivePowerMode == ProfileManager.BatteryMax
                                 && TuningStore.GetCurrent().Tuning.RtxGuardNvidiaPreferredGpu is null)
                            SetNvidiaPreferredGpuToIntegrated();
                    }
            if (!keepOnIntel)
            {
                lock (_rtxGuardGate)
                    if (_rtxGuardActive) EnsureDisplayContainerForScreenOnRtxLocked();
                _guardAwaitingSleep = false;
                _rtxGuardSawAsleep = false;
                return; // the RTX is meant to be awake: nothing to watch
            }

            if (_rtxGuardServicesPending)
                lock (_rtxGuardGate)
                    if (_rtxGuardActive && _rtxGuardServicesPending) TryStopGuardServices();

            // Services that restarted themselves (recovery settings, NVIDIA's updater) go again, whether the RTX is
            // awake or asleep. Keeping this before the awake check also stops the Display Container once startup GPU
            // discovery has made the DDS state known.
            if (!_rtxGuardServicesPending && GuardServiceIsRunning())
                lock (_rtxGuardGate)
                    if (_rtxGuardActive) TryStopGuardServices();

            // Windows' record decides whether the RTX is on (D0), not the EC: the EC's flag also reads off in NVIDIA's
            // light sleep (GC6), while Windows still has the RTX on and programs can still hold it. Neither read touches the RTX.
            bool? ecPowered = RtxPowerSensor.ReadPowered();
            NoteEcRtxPower(ecPowered);
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            bool awake = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") == 1;
            if (_guardAwaitingSleep && (!awake || DateTime.UtcNow - _rtxGuardLastLook >= RtxGuardLookInterval))
            {
                if (RtxFullyOff())
                {
                    AppLogger.Info("[RTX Guard] RTX power-down detected after graphics worker reset.");
                    _guardAwaitingSleep = false;
                }
                else if (DateTime.UtcNow - _rtxGuardLastLook >= RtxGuardLookInterval)
                {
                    AppLogger.Info("[RTX Guard] Power-down unconfirmed after graphics worker reset.");
                    _guardAwaitingSleep = false;
                }
            }
            if (!awake)
            {
                _rtxGuardSawAsleep = true; // asleep or off: nothing to do
                if (ecPowered == true) NotePoweredWhileAsleep();
                return;
            }
            _ecPoweredWhileAsleepLogged = false;
            bool justWoke = _rtxGuardSawAsleep;
            _rtxGuardSawAsleep = false;
            if (!justWoke && DateTime.UtcNow - _rtxGuardLastLook < RtxGuardLookInterval) return;
            if (justWoke) Thread.Sleep(1000); // let the app that woke it get going, so it shows up in the counters
            _rtxGuardLastLook = DateTime.UtcNow;

            // Re-read every time: the RTX gets a new adapter ID whenever it is restarted.
            var luids = RtxGuard.NvidiaAdapterLuids();
            if (luids.Count == 0) return;
            var pids = RtxGuard.ProcessesOnAdapters(luids);
            if (DeferBackgroundNvidiaAccess()) return;
            if (justWoke) NoteRtxWake(pids);
            if (pids is null || pids.Count == 0) return;
            if (!_rtxGuardActive || _disposed || GpuSwitchUnsettled() || ScreenOnRtx()) return;
            lock (_rtxGuardGate)
            {
                if (!_rtxGuardActive || _keptAppsOnIntel != true || _disposed || GpuSwitchUnsettled()) return;
                MoveAppsToIntegrated(pids);
            }
            if (IsFullScreenAppRunning() || RtxFullyOff()) return;

            // Bound retries across short sleep/wake cycles, even when a worker respawns on the RTX.
            long now = Environment.TickCount64;
            if (_guardRetryWindow == 0 || now - _guardRetryWindow >= TimeSpan.FromMinutes(10).TotalMilliseconds)
            {
                _guardWorkerTries.Clear();
                _guardRetryWindow = now;
            }
            var workers = ReadHolders(pids).Where(h => h.IsChromiumGpu && !IsWindowsProgram(h)
                && h.Entry is not null && h.Path is not null
                && (IsMovableApp(h.Entry, WindowsDir) || ShouldPinPackageExecutable(h.Path, h.Entry, WindowsDir))
                && ShouldRestartFor(h, toRtx: false));
            if (!_rtxGuardActive || _disposed || GpuSwitchUnsettled() || ScreenOnRtx()) return;
            var reset = ResetGraphicsWorkers(workers, _guardWorkerTries, automatic: true);
            if (reset.Count > 0)
            {
                _guardAwaitingSleep = true;
                AppLogger.Info($"[RTX Guard] Reset graphics workers for {string.Join(", ", reset)}. Checking power on the next tick.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX Guard] " + ex.Message);
        }
        finally { Interlocked.Exchange(ref _rtxGuardChecking, 0); }
    }

    // ---- RTX power, from the EC ----

    /// <summary>Logs each time the RTX powers on or off (EC flag), with how long it was in the other state.</summary>
    private void NoteEcRtxPower(bool? powered)
    {
        if (powered is not bool now || now == _ecRtxPowered) return;
        var at = DateTime.UtcNow;
        if (_ecRtxPowered is not null)
            AppLogger.Log($"[RTX Guard] RTX powered {(now ? "on" : "off")} (was {(now ? "off" : "on")} for {FormatSpan(at - _ecRtxSince)}).");
        _ecRtxPowered = now;
        _ecRtxSince = at;
    }

    /// <summary>
    /// The EC has the RTX powered while Windows has it asleep: no app is drawing on it, so something else keeps its
    /// power on (a service, its HDMI audio). Logged once per stretch; stopped services that came back go again.
    /// </summary>
    private void NotePoweredWhileAsleep()
    {
        if (_ecPoweredWhileAsleepLogged || DateTime.UtcNow - _ecRtxSince < TimeSpan.FromSeconds(60)) return;
        _ecPoweredWhileAsleepLogged = true;
        var running = RtxGuard.GuardedServices.Where(s => RtxGuard.AnyRunning(new[] { s })).ToList();
        AppLogger.Log("[RTX Guard] RTX has had power for over a minute while Windows has it asleep"
            + (running.Count > 0 ? $"; running: {string.Join(", ", running)}." : "; no app is using it."));
        if (running.Count > 0)
            lock (_rtxGuardGate)
                if (_rtxGuardActive) TryStopGuardServices();
    }

    /// <summary>Right after a wake: which programs are on the RTX (including ones the guard leaves alone).</summary>
    private void NoteRtxWake(IEnumerable<int>? pids)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int pid in pids ?? Enumerable.Empty<int>())
        {
            try { using var p = Process.GetProcessById(pid); if (p.Id != Environment.ProcessId) names.Add(p.ProcessName); }
            catch { } // already gone
        }
        AppLogger.Info(names.Count > 0
            ? $"[RTX Guard] RTX woke; on it: {string.Join(", ", names)}."
            : "[RTX Guard] RTX woke; no program is using it now.");
        RecordRtxWake(DateTime.Now, names.ToList());
    }

    private static string FormatSpan(TimeSpan span) =>
        span.TotalMinutes >= 60 ? $"{(int)span.TotalHours} h {span.Minutes} min"
        : span.TotalSeconds >= 60 ? $"{(int)span.TotalMinutes} min {span.Seconds} s"
        : $"{Math.Max(1, (int)span.TotalSeconds)} s";

    // ---- Moving the apps found on the RTX ----

    /// <summary>
    /// Moves the apps behind these processes to Power saving. Returns what moved and what was left alone. With
    /// <paramref name="overrideHighPerformance"/> (the Move off RTX button) apps set to High performance are switched
    /// too, even while RTX Guard isn't overriding them.
    /// </summary>
    private (List<string> Moved, List<string> LeftAlone) MoveAppsToIntegrated(IEnumerable<int> pids, bool overrideHighPerformance = false)
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var caught = new List<string>();
        foreach (int pid in pids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId || process.SessionId != EnvironmentSessionId) continue;
                if (ImagePath(pid) is not string path) continue;
                string entry = AppEntryFor(process, path, windowsDir);
                // A packaged child can have a separate executable even when it shares the parent's app ID.
                if (ShouldPinPackageExecutable(path, entry, windowsDir) && !caught.Contains(path, StringComparer.OrdinalIgnoreCase))
                    caught.Add(path);
                if (IsMovableApp(entry, windowsDir) && !caught.Contains(entry, StringComparer.OrdinalIgnoreCase))
                    caught.Add(entry);
            }
            catch { } // protected or already gone
        }
        var moved = new List<string>();
        var leftAlone = new List<string>();
        if (caught.Count == 0) return (moved, leftAlone);

        foreach (string entry in caught)
        {
            if (RtxGuard.SetPowerSaving(entry))
            {
                moved.Add(entry);
                AppLogger.Log($"[RTX Guard] {ShortAppName(entry)} was on the RTX; set to Power saving.");
            }
            // It had a choice of its own: switched only if that was High performance and the guard is on.
            else if (TryOverrideCaughtApp(entry, overrideHighPerformance)) moved.Add(entry);
            else leftAlone.Add(entry);
        }
        // Apps often draw through helper programs (a launcher's browser, Chromium's GPU process). Running programs
        // from the same install folder go with the one that was caught, so the whole app moves at once.
        foreach (string helper in RunningHelpersOf(caught, windowsDir))
        {
            if (moved.Contains(helper, StringComparer.OrdinalIgnoreCase) || !RtxGuard.SetPowerSaving(helper)) continue;
            moved.Add(helper);
            AppLogger.Log($"[RTX Guard] {Path.GetFileName(helper)} belongs to the same app; set to Power saving.");
        }
        if (moved.Count == 0) return (moved, leftAlone);
        _movedAppsApplied = true;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardMovedApps ??= new();
            foreach (string entry in moved)
                if (!list.Contains(entry, StringComparer.OrdinalIgnoreCase)) list.Add(entry);
        });
        string message = LocalizationService.Format("RTX_Guard_Moved_Apps", string.Join(", ", moved.Select(ShortAppName).Distinct()));
        _dispatcher.BeginInvoke(() => DiagnosticMessage = message);
        return (moved, leftAlone);
    }

    /// <summary>
    /// What an app is moved under. A Store app or one of Windows' own packaged apps goes under its app ID: Windows
    /// keeps their graphics choice there, and a Store app's WindowsApps folder changes with each update.
    /// </summary>
    internal static string AppEntryFor(Process process, string path, string windowsDir) =>
        (path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
        && RtxGuard.PackagedAppId(process) is string appId ? appId : path;

    internal static bool ShouldPinPackageExecutable(string path, string entry, string windowsDir) =>
        path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase)
        && (entry == path || IsMovableApp(entry, windowsDir))
        && !ProtectedWindowsPrograms.Contains(Path.GetFileNameWithoutExtension(path))
        && !path.Contains("\\NVIDIACorp.", StringComparison.OrdinalIgnoreCase)
        && !ProtectedWindowsPackages.Any(prefix => path.Contains("\\" + prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds (or takes back) the Power saving choices PreySense made, keeping the list for next time.</summary>
    private void SyncMovedAppPreferences(bool apply)
    {
        if (_movedAppsApplied == apply) return;
        _movedAppsApplied = apply;
        var tuning = TuningStore.GetCurrent().Tuning;
        var apps = (tuning.RtxGuardMovedApps ?? new()).ToList();
        foreach (string entry in apps)
        {
            if (apply) RtxGuard.SetPowerSaving(entry);
            else if (tuning.RtxGuardOverriddenApps?.ContainsKey(entry) != true)
                RtxGuard.RemovePowerSaving(entry);
        }
        if (apps.Count > 0)
            AppLogger.Log($"[RTX Guard] {(apply ? "Re-applied" : "Took back")} Power saving for {apps.Count} app(s).");
    }

    internal IReadOnlyList<string> RtxGuardMovedApps =>
        (TuningStore.GetCurrent().Tuning.RtxGuardMovedApps ?? new()).ToList();

    /// <summary>Gives every app the guard moved its own graphics choice back and forgets them.</summary>
    internal int UndoRtxGuardMovedApps()
    {
        var apps = RtxGuardMovedApps;
        var overrides = TuningStore.GetCurrent().Tuning.RtxGuardOverriddenApps;
        foreach (string entry in apps)
            if (overrides?.ContainsKey(entry) != true) RtxGuard.RemovePowerSaving(entry);
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardMovedApps = null);
        return apps.Count;
    }

    // ---- "High performance" apps ----
    // Apps set to "High performance" in Windows' graphics settings call the RTX every time they start, and Windows'
    // per-app choice beats NVIDIA's global setting. While guarded, those apps are switched to Power saving up front;
    // the user's choices come back when the guard ends, when PreySense quits, or at the next start after a crash.

    private void SyncHighPerformanceOverrides(bool apply)
    {
        if (_highPerformanceOverridden == apply &&
            (apply || TuningStore.GetCurrent().Tuning.RtxGuardOverriddenApps is not { Count: > 0 })) return;
        _highPerformanceOverridden = apply;
        if (apply) OverrideHighPerformanceApps();
        else RestoreHighPerformanceApps();
    }

    private void OverrideHighPerformanceApps()
    {
        var done = RtxGuard.HighPerformanceApps().Where(app => RtxGuard.OverrideToPowerSaving(app.Key, app.Value)).ToList();
        if (done.Count == 0) return;
        RecordOverrides(done);
        AppLogger.Log($"[RTX Guard] Switched {done.Count} High performance app(s) to Power saving: "
            + string.Join(", ", done.Select(app => ShortAppName(app.Key))));
    }

    /// <summary>
    /// An app caught on the RTX already had a choice of its own: switch it too if that is High performance. While the
    /// guard is overriding, the user's choice comes back when the guard ends. After a <paramref name="force"/>d switch (the
    /// Move off RTX button) it comes back with Move to RTX, or when PreySense quits or starts.
    /// </summary>
    private bool TryOverrideCaughtApp(string entry, bool force = false)
    {
        bool guardOverriding = _highPerformanceOverridden == true;
        if (!guardOverriding && !force) return false;
        if (!RtxGuard.HighPerformanceApps().TryGetValue(entry, out string? original)) return false;
        if (!RtxGuard.OverrideToPowerSaving(entry, original)) return false;
        RecordOverrides([new KeyValuePair<string, string>(entry, original)]);
        AppLogger.Log($"[RTX Guard] {ShortAppName(entry)} was set to High performance; switched to Power saving"
            + (guardOverriding ? "." : " (Move off RTX)."));
        return true;
    }

    private void RecordOverrides(IEnumerable<KeyValuePair<string, string>> overridden) =>
        TuningStore.Update(cfg =>
        {
            var map = cfg.Tuning.RtxGuardOverriddenApps ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (var app in overridden)
                map.TryAdd(app.Key, app.Value); // keep the first original if it was recorded before a crash
        });

    private void RestoreHighPerformanceApps()
    {
        var map = TuningStore.GetCurrent().Tuning.RtxGuardOverriddenApps;
        if (map is not { Count: > 0 }) return;
        var restored = map.Where(app => RtxGuard.RestoreOverride(app.Key, app.Value)).ToList();
        TuningStore.Update(cfg =>
        {
            var pending = cfg.Tuning.RtxGuardOverriddenApps;
            if (pending is null) return;
            foreach (var app in restored)
                if (pending.TryGetValue(app.Key, out var original) && original == app.Value)
                    pending.Remove(app.Key);
            if (pending.Count == 0) cfg.Tuning.RtxGuardOverriddenApps = null;
        });
        AppLogger.Log($"[RTX Guard] Reconciled {restored.Count} High performance choice(s).");
    }

    // ---- Which apps may be moved ----

    /// <summary>
    /// Windows' own programs that are never moved: the desktop, taskbar, Start, sign-in and the background pieces
    /// every app shares.
    /// </summary>
    private static readonly HashSet<string> ProtectedWindowsPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "dwm", "csrss", "smss", "wininit", "winlogon", "services", "lsass", "svchost", "fontdrvhost", "sihost",
        "ctfmon", "explorer", "ApplicationFrameHost", "ShellExperienceHost", "StartMenuExperienceHost", "ShellHost",
        "SearchHost", "SearchApp", "TextInputHost", "LockApp", "LogonUI", "RuntimeBroker", "dllhost", "conhost",
        "taskhostw", "audiodg", "WmiPrvSE", "consent", "smartscreen", "backgroundTaskHost", "WUDFHost", "spoolsv",
        "SearchIndexer", "SearchProtocolHost", "SearchFilterHost", "MsMpEng", "SecurityHealthService",
        "SecurityHealthSystray", "SecurityHealthHost", "rundll32", "dasHost", "UserOOBEBroker", "SystemSettingsBroker",
        "CompPkgSrv", "WidgetService", "CrossDeviceResume", "LsaIso", "Registry", "MemCompression",
        "SgrmBroker", "NisSrv", "PreySense",
    };

    /// <summary>Windows' own packaged shell pieces (app ID prefixes) that are never moved.</summary>
    private static readonly string[] ProtectedWindowsPackages =
    [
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
    ];

    /// <summary>
    /// Apps that can be moved: user programs and Windows' own apps (Settings, Photos, Task Manager, …), but not the
    /// Windows pieces the desktop runs on, NVIDIA's programs or PreySense.
    /// </summary>
    internal static bool IsMovableApp(string? path, string windowsDir)
    {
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
            if (inWindows.StartsWith("SystemApps\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (inWindows.Contains("\\DriverStore\\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>Running programs (other than the caught ones) whose file is inside a caught app's install folder.</summary>
    private static List<string> RunningHelpersOf(IReadOnlyCollection<string> caught, string windowsDir)
    {
        // Windows' own folders hold unrelated programs, so a Windows app (Task Manager) takes no helpers along.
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
                string? path;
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
        [
            "Program Files", "Program Files (x86)", "ProgramData", "Users", "AppData", "Local", "Roaming",
            "LocalLow", "Programs", "Desktop", "Downloads", "Documents", "bin", "Games", "Apps",
        ];
        if (broad.Contains(last, StringComparer.OrdinalIgnoreCase)) return null;
        if (parts.Length == 3 && parts[1].Equals("Users", StringComparison.OrdinalIgnoreCase)) return null; // C:\Users\name
        return dir + "\\";
    }

    /// <summary>A program's name, or a Store app's ("Microsoft.YourPhone_8wekyb3d8bbwe!App" → "YourPhone").</summary>
    internal static string ShortAppName(string entry)
    {
        if (entry.Contains('\\')) return Path.GetFileNameWithoutExtension(entry);
        if (entry.StartsWith("windows.immersivecontrolpanel_", StringComparison.OrdinalIgnoreCase)) return "Settings";
        string package = entry.Split('!')[0];
        int underscore = package.IndexOf('_');
        if (underscore > 0) package = package[..underscore];
        return package[(package.LastIndexOf('.') + 1)..];
    }
}
