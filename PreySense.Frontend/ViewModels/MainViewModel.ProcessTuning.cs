using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using PreySense.Core.Configuration;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Per-mode Process Lasso-style background tuning. While a mode with it enabled is active, background apps (not in
/// front, no visible window) are put into Windows' Efficiency Mode, lowered to Below Normal priority and, on hybrid
/// CPUs, prefer the E-cores; newly started programs are checked shortly after they start. A mode can also keep
/// background programs closed (e.g. Phone Link and Acer AICO for Battery Max): those are closed at once, whenever
/// they start again, and on a periodic sweep, and any services they need stopped are started again when the mode
/// ends. Tuner settings are restored on another mode, on disabling it or at quit; an app gets its settings back while
/// it is in the foreground.
/// </summary>
public partial class MainViewModel
{
    private readonly object _processTuningGate = new();
    private ProcessTuner? _processTuner;
    private BackgroundProcessCloser? _backgroundCloser;
    private ManagementEventWatcher? _processTuningWatcher;
    private volatile bool _processTuningWatcherOn;
    private bool _processTuningActive;
    private ForegroundWindowEvents? _processTuningForeground;
    private System.Threading.Timer? _backgroundCloseSweep;
    private volatile bool _backgroundCloseSweepOn;

    /// <summary>How often the keep-closed rules re-check processes and services, in addition to the start watcher.</summary>
    internal const int BackgroundCloseSweepMs = 15000;

    private bool ProcessTuningEnabledHere => _hw is ProductionHardwareService && TuningConfigurationReader is null;

    internal static ProcessTuningSettings ProcessTuningSettingsFor(ModeTuningConfig profile) =>
        profile.ApplyProcessTuning
            ? new(profile.ProcessEfficiencyMode, profile.ProcessLowerPriority, profile.ProcessPreferECores)
            : default;

    /// <summary>Follows the mode: applies its background rules, or puts back what the last mode changed.</summary>
    internal void ApplyProcessTuningForMode(byte mode)
    {
        if (!ProcessTuningEnabledHere || !ProfileManager.IsSupportedMode(mode)) return;
        var tuning = (TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning;
        var profile = ProfileForMode(tuning, mode);
        var settings = ProcessTuningSettingsFor(profile);
        var closeProcesses = BackgroundProcessCloser.BuildProcesses(profile).ToList();
        var closeServices = BackgroundProcessCloser.BuildServices(profile).ToList();
        if (profile.ProcessStopAcerServices)
        {
            AddDistinct(closeProcesses, BackgroundProcessCloser.AcerOemProcessNames);
            AddDistinct(closeServices, BackgroundProcessCloser.DiscoverAcerOemServices());
        }
        bool closing = closeProcesses.Count > 0 || closeServices.Count > 0;
        lock (_processTuningGate)
        {
            if (_disposed) return;
            try
            {
                if (!settings.Any && !closing)
                {
                    StopProcessTuningLocked();
                    return;
                }

                _backgroundCloser ??= new BackgroundProcessCloser();
                _processTuningActive = true;
                _backgroundCloser.SetTargets(closeProcesses, closeServices);
                StartProcessTuningWatcherLocked();

                int changed = 0;
                if (settings.Any)
                {
                    _processTuner ??= new ProcessTuner();
                    EnsureProcessTuningForegroundHookLocked();
                    changed = _processTuner.Apply(settings);
                }
                else
                {
                    _processTuner?.RestoreAll();
                    DisposeProcessTuningForegroundHookLocked();
                }

                RestoreUnwantedStoppedServicesLocked(closeServices);
                if (closing)
                {
                    // Stop the services first so they can't start their helper processes again, then close what runs.
                    RecordStoppedServices(BackgroundProcessCloser.StopServices(closeServices));
                    int closed = _backgroundCloser.CloseRunningProcesses();
                    EnsureBackgroundCloseSweepLocked();
                    AppLogger.Log($"[Process tuning] {GetModeTitle(mode)}: tuned {changed} background app(s) "
                        + $"(efficiency mode={settings.EfficiencyMode}, lower priority={settings.LowerPriority}, E-cores={settings.PreferECores}); "
                        + $"keeping {closeProcesses.Count} app(s) closed, closed {closed} now, keeping {closeServices.Count} service(s) stopped.");
                }
                else
                {
                    StopBackgroundCloseSweepLocked();
                    AppLogger.Log($"[Process tuning] {GetModeTitle(mode)}: tuned {changed} background app(s) "
                        + $"(efficiency mode={settings.EfficiencyMode}, lower priority={settings.LowerPriority}, E-cores={settings.PreferECores}).");
                }
            }
            catch (Exception ex) { AppLogger.Error("[Process tuning] " + ex.Message); }
        }
    }

    private static void AddDistinct(List<string> target, IEnumerable<string> names)
    {
        foreach (string name in names)
            if (!target.Contains(name, StringComparer.OrdinalIgnoreCase)) target.Add(name);
    }

    private void StopProcessTuningLocked()
    {
        _processTuningActive = false;
        StopProcessTuningWatcherLocked();
        StopBackgroundCloseSweepLocked();
        DisposeProcessTuningForegroundHookLocked();
        _backgroundCloser?.SetTargets(null, null);
        try { _processTuner?.RestoreAll(); }
        catch (Exception ex) { AppLogger.Error("[Process tuning] Restore: " + ex.Message); }
        try { RestoreStoppedBackgroundServicesLocked(); }
        catch (Exception ex) { AppLogger.Error("[Process tuning] Restore services: " + ex.Message); }
    }

    /// <summary>Starts services a previous mode stopped that this mode doesn't keep stopped; returns the rest.</summary>
    private List<string> RestoreUnwantedStoppedServicesLocked(IReadOnlyList<string> keepStopped)
    {
        var recorded = TuningStore.GetCurrent().Tuning.ProcessClosedStoppedServices?.ToList();
        if (recorded is not { Count: > 0 }) return new List<string>();
        var toStart = recorded.Where(name => !keepStopped.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (toStart.Count == 0) return recorded;
        var failed = BackgroundProcessCloser.StartServices(toStart); // stays recorded and is tried again next time
        var left = recorded.Where(name => keepStopped.Contains(name, StringComparer.OrdinalIgnoreCase)
            || failed.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
        TuningStore.Update(cfg => cfg.Tuning.ProcessClosedStoppedServices = left.Count > 0 ? left : null);
        return left;
    }

    private void RestoreStoppedBackgroundServicesLocked()
    {
        var recorded = TuningStore.GetCurrent().Tuning.ProcessClosedStoppedServices?.ToList();
        if (recorded is not { Count: > 0 }) return;
        var failed = BackgroundProcessCloser.StartServices(recorded);
        TuningStore.Update(cfg => cfg.Tuning.ProcessClosedStoppedServices = failed.Count > 0 ? failed : null);
        AppLogger.Log($"[Process tuning] Started {recorded.Count - failed.Count} closed service(s) again.");
    }

    private void RecordStoppedServices(IReadOnlyCollection<string> stoppedNow)
    {
        if (stoppedNow.Count == 0) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.ProcessClosedStoppedServices ??= new();
            foreach (string name in stoppedNow)
                if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        });
    }

    private void EnsureBackgroundCloseSweepLocked()
    {
        if (_backgroundCloseSweep is not null) return;
        _backgroundCloseSweepOn = true;
        _backgroundCloseSweep = new System.Threading.Timer(_ => SweepBackgroundCloseTargets(), null,
            BackgroundCloseSweepMs, BackgroundCloseSweepMs);
    }

    private void StopBackgroundCloseSweepLocked()
    {
        _backgroundCloseSweepOn = false;
        var timer = _backgroundCloseSweep;
        _backgroundCloseSweep = null;
        timer?.Dispose();
    }

    private void SweepBackgroundCloseTargets()
    {
        lock (_processTuningGate)
        {
            if (_disposed || !_backgroundCloseSweepOn || !_processTuningActive) return;
            try
            {
                var closer = _backgroundCloser;
                if (closer is not { IsActive: true }) return;
                RecordStoppedServices(BackgroundProcessCloser.StopServices(closer.TargetServices));
                closer.CloseRunningProcesses();
            }
            catch (Exception ex) { AppLogger.Error("[Process tuning] Keep-closed check: " + ex.Message); }
        }
    }

    internal void StopProcessTuningForExit()
    {
        if (!ProcessTuningEnabledHere) return;
        bool locked = false;
        try
        {
            System.Threading.Monitor.TryEnter(_processTuningGate, ExitLockTimeout, ref locked);
            if (!locked)
            {
                AppLogger.Error("[Process tuning] exit cleanup skipped: a tune is still running.");
                return;
            }
            StopProcessTuningLocked();
        }
        catch (Exception ex) { AppLogger.Error("[Process tuning] exit: " + ex.Message); }
        finally { if (locked) System.Threading.Monitor.Exit(_processTuningGate); }
    }

    private void StartProcessTuningWatcherLocked()
    {
        if (_processTuningWatcherOn) return;
        try
        {
            var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
            watcher.EventArrived += OnProcessTuningProcessStarted;
            watcher.Start();
            _processTuningWatcher = watcher;
            _processTuningWatcherOn = true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Process tuning] Can't watch app starts: " + ex.Message);
        }
    }

    private void StopProcessTuningWatcherLocked()
    {
        _processTuningWatcherOn = false;
        var watcher = _processTuningWatcher;
        _processTuningWatcher = null;
        if (watcher is null) return;
        try
        {
            watcher.EventArrived -= OnProcessTuningProcessStarted;
            watcher.Stop();
            watcher.Dispose();
        }
        catch (Exception ex) { AppLogger.Error("[Process tuning] Stopping the watcher: " + ex.Message); }
    }

    private void OnProcessTuningProcessStarted(object sender, EventArrivedEventArgs e)
    {
        if (!_processTuningWatcherOn) return;
        try
        {
            int pid = Convert.ToInt32(e.NewEvent["ProcessID"]);
            int session = Convert.ToInt32(e.NewEvent["SessionID"]);
            int currentSession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            if (session != currentSession && session != 0) return; // background services (session 0) are tuned too
            string? processName = e.NewEvent["ProcessName"] as string;
            // Process Lasso-style keep-closed rules act immediately, without waiting for a window.
            if (_processTuningWatcherOn && _backgroundCloser is { } closer
                && closer.IsTargetProcess(processName) && closer.TryCloseStartedProcess(pid, processName))
                return;
            // At once, while the program that started it is still known: it may have inherited its E-core affinity.
            _processTuner?.OnProcessStarted(pid, Convert.ToInt32(e.NewEvent["ParentProcessID"]));
            _ = Task.Run(async () =>
            {
                try
                {
                    // Let the program create its window or set its own priority before deciding it is a background app.
                    await Task.Delay(2500);
                    if (_disposed || !_processTuningWatcherOn) return;
                    lock (_processTuningGate)
                    {
                        if (!_disposed && _processTuningActive) _processTuner?.TuneProcess(pid);
                    }
                }
                catch (Exception ex) { AppLogger.Error("[Process tuning] New app: " + ex.Message); }
            });
        }
        catch { } // already gone
    }

    private void EnsureProcessTuningForegroundHookLocked()
    {
        if (_processTuningForeground is not null || _dispatcher is null) return;
        if (_dispatcher.CheckAccess())
        {
            _processTuningForeground = new ForegroundWindowEvents(OnProcessTuningForegroundWindow);
            return;
        }
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_processTuningActive || _processTuningForeground is not null) return;
            var hook = new ForegroundWindowEvents(OnProcessTuningForegroundWindow);
            lock (_processTuningGate)
            {
                if (_disposed || !_processTuningActive || _processTuningForeground is not null)
                {
                    hook.Dispose();
                    return;
                }
                _processTuningForeground = hook;
            }
        });
    }

    private void DisposeProcessTuningForegroundHookLocked()
    {
        var hook = _processTuningForeground;
        _processTuningForeground = null;
        if (hook is null) return;
        if (_dispatcher is null || _dispatcher.CheckAccess()) hook.Dispose();
        else _dispatcher.BeginInvoke(() => hook.Dispose());
    }

    private void OnProcessTuningForegroundWindow(nint window)
    {
        if (_disposed) return;
        GetWindowThreadProcessId(window, out uint pid);
        if (pid == 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                lock (_processTuningGate)
                {
                    if (!_disposed && _processTuningActive) _processTuner?.OnForegroundChanged((int)pid, (IntPtr)window);
                }
            }
            catch (Exception ex) { AppLogger.Error("[Process tuning] Foreground change: " + ex.Message); }
        });
    }

    /// <summary>Mode settings window: saves the background rules for a mode now, and applies them if it is active.</summary>
    internal void SaveProcessTuningForModeIndex(int modeIndex, Action<ModeTuningConfig> update)
    {
        byte mode = ModeIndexToByte(modeIndex);
        var store = TuningStore;
        store.Update(cfg => update(ProfileForMode(cfg.Tuning, mode)));
        if (mode == ActivePowerMode)
            _ = Task.Run(() => ApplyProcessTuningForMode(mode));
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
}
