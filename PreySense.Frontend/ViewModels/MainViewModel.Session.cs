using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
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
        private bool _sessionHooksAttached;
        private bool _isRestoringSession;
        private readonly TaskCompletionSource _applicationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void NotifyApplicationReady() => _applicationReady.TrySetResult();

        private void AttachSessionLifecycleHooks()
        {
            if (_sessionHooksAttached)
                return;

            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            SystemEvents.SessionEnding += OnSessionEnding;
            SystemEvents.SessionEnded += OnSessionEnded;
            _sessionHooksAttached = true;
        }

        private void DetachSessionLifecycleHooks()
        {
            if (!_sessionHooksAttached)
                return;

            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.SessionEnded -= OnSessionEnded;
            _sessionHooksAttached = false;
        }

        private void LoadSessionPreferences(PreySense.Core.Configuration.PreySenseConfig? initialConfig = null)
        {
            try
            {
                var cfg = initialConfig ?? PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent();

                _suppressPowerProfile = true;
                IsAutoRefreshRateEnabled = cfg.Display.AutoRefreshRate;
                IsBatteryLimitEnabled = cfg.Battery.ChargeLimitEnabled;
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
                        // Fork: with switching off, the last mode stays (not the one chosen for this power source).
                        ActivePowerMode = !SwitchModeWithPowerSource && ProfileManager.IsSupportedMode(cfg.Session.ActivePowerMode)
                            ? cfg.Session.ActivePowerMode
                            : source == PowerSourceKind.Battery
                            ? ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex)
                            : ProfileManager.SourceProfileMode(AcPowerModeIndex);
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

        public void PersistSessionSettings(bool includeLighting = false)
        {
            if (_disposed || _isRestoringSession)
                return;

            PersistSessionSettingsSnapshot(
                (byte)ActivePowerMode,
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

            byte activeMode = (byte)ActivePowerMode;
            bool autoRefresh = IsAutoRefreshRateEnabled;
            bool batteryLimit = IsBatteryLimitEnabled;
            byte acMode = ProfileManager.SourceProfileMode(AcPowerModeIndex);
            byte batteryMode = ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex);

            lock (_sessionPersistGate)
            {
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
            // Fork: efficiency mode waits until the startup restore is done; a failed startup ends the wait too.
            try { await InitializeSessionCoreAsync(); }
            catch
            {
                try { await _dispatcher.InvokeAsync(FinishStartupWork); } catch { }
                throw;
            }
        }

        private async Task InitializeSessionCoreAsync()
        {
            await _applicationReady.Task;
            if (_disposed) return;
            await RestoreSessionSettingsAsync("startup");
            if (_disposed) return;
            var gpuStartup = EnsureDiscreteGpuEnabledAsync("startup");
            var lightingStartup = ApplyStartupLightingAsync();
            _ = Task.WhenAll(gpuStartup, lightingStartup).WaitAsync(StartupSleepHoldLimit).ContinueWith(
                _ => _dispatcher.InvokeAsync(FinishStartupWork), TaskScheduler.Default);
            await _dispatcher.InvokeAsync(InitializeGameMode);
            if (_disposed)
                return;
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

            TriggerDisplayStateRefresh();
        }

        public async Task RestoreSessionSettingsAsync(string reason)
        {
            if (_disposed)
                return;

            bool gateHeld = false;
            try
            {
                if (!await TryEnterModeSwitchGateAsync()) return;
                gateHeld = true;
                _isRestoringSession = true;
                AppLogger.Log($"Restoring PreySense session settings ({reason}).");
                byte mode = ActivePowerMode;
                PowerSourceKind source = PowerSourceKind.Unknown;
                string restoreWarning = string.Empty;
                await Task.Run(() =>
                {
                    try
                    {
                        source = _hw.GetPowerSource();
                    }
                    catch
                    {
                    }

                    if (source == PowerSourceKind.Unknown)
                    {
                        restoreWarning = "Power source: —. Source-specific settings were not applied.";
                        return;
                    }
                    // Fork: with switching off, the mode in use stays across restarts and resumes.
                    if (SwitchModeWithPowerSource || !ProfileManager.IsSupportedMode(mode))
                        mode = source == PowerSourceKind.Battery
                            ? ProfileManager.BatterySourceProfileModeOrDefault(BatteryPowerModeIndex)
                            : ProfileManager.SourceProfileMode(AcPowerModeIndex);

                    if (!string.Equals(reason, "startup", StringComparison.OrdinalIgnoreCase))
                        ApplySavedLighting();
                    bool startup = string.Equals(reason, "startup", StringComparison.OrdinalIgnoreCase);
                    restoreWarning = ApplyPersistedHardwareSettings(mode, onlyIfChanged: startup);
                    if (_hw.TryGetPowerMode(out byte confirmedMode)) mode = confirmedMode;
                    if (string.Equals(reason, "startup", StringComparison.OrdinalIgnoreCase))
                        ApplyStartupBatteryRefreshRate();
                });

                if (string.Equals(reason, "resume", StringComparison.OrdinalIgnoreCase) && OverlayBridge.ShouldRun)
                    await _dispatcher.InvokeAsync(OverlayBridge.StartIfNeeded);

                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed)
                        return;
                    UpdatePowerSourceState(source);
                    ActivePowerMode = mode;
                    UpdateModeName(mode);
                    NotifyModeSelectionsChanged();
                    if (source == PowerSourceKind.Unknown) { DiagnosticMessage = restoreWarning; return; }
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
            if (!_disposed && string.Equals(reason, "resume", StringComparison.OrdinalIgnoreCase) && _gameLaunchWatcher != null)
                await _gameLaunchWatcher.RecheckForegroundAfterResumeAsync();
            if (!_disposed && string.Equals(reason, "resume", StringComparison.OrdinalIgnoreCase))
            {
                _ = EnsureDiscreteGpuEnabledAsync("resume");
                _ = EnforceAcerServicePreferenceAsync("resume");
            }
        }

        private string ApplyPersistedHardwareSettings(byte? modeOverride = null, bool onlyIfChanged = false)
        {
            byte mode = modeOverride ?? ActivePowerMode;
            var failures = new System.Collections.Generic.List<string>();
            // Fork: at startup the firmware usually still has the mode (it keeps it, and the boot restore sets it before
            // sign-in), so nothing is sent then: a resend made the firmware reload the mode as you reached the desktop.
            var restored = RestoreSavedPowerMode(mode, onlyIfChanged);
            if (!restored.Success) failures.Add("Power profile: " + restored.Status);
            if (_hw.TryGetPowerMode(out byte confirmedMode)) mode = confirmedMode;
            int tau = TauForMode(mode);
            if (_dispatcher == null || _dispatcher.CheckAccess()) TauSeconds = tau;
            else _ = _dispatcher.BeginInvoke(() => TauSeconds = tau);
            if (!ApplyCpuBoostForMode(mode)) failures.Add("CPU boost could not be applied by Windows");
            RestoreFanMode();

            _hw.SetBatteryChargeLimit(IsBatteryLimitEnabled ? 1 : 0);
            try { ApplyUsbChargingCutoff(_usbChargingCutoffPercent); }
            catch (Exception ex) { failures.Add(ex.Message); }
            _hw.SetKbdBacklightTimeoutSeconds(KbdTimeoutSeconds);
            ApplyPersistedLcdOverdrive();
            string warning = string.Join("; ", failures);
            if (failures.Count > 0) AppLogger.Log("Settings restore partial: " + warning);
            return warning;
        }

        private void ApplyStartupBatteryRefreshRate()
        {
            if (!IsAutoRefreshRateEnabled)
                return;

            bool onBattery = false;
            int hz = 0;
            try
            {
                onBattery = _hw.GetPowerSource() == PowerSourceKind.Battery;
                hz = _hw.GetDisplayRefreshRate();
            }
            catch
            {
                return;
            }

            if (onBattery && hz != 60)
                _hw.SetDisplayRefreshRate(60);
        }

        private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.StatusChange)
            {
                // Plugged in or unplugged: Windows switched to its other power mode overlay; put the mode's back.
                byte current = ActivePowerMode;
                _ = System.Threading.Tasks.Task.Run(() => SyncOverlayForMode(current));
                return;
            }
            if (e.Mode != PowerModes.Resume)
                return;

            PreySense.Core.Services.CpuUsageMonitor.InvalidateBaseline();
            PreySense.Core.Services.TelemetryCoordinator.InvalidateCurrentSnapshot();
            TriggerDisplayStateRefresh();

            _ = App.Current?.Dispatcher.InvokeAsync(async () =>
            {
                if (_disposed)
                    return;
                await RestoreSessionSettingsAsync("resume");
            });
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            PersistSessionSettings();
        }

        // Fires only when sign-out/shutdown really happens (SessionEnding can still be cancelled).
        private void OnSessionEnded(object sender, SessionEndedEventArgs e)
        {
            EnableDiscreteGpuForExit("shutdown");
            StopRtxGuardForExit();
        }
    }
}
