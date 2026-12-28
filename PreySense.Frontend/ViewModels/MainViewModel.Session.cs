using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PreySense.Core.Driver;
using PreySense.Core.Hardware;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Helpers;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels
{
    public partial class MainViewModel
    {
        private bool _isRestoringSession;
        private readonly TaskCompletionSource _applicationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void NotifyApplicationReady() => _applicationReady.TrySetResult();

        private void LoadSessionPreferences(PreySense.Core.Configuration.PreySenseConfig? initialConfig = null)
        {
            try
            {
                var cfg = initialConfig ?? PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent();

                _suppressPowerProfile = true;
                IsAutoRefreshRateEnabled = cfg.Display.AutoRefreshRate;
                IsBatteryLimitEnabled = cfg.Battery.ChargeLimitEnabled;
                BatteryLimitPercent = IsBatteryLimitEnabled ? 80 : 100;
                _usbChargingCutoffPercent = cfg.Battery.UsbPowerOffChargingCutoffPercent;

                if (ProfileManager.IsSupportedMode(cfg.Session.AcPowerMode))
                    AcPowerModeIndex = ProfileManager.SourceProfileIndex(cfg.Session.AcPowerMode);
                BatteryPowerModeIndex = ProfileManager.IsSupportedMode(cfg.Session.BatteryPowerMode)
                    ? ProfileManager.SourceProfileIndex(cfg.Session.BatteryPowerMode)
                    : ProfileManager.SourceProfileIndex(ProfileManager.DefaultBatterySourceMode);

                // Start from the current source preference, never the previous session's mode.
                try
                {
                    var source = _hw.GetPowerSource();
                    if (source != PowerSourceKind.Unknown)
                    {
                        UpdatePowerSourceState(source);
                        ActivePowerMode = SourceModeFor(source);
                        UpdateModeName(ActivePowerMode);
                    }
                }
                catch (Exception ex) { AppLogger.Log($"Startup power source unavailable: {ex.Message}"); }

                _suppressPowerProfile = false;
            }
            catch (Exception ex)
            {
                _suppressPowerProfile = false;
                AppLogger.Log($"LoadSessionPreferences: {ex.Message}");
            }
        }

        private readonly object _sessionPersistGate = new();
        private Task _sessionPersistChain = Task.CompletedTask;
        private bool _sessionPersistenceClosed;

        public void PersistSessionSettings(bool includeLighting = false)
        {
            if (_disposed || _isRestoringSession)
                return;

            PersistSessionSettingsSnapshot(
                ActivePowerMode,
                IsAutoRefreshRateEnabled,
                IsBatteryLimitEnabled,
                ProfileManager.SourceProfileMode(AcPowerModeIndex),
                ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex));

            if (includeLighting)
                SaveLightingSettings();
        }

        internal void QueuePersistSessionSettings(bool includeLighting = false)
        {
            if (_disposed || _isRestoringSession)
                return;

            byte activeMode = ActivePowerMode;
            bool autoRefresh = IsAutoRefreshRateEnabled;
            bool batteryLimit = IsBatteryLimitEnabled;
            byte acMode = ProfileManager.SourceProfileMode(AcPowerModeIndex);
            byte batteryMode = ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex);

            lock (_sessionPersistGate)
            {
                if (_sessionPersistenceClosed)
                    return;
                _sessionPersistChain = _sessionPersistChain.ContinueWith(
                    _ => PersistSessionSettingsSnapshot(activeMode, autoRefresh, batteryLimit, acMode, batteryMode),
                    System.Threading.CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }

            if (includeLighting)
                SaveLightingSettings();
        }

        internal void DrainSessionPersistence()
        {
            Task pending;
            lock (_sessionPersistGate)
                pending = _sessionPersistChain;
            try { pending.GetAwaiter().GetResult(); }
            catch { }
        }

        private void PersistFinalSessionSettings()
        {
            lock (_sessionPersistGate)
                _sessionPersistenceClosed = true;
            DrainSessionPersistence();
            PersistSessionSettings(includeLighting: false);
        }

        private static void PersistSessionSettingsSnapshot(
            byte activePowerMode,
            bool autoRefreshRate,
            bool batteryChargeLimitEnabled,
            byte acPowerMode,
            byte batteryPowerMode)
        {
            try
            {
                PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg =>
                {
                    cfg.Session.ActivePowerMode = activePowerMode;
                    cfg.Display.AutoRefreshRate = autoRefreshRate;
                    cfg.Battery.ChargeLimitEnabled = batteryChargeLimitEnabled;
                    cfg.Session.AcPowerMode = acPowerMode;
                    cfg.Session.BatteryPowerMode = batteryPowerMode;
                });
            }
            catch (Exception ex)
            {
                AppLogger.Log($"PersistSessionSettings: {ex.Message}");
            }
        }


        private async Task InitializeSessionAsync()
        {
            await _applicationReady.Task;
            if (_disposed) return;
            await RestoreSessionSettingsAsync("startup");
            if (_disposed) return;
            _ = ApplyStartupLightingAsync();
            int batteryLimit = IsBatteryLimitEnabled ? 1 : 0;

            await Task.Run(() =>
            {
                try { batteryLimit = _hw.GetBatteryChargeLimit(); } catch { }
            });

            if (_disposed)
                return;

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                    return;

                IsBatteryLimitEnabled = batteryLimit == 1;
            });
        }

        public async Task RestoreSessionSettingsAsync(string reason)
        {
            bool isResume = string.Equals(reason, "resume", StringComparison.OrdinalIgnoreCase);
            int generation = Volatile.Read(ref _sleepGeneration);
            bool Superseded() => _disposed || _modeSwitchStopping ||
                (isResume && generation != Volatile.Read(ref _sleepGeneration));
            bool gateHeld = false;
            try
            {
                if (Superseded()) return;
                if (!await TryEnterModeSwitchGateAsync()) return;
                gateHeld = true;
                if (Superseded()) return;
                _isRestoringSession = true;
                if (isResume)
                {
                    await Task.Run(ReconcileFanOwnershipAfterResume);
                    if (Superseded()) return;
                }

                // Restore per-P-core turbo limits only after fans have been reconciled.
                if (_hw is ProductionHardwareService production)
                    await production.ReconcileAdvancedCpuTuningAsync();
                if (Superseded()) return;
                if (isResume)
                {
                    try
                    {
                        var resumedSource = await Task.Run(_hw.GetPowerSource);
                        if (Superseded()) return;
                        UpdatePowerSourceState(resumedSource);
                    }
                    catch (Exception ex) { AppLogger.Error($"Could not read power source after resume: {ex.Message}"); }
                    if (Superseded()) return;
                    RefreshSupportedPowerModes();
                    InvalidateAdapterPowerLimitProbe();
                }

                AppLogger.Log($"Restoring PreySense session settings ({reason}).");
                byte mode = ActivePowerMode;
                PowerSourceKind source = PowerSourceKind.Unknown;
                string restoreWarning = string.Empty;
                await EnsureFanCapabilitiesProbedAsync();
                if (Superseded()) return;
                await Task.Run(() =>
                {
                    if (Superseded()) return;
                    try
                    {
                        source = _hw.GetPowerSource();
                    }
                    catch
                    {
                    }

                    if (Superseded()) return;
                    if (source == PowerSourceKind.Unknown)
                    {
                        restoreWarning = "Power source: —. Source-specific settings were not applied.";
                        if (_hw.TryGetPowerMode(out byte currentMode)) mode = currentMode;
                        _hw.ReconcileCpuThermalLimit();
                        return;
                    }
                    mode = SourceModeFor(source);

                    bool isStartup = string.Equals(reason, "startup", StringComparison.OrdinalIgnoreCase);
                    restoreWarning = ApplyPersistedHardwareSettings(mode, applyKbdTimeout: isStartup);
                    if (Superseded()) return;
                    CheckChargeLimitInFirmware(isStartup ? "start" : reason);
                    if (_hw.TryGetPowerMode(out byte confirmedMode)) mode = confirmedMode;
                });

                if (Superseded()) return;
                if (!string.Equals(reason, "startup", StringComparison.OrdinalIgnoreCase))
                {
                    // The restored palette must resolve against the confirmed mode before any LED writes.
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (!Superseded()) ActivePowerMode = mode;
                    });
                    if (Superseded()) return;
                    await ApplySavedLightingAsync();
                    if (!Superseded() && source != PowerSourceKind.Unknown)
                        await Task.Run(() => _hw.SetKbdBacklightTimeoutSeconds(KbdTimeoutSeconds));
                }

                if (Superseded()) return;
                if (isResume && OverlayBridge.ShouldRun)
                    await _dispatcher.InvokeAsync(OverlayBridge.StartIfNeeded);

                await _dispatcher.InvokeAsync(() =>
                {
                    if (Superseded())
                        return;
                    UpdatePowerSourceState(source);
                    ActivePowerMode = mode;
                    UpdateModeName(mode);
                    NotifyModeSelectionsChanged();
                    if (source == PowerSourceKind.Unknown) { DiagnosticMessage = restoreWarning; return; }
                    _startupProcessorPolicyApplied = true;
                    _ = ApplyStartupCpuProcessorPolicyIfCurrentAsync(mode);
                    if (RtxGuardEnabledHere)
                        _ = Task.Run(() => ApplyRtxGuardForMode(mode));
                    ScheduleHotkeyLightingRestoreAfterModeSwitch();
                    bool onAc = source == PowerSourceKind.Ac;
                    _lastAcState = onAc;
                    ApplyAutoRefreshForPower(onAc);
                    DiagnosticMessage = reason.Equals("startup", StringComparison.OrdinalIgnoreCase)
                        ? "Saved settings applied."
                        : "Saved settings reapplied after wake.";
                    if (!string.IsNullOrEmpty(restoreWarning))
                        DiagnosticMessage = "Some settings could not be restored: " + restoreWarning;
                });
            }
            catch (Exception ex)
            {
                AppLogger.Log($"RestoreSessionSettingsAsync ({reason}): {ex.Message}");
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed) DiagnosticMessage = $"Could not restore settings: {ex.Message}";
                });
            }
            finally
            {
                if (gateHeld)
                {
                    _isRestoringSession = false;
                    ExitModeSwitchGate();
                }
            }
        }

        private string ApplyPersistedHardwareSettings(byte? modeOverride = null, bool applyKbdTimeout = true)
        {
            byte mode = modeOverride ?? ActivePowerMode;
            var failures = new System.Collections.Generic.List<string>();
            var restored = RestoreSavedPowerMode(mode);
            _hw.ReconcileCpuThermalLimit();
            if (!restored.Success) failures.Add("Power profile: " + restored.Status);
            if (_hw.TryGetPowerMode(out byte confirmedMode)) mode = confirmedMode;
            int tau = TauForMode(mode);
            if (_dispatcher == null || _dispatcher.CheckAccess()) TauSeconds = tau;
            else _ = _dispatcher.BeginInvoke(() => TauSeconds = tau);
            if (!ApplyCpuBoostForMode(mode)) failures.Add("CPU boost could not be applied by Windows");
            RestoreFanMode();

            if (!_hw.SetBatteryChargeLimit(IsBatteryLimitEnabled ? 1 : 0))
                failures.Add("Battery charge limit was not confirmed");
            try { ApplyUsbChargingCutoff(_usbChargingCutoffPercent); }
            catch (Exception ex) { failures.Add(ex.Message); }
            if (applyKbdTimeout)
                _hw.SetKbdBacklightTimeoutSeconds(KbdTimeoutSeconds);
            ApplyPersistedLcdOverdrive();
            ApplyPersistedAdapterPowerLimit();
            string warning = string.Join("; ", failures);
            if (failures.Count > 0) AppLogger.Log("Settings restore partial: " + warning);
            return warning;
        }

        private enum SleepPhase { Initial, Suspended, BackgroundWake, Resumed }
        private SleepPhase _sleepPhase;
        private int _sleepGeneration;
        private bool _displayOff;
        private bool _resumePending;
        internal Task SessionResumeTask { get; private set; } = Task.CompletedTask;

        internal void OnSessionDisplayChanged(int state)
        {
            if (_disposed) return;
            if (state == 0)
                _displayOff = true;
            else if (state == 1)
            {
                _displayOff = false;
                if (_sleepPhase == SleepPhase.BackgroundWake)
                    QueueSessionResume();
            }
        }

        internal void OnSessionPowerChanged(SessionPowerEvent power)
        {
            if (_disposed || _modeSwitchStopping) return;
            if (power == SessionPowerEvent.Suspend)
            {
                if (_sleepPhase == SleepPhase.Suspended) return;
                _sleepPhase = SleepPhase.Suspended;
                _resumePending = false;
                Interlocked.Increment(ref _sleepGeneration);
                Interlocked.Increment(ref _displayReadGeneration);
                Interlocked.Increment(ref _modeLightingRestoreRevision);
                return;
            }
            if (_sleepPhase == SleepPhase.Resumed) return;
            if (power == SessionPowerEvent.ResumeAutomatic && _displayOff)
                _sleepPhase = SleepPhase.BackgroundWake;
            else
                QueueSessionResume();
        }

        private void QueueSessionResume()
        {
            _sleepPhase = SleepPhase.Resumed;
            _displayOff = false;
            _resumePending = true;
            if (!SessionResumeTask.IsCompleted) return;

            SessionResumeTask = _dispatcher.InvokeAsync(async () =>
            {
                while (_resumePending && !_disposed && !_modeSwitchStopping)
                {
                    _resumePending = false;
                    CpuUsageMonitor.InvalidateBaseline();
                    TelemetryCoordinator.InvalidateCurrentSnapshot();
                    InvalidateSoftwareCpuThermalLimitCache();
                    DisplayManager.InvalidatePrimaryDisplayGpuNameCache();
                    DeviceHelper.InvalidateDisplayDevicePowerStateCache();
                    _liveEcTables?.Clear();
                    TriggerDisplayStateRefresh();
                    await RestoreSessionSettingsAsync("resume");
                }
            }).Task.Unwrap();
        }

    }
}
