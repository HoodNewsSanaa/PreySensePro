using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using PreySense.Core.Driver;
using PreySense.Core.Hardware;
using PreySense.Core.Services;
using PreySense;
using PreySense.Frontend.Services;
using PreySense.Gpu;
using PreySense.Helpers;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels
{
    public partial class MainViewModel : ObservableObject, IDisposable
    {
        private readonly IHardwareService _hw;
        internal IHardwareService HardwareService => _hw;
        private readonly Dispatcher _dispatcher;
        private readonly TurboKeyWatcher _turboKeyWatcher;
        private readonly HidModeKeyWatcher _hidModeKeyWatcher;
        private DateTime _lastPhysicalModeKeyUtc;
        private int _powerSourceUpdateQueued;
        private int _telemetryUiUpdateQueued;
        private TelemetrySnapshot _latestUiSnapshot = TelemetrySnapshot.Empty;
        private bool _disposed;

        [ObservableProperty] private bool _isAcConnected = true;

        // Status Feedback
        private string _diagnosticMessage = string.Empty;
        // Operation details are logged, not exposed as application status UI.
        public string DiagnosticMessage
        {
            get => _diagnosticMessage;
            private set { _diagnosticMessage = value; AppLogger.Log(value); }
        }
        [ObservableProperty] private bool _isBusy = false;

        private bool? _lastAcState = null;
        private PowerSourceKind _currentPowerSource = PowerSourceKind.Unknown;
        private PowerSourceKind? _latestPowerSourceEvent;
        private readonly object _powerSourceEventLock = new();

        private bool UpdatePowerSourceState(PowerSourceKind source)
        {
            _currentPowerSource = source;
            if (source == PowerSourceKind.Unknown)
            {
                DiagnosticMessage = "Power source: —. Automatic power-source changes are paused.";
                return IsAcConnected;
            }
            IsAcConnected = source == PowerSourceKind.Ac;
            return IsAcConnected;
        }

        // Acer APGeEvent (category 0x08) is the authority for AC/battery transitions.
        private void OnAcerPowerSourceReceived(object? sender, PowerSourceKind source) =>
            QueueRawPowerSource(source);

        /// <summary>
        /// A plug-in/unplug reading, with USB-C charge mode applied. Right after plugging in the EC may not have settled
        /// on the inlet yet, so PreySense looks again a few seconds later.
        /// </summary>
        private void QueueRawPowerSource(PowerSourceKind raw)
        {
            if (_hw is not ProductionHardwareService production)
            {
                QueuePowerSourceChange(raw);
                return;
            }
            var first = production.EffectivePowerSource(raw);
            QueuePowerSourceChange(first);
            if (!production.PowerInletStillSettling(raw)) return;
            _ = Task.Run(async () =>
            {
                foreach (int delayMs in new[] { 3000, 7000 })
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    if (_disposed) return;
                    var source = _hw.GetPowerSource();
                    if (source != first)
                    {
                        // Only a changed answer is applied: the same one again would re-apply the mode for nothing.
                        QueuePowerSourceChange(source);
                        return;
                    }
                    if (!production.PowerInletStillSettling(PowerSourceKind.Ac)) return;
                }
            });
        }

        /// <summary>USB-C charge mode in Settings.</summary>
        public bool IsUsbCAsBatteryEnabled
        {
            get
            {
                try { return TuningStore.GetCurrent().Battery.UsbCAsBattery; }
                catch { return false; }
            }
            set
            {
                if (value == IsUsbCAsBatteryEnabled) return;
                try { TuningStore.Update(cfg => cfg.Battery.UsbCAsBattery = value); }
                catch (Exception ex)
                {
                    DiagnosticMessage = $"Could not save USB-C charge mode: {ex.Message}";
                    return;
                }
                OnPropertyChanged();
                AppLogger.Log($"USB-C charge mode {(value ? "on" : "off")}.");
                // Takes effect at once when already on USB-C power.
                bool wasAc = IsAcConnected;
                _ = Task.Run(() =>
                {
                    if (_disposed) return;
                    var source = _hw.GetPowerSource();
                    if ((source == PowerSourceKind.Ac) != wasAc) QueuePowerSourceChange(source);
                });
            }
        }

        private void QueuePowerSourceChange(PowerSourceKind source)
        {
            if (_disposed || source == PowerSourceKind.Unknown)
                return;

            lock (_powerSourceEventLock)
                _latestPowerSourceEvent = source;

            if (Interlocked.Exchange(ref _powerSourceUpdateQueued, 1) != 0)
                return;

            _dispatcher.BeginInvoke(() =>
            {
                try
                {
                    while (!_disposed)
                    {
                        PowerSourceKind pending;
                        lock (_powerSourceEventLock)
                        {
                            if (_latestPowerSourceEvent is not PowerSourceKind queued)
                                break;
                            pending = queued;
                            _latestPowerSourceEvent = null;
                        }

                        ApplyPowerSourceTransition(pending);
                    }
                }
                finally
                {
                    Volatile.Write(ref _powerSourceUpdateQueued, 0);
                    PowerSourceKind? again;
                    lock (_powerSourceEventLock)
                        again = _latestPowerSourceEvent;
                    if (again is PowerSourceKind pending && !_disposed)
                        QueuePowerSourceChange(pending);
                }
            });
        }

        public event EventHandler<PreySense.Battery.BatteryCalibrationEventOutcome>? BatteryCalibrationChanged;

        private void OnBatteryCalibrationEventReceived(object? sender, PreySense.Battery.BatteryCalibrationEventOutcome outcome)
        {
            PreySense.Battery.BatteryCalibrationService.HandleCalibrationEvent(outcome, DateTimeOffset.UtcNow);
            if (_disposed) return;
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    BatteryCalibrationChanged?.Invoke(this, outcome);
            });
        }

        private async Task ReconcileBatteryCalibrationOnStartupAsync()
        {
            try
            {
                bool persistedInProgress = false;
                try { persistedInProgress = PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent().Battery.CalibrationInProgress; }
                catch { }

                var reading = await Task.Run(() => _hw.ReadBatteryHealthControlStatus());
                if (_disposed) return;
                PreySense.Battery.BatteryCalibrationService.ReconcileFirmwareState(reading.State, persistedInProgress);
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Battery calibration startup reconciliation skipped: {ex.Message}");
            }
        }

        private void ApplyPowerSourceTransition(PowerSourceKind source)
        {
            bool onAc = UpdatePowerSourceState(source);
            if (source == PowerSourceKind.Unknown)
            {
                _lastAcState = null;
                return;
            }

            if (_lastAcState.HasValue && _lastAcState.Value != onAc)
            {
                NotifyModeSelectionsChanged();
                ApplyAutoRefreshForPower(onAc);
                InvalidateSoftwareCpuThermalLimitCache();
            }

            _lastAcState = onAc;
            AppLogger.Log($"Power source transition: {source}; applying {(onAc ? "AC" : "battery")} profile.");
            ApplyPowerProfileForSource(source);
        }

        public MainViewModel(IHardwareService hw, IStartupTaskService? startupTaskService = null)
        {
            _hw = hw;
            _startupTaskService = startupTaskService ?? StartupTaskService.Current;
            _lightingWorker = new(ApplyLightingRequest,
                MergeLightingRequests);
            _selectedThemeIndex = Controls.ThemeChoices.IndexOfApplicationTheme(ThemeManager.LoadAndApply());

            _dispatcher = Dispatcher.CurrentDispatcher;
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            TemperatureDisplay.PreferenceChanged += OnTemperaturePreferenceChanged;
            _hw.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _turboKeyWatcher = new TurboKeyWatcher();
            _turboKeyWatcher.TurboKeyPressed += OnTurboKeyPressed;
            _turboKeyWatcher.PowerSourceReceived += OnAcerPowerSourceReceived;
            _turboKeyWatcher.BatteryCalibrationEventReceived += OnBatteryCalibrationEventReceived;
            if (_hw is not MockHardwareService)
            {
                _turboKeyWatcher.Start();
                _ = ReconcileBatteryCalibrationOnStartupAsync();
            }
            // Firmware changes illumination; mirror Fn steps into the editor and saved profile.
            _hidModeKeyWatcher = new HidModeKeyWatcher(HandleModeKeyPressed,
                delta => HandleFnBrightness(delta, "HID"));

            UpdateFanDemand();

            _ = RefreshStartupPreferenceAsync();

            PreySense.Core.Configuration.PreySenseConfig? initialConfig = null;
            try
            {
                initialConfig = PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent();
                var cfg = initialConfig;
                TemperatureDisplay.SetPreference(cfg.General.TemperatureUnit);
                _isHardwareTuningEnabled = HasCompleteFactoryDefaults(cfg.Tuning);
            }
            catch
            {
                IsHardwareTuningEnabled = false;
            }

            ActiveGpuMuxMode = -1;
            GpuMuxModeName = GetGpuModeName(ActiveGpuMuxMode);

            LoadCoverLightingSettings(initialConfig);
            LoadRgbSettings(initialConfig);
            LoadTuningProfilesFromJson(initialConfig);
            LoadFanPreferences(initialConfig);
            LoadSessionPreferences(initialConfig);
            if (initialConfig != null)
            {
                _gpuBasePowerWatts = initialConfig.Tuning.HasFactoryGpuProfiles
                    ? GpuPowerBaseline.VerifiedSavedWatts(initialConfig.Tuning.GpuBasePowerWatts)
                    : null;
            }
            CpuBoostMode = CpuBoostModeForMode(ActivePowerMode);
            CpuBoostModeName = GetCpuBoostModeName(CpuBoostMode);
            UpdateModeName(ActivePowerMode);

            NotifyModeSelectionsChanged();
            NotifyGpuSelectionsChanged();
            NotifyRefreshRateChanged();
            // Lighting is loaded from JSON and applied once at session start — do not rewrite it here.
            QueuePersistSessionSettings(includeLighting: false);

            int startupPl1 = ActivePowerMode switch
            {
                0x05 => CustomTurboPl1,
                0x04 => CustomPerfPl1,
                0x01 => CustomBalancedPl1,
                0x06 => CustomEcoPl1,
                PreySense.Mode.ProfileManager.BatteryMax => CustomBatteryMaxPl1,
                _ => CustomQuietPl1
            };
            int startupPl2 = ActivePowerMode switch
            {
                0x05 => CustomTurboPl2,
                0x04 => CustomPerfPl2,
                0x01 => CustomBalancedPl2,
                0x06 => CustomEcoPl2,
                PreySense.Mode.ProfileManager.BatteryMax => CustomBatteryMaxPl2,
                _ => CustomQuietPl2
            };
            Pl1Watts = startupPl1;
            Pl2Watts = startupPl2;
            TauSeconds = TauForMode(ActivePowerMode);

            var tuningStartupTask = InitializeTuningAndSessionAsync();
            _ = ApplyStartupCpuProcessorPolicyAfterSessionAsync(tuningStartupTask);
            _ = InitializeLcdOverdriveAsync(_hw is MockHardwareService
                ? null : PreySense.Core.Configuration.ConfigurationService.Instance);
            if (_hw is MockHardwareService)
                InitializeMockHardwareDiscovery();
            else
            {
                _ = InitializeHardwareDiscoveryAsync();
                _ = RestoreNvidiaOnlyAfterSignInAsync(tuningStartupTask);
            }
        }

        private void InitializeMockHardwareDiscovery()
        {
            try
            {
                var state = ReadGpuDisplayState(passive: true);
                ApplyGpuDisplayState(state.biosDiscrete, state.dds, state.nvidiaDisabled);
            }
            catch { }
            InitializeRefreshRates();
        }

        private async Task InitializeHardwareDiscoveryAsync()
        {
            int expectedSnapshotGen = System.Threading.Volatile.Read(ref _expectedDisplaySnapshotGeneration);
            int displayGeneration = System.Threading.Volatile.Read(ref _displayReadGeneration);
            var gpuTask = InitializeGpuCapabilitiesAsync();
            var refreshTask = Task.Run(() =>
            {
                System.Collections.Generic.List<int>? rates = null;
                int refreshRate = 0;
                try
                {
                    rates = _hw.GetSupportedRefreshRates();
                    refreshRate = _hw.GetDisplayRefreshRate();
                }
                catch { }
                string? panelGpu = _hw is PreySense.Frontend.Services.ProductionHardwareService
                    ? PreySense.Helpers.DisplayManager.GetInternalDisplayGpuName()
                    : null;
                return (rates, refreshRate, targets: ReadDashboardDisplayTargets(), panelGpu);
            });
            var refresh = await refreshTask.ConfigureAwait(false);
            if (!_disposed && !_dispatcher.HasShutdownStarted)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed && displayGeneration == System.Threading.Volatile.Read(ref _displayReadGeneration))
                    {
                        _displayTargets = refresh.targets;
                        _authoritativePanelGpu = refresh.panelGpu;
                        System.Threading.Volatile.Write(ref _committedDisplaySnapshotGeneration, expectedSnapshotGen);
                        ApplyRefreshRateOptions(refresh.rates, refresh.refreshRate);
                    }
                });
            }
            await gpuTask.ConfigureAwait(false);
        }

        private async Task InitializeGpuCapabilitiesAsync()
        {
            FollowScreenAfterSignIn();
            await RefreshGpuCapabilitiesAsync().ConfigureAwait(false);
            if (_disposed || _dispatcher.HasShutdownStarted) return;

            if (ActiveGpuMuxMode < 0 && !IsBiosDiscreteGpuActive && !IsGpuIgpuOnlyActive &&
                !(_isBiosMuxSupported == false && IsDdsUnsupported(_lastDdsStatus)))
            {
                _ = RecoverBootGpuDiscoveryAsync();
            }
            await _dispatcher.InvokeAsync<Task>(async () =>
            {
                if (!_disposed && !IsGpuIgpuOnlyActive && (Volatile.Read(ref _nvidiaAdapterPresent) || IsBiosDiscreteGpuActive))
                    await RefreshGpuPowerCapAsync(allowWake: true);
            }).Task.Unwrap();
        }

        private bool _startupProcessorPolicyApplied;

        private async Task ApplyStartupCpuProcessorPolicyAfterSessionAsync(Task tuningStartupTask)
        {
            try
            {
                await tuningStartupTask;
                if (_disposed || _startupProcessorPolicyApplied || (_hw is MockHardwareService && ProcessorSchemeStore is null))
                    return;
                _startupProcessorPolicyApplied = true;
                await ApplyStartupCpuProcessorPolicyIfCurrentAsync(ActivePowerMode);
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Startup processor policy apply skipped: {ex.Message}");
            }
        }

        private void OnPowerModeChanged(object? sender, byte mode)
        {
            var dispatcher = _dispatcher ?? App.Current?.Dispatcher;
            if (dispatcher is null) return;
            _ = ReconcilePowerModeOnDispatcherAsync(dispatcher, mode);
        }

        private async Task ReconcilePowerModeOnDispatcherAsync(System.Windows.Threading.Dispatcher dispatcher, byte mode)
        {
            try
            {
                await await dispatcher.InvokeAsync(() => ReconcilePowerModeChangeAsync(mode));
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Power mode reconciliation failed: {ex.Message}");
            }
        }

        private bool ShouldIgnorePowerModeChange(byte mode) =>
            _disposed || IsBusy || _isRestoringSession || _modeSwitchGate.CurrentCount == 0
            || IsModeSelectionPending()
            || (DateTime.UtcNow - _lastPhysicalModeKeyUtc).TotalMilliseconds < AcerOperatingModeTiming.TransitionMilliseconds
            || ActivePowerMode == mode;

        internal async Task ReconcilePowerModeChangeAsync(byte mode)
        {
            // Ignore local-switch echoes before scheduling another native ACPI read.
            if (ShouldIgnorePowerModeChange(mode)) return;
            bool confirmed = await Task.Run(() => _hw.TryGetPowerMode(out byte actual) && actual == mode);
            // A local selection or shutdown can happen while native readback is in flight.
            if (!confirmed || ShouldIgnorePowerModeChange(mode)) return;
            if (IsHardwareTuningEnabled)
            {
                // ApplyModeSwitchCoreAsync already calls RestoreFanMode after the switch.
                await ApplyModeSwitchAsync(mode);
                return;
            }
            NotifyConfirmedPowerMode(mode);
            await ApplyWindowsPowerPolicyAsync(mode);
            await Task.Run(_hw.ReconcileCpuThermalLimit);
            if (CpuBoostWriter is not null)
                await ApplyCpuBoostForModeAsync(mode);
            await ApplyCpuProcessorPolicyForModeAsync(mode);
            await Task.Run(RestoreFanMode);
            QueuePersistSessionSettings();
        }

        private void OnTurboKeyPressed(object? sender, HotKeyEventArgs e) => HandleModeKeyPressed();

        public void HandleModeKeyPressed()
        {
            _ = HandleModeKeyPressedAsync();
        }

        private async Task HandleModeKeyPressedAsync()
        {
            try
            {
                await await _dispatcher.InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    if ((DateTime.UtcNow - _lastPhysicalModeKeyUtc).TotalMilliseconds < 80)
                        return;
                    _lastPhysicalModeKeyUtc = DateTime.UtcNow;
                    byte current = PeekPendingOrActiveMode();
                    byte next = CyclePerformanceMode(current);
                    AppLogger.Log($"TurboKey: mode 0x{next:X2} (was 0x{current:X2}); applying.");
                    await SetModeAsync(next);
                });
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Mode key press handling failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            // Save before the disposed guard suppresses persistence; lighting is drained below.
            PersistFinalSessionSettings();
            if (!_sessionEnding) CheckChargeLimitInFirmware("exit"); // also the last chance before a shutdown, when charging has run past 80%
            StopRtxGuardForExit();
            RestorePcieSavingForExit();
            RestoreBatteryMaxExtrasForExit();
            RestoreBatteryMaxSaversForExit();
            StopProcessTuningForExit();
            RestoreWindowsExtrasForExit();
            SetMainWindowTelemetryVisible(false);
            SetRefreshRateUiActive(false);
            // Capture the last edit, including a mode still waiting on the trailing apply.
            // Only explicit shutdown waits: the worker never awaits the dispatcher.
            _lightingDebouncer.Cancel();
            // The keyboard light Battery Max held off comes back, as nothing else would switch it on.
            bool lightBack = _keyboardLightHeldOff && !_sessionEnding;
            _keyboardLightHeldOff = false;
            _ = QueueLighting(lightBack ? LightingWork.Keyboard | LightingWork.Save : LightingWork.Save);
            _lightingWorker.StopAsync(drainPending: true).GetAwaiter().GetResult();
            StopExtendedLightingAsync().GetAwaiter().GetResult();
            if (lightBack) ReapplyExtendedModeLighting(); // the Mode key's light
            try { PreySense.Core.Configuration.ConfigurationService.Instance.Flush(); }
            catch (Exception ex) { AppLogger.Error($"Configuration flush on shutdown failed: {ex}"); }
            _disposed = true;
            CancelDeferredGpuPowerCap();
            // Stop mode-switch work before tearing down hardware / the gate itself.
            DrainAndDisposeModeSwitchGate();
            _applicationReady.TrySetResult();
            DisposeFanTelemetry();
            InvalidateAdapterPowerLimitProbe();
            RestoreFansOnShutdown();
            PreySense.Core.Hardware.CpuDriverRuntime.Dispose();
            _hw.PowerModeChanged -= OnPowerModeChanged;
            if (_lightingCapabilitiesHooked)
            {
                _hw.CapabilitiesChanged -= OnHardwareCapabilitiesChanged;
                _lightingCapabilitiesHooked = false;
            }
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            DisposeDisplaySettingsWatcher();
            _turboKeyWatcher.TurboKeyPressed -= OnTurboKeyPressed;
            _turboKeyWatcher.PowerSourceReceived -= OnAcerPowerSourceReceived;
            _turboKeyWatcher.BatteryCalibrationEventReceived -= OnBatteryCalibrationEventReceived;
            _turboKeyWatcher.Dispose();
            PreySense.Battery.BatteryCalibrationService.ReleaseSleepGuard();
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            TemperatureDisplay.PreferenceChanged -= OnTemperaturePreferenceChanged;
            _hidModeKeyWatcher.Dispose();
            _lightingDebouncer.Dispose();
            if (_coverSyncFrameHooked && _hw is ProductionHardwareService hooked)
            {
                hooked.LightingEngine.IdleStateChanged -= OnLightingEngineIdleStateChanged;
                _coverSyncFrameHooked = false;
            }
            if (_hw is IDisposable disposableHardware)
                disposableHardware.Dispose();
            GC.SuppressFinalize(this);
        }

        private string GetModeTitle(byte mode) => mode switch
        {
            0x00 => LocalizationService.Get("Quiet"),
            0x01 => LocalizationService.Get("Balanced"),
            0x04 => LocalizationService.Get("Performance"),
            0x05 => LocalizationService.Get("Turbo"),
            0x06 => LocalizationService.Get("Eco"),
            PreySense.Mode.ProfileManager.BatteryMax => LocalizationService.Get("Battery_Max"),
            _ => "—"
        };
    }
}
