using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PreySense.Core.Services;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

public partial class MainViewModel
{
    public string[] FanCurveModeNames { get; } = { "Eco", "Quiet", "Balanced", "Performance", "Turbo", "Battery Max" };

    private readonly object _fanControlGate = new();
    private readonly FanCurveFollower _fanFollower = new();
    private FanCurveProfile? _runningFanProfile;
    private byte _runningFanProfileMode = 0xFF;
    private int? _sentCpuFan, _sentGpuFan;
    private bool _sentMaxFanMode, _fanOverrideActive, _autoFanModeApplied, _fanWriteFailed;
    private long _fanModeSettlesAt;
    private bool _fanSnapshotsSubscribed;
    private FanControllerState _fanControllerState;

    /// <summary>Returns cached software diagnostics without making hardware calls.</summary>
    public FanControlDiagnostics GetFanControlDiagnostics()
    {
        lock (_fanControlGate)
        {
            bool custom = _runningFanProfile?.ControlMode == FanControlMode.Custom;
            return new(_fanControllerState,
                _runningFanProfile == null ? null : _runningFanProfileMode,
                AppliedCpuFanPercent, AppliedGpuFanPercent,
                custom ? _fanFollower.CpuStage : null,
                custom ? _fanFollower.GpuStage : null,
                custom ? _fanFollower.CpuPendingStage : null,
                custom ? _fanFollower.GpuPendingStage : null);
        }
    }

    private bool RequiresFanTemperatures
    {
        get
        {
            lock (_fanControlGate)
            {
                return !_fanWriteFailed
                    && _runningFanProfile?.ControlMode == FanControlMode.Custom
                    && !_runningFanProfile.UseSlider;
            }
        }
    }

    private bool _fanPreferencesLoaded;
    private bool _fanCustomUseSlider;
    private int _fanCpuMaxRpm = 5000;
    private int _fanGpuMaxRpm = 5000;

    private void LoadFanPreferences(PreySense.Core.Configuration.PreySenseConfig? initialConfig = null)
    {
        try
        {
            var fans = (initialConfig ?? PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent()).Fans;
            _fanCustomUseSlider = fans.UseSlider;
            _fanCpuMaxRpm = Math.Clamp(fans.CpuMaxRpm, 1000, 10000);
            _fanGpuMaxRpm = Math.Clamp(fans.GpuMaxRpm, 1000, 10000);
        }
        catch { }
        _fanPreferencesLoaded = true;
    }

    private void EnsureFanPreferencesLoaded()
    {
        if (!_fanPreferencesLoaded)
            LoadFanPreferences();
    }

    public bool FanCustomUseSlider
    {
        get
        {
            EnsureFanPreferencesLoaded();
            return _fanCustomUseSlider;
        }
        set
        {
            EnsureFanPreferencesLoaded();
            if (_fanCustomUseSlider == value) return;
            _fanCustomUseSlider = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FanCustomUseCurve));
            _ = Task.Run(() =>
            {
                try { PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg => cfg.Fans.UseSlider = value); }
                catch (Exception ex) { AppLogger.Log($"Fan slider preference save failed: {ex.Message}"); }
            });
            if (_runningFanProfile?.ControlMode == FanControlMode.Custom)
                _ = ApplyFanProfileAsync();
        }
    }

    public bool FanCustomUseCurve
    {
        get => !FanCustomUseSlider;
        set => FanCustomUseSlider = !value;
    }

    public int FanCpuMaxRpm
    {
        get
        {
            EnsureFanPreferencesLoaded();
            return _fanCpuMaxRpm;
        }
        set
        {
            EnsureFanPreferencesLoaded();
            int clamped = Math.Clamp(value, 1000, 10000);
            if (_fanCpuMaxRpm == clamped) return;
            _fanCpuMaxRpm = clamped;
            OnPropertyChanged();
            _ = Task.Run(() =>
            {
                try { PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg => cfg.Fans.CpuMaxRpm = clamped); }
                catch (Exception ex) { AppLogger.Log($"CPU max RPM preference save failed: {ex.Message}"); }
            });
        }
    }

    public int FanGpuMaxRpm
    {
        get
        {
            EnsureFanPreferencesLoaded();
            return _fanGpuMaxRpm;
        }
        set
        {
            EnsureFanPreferencesLoaded();
            int clamped = Math.Clamp(value, 1000, 10000);
            if (_fanGpuMaxRpm == clamped) return;
            _fanGpuMaxRpm = clamped;
            OnPropertyChanged();
            _ = Task.Run(() =>
            {
                try { PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg => cfg.Fans.GpuMaxRpm = clamped); }
                catch (Exception ex) { AppLogger.Log($"GPU max RPM preference save failed: {ex.Message}"); }
            });
        }
    }

    private void UpdateFanDemand()
    {
        lock (_fanControlGate)
        {
            bool required = !_disposed && RequiresFanTemperatures;
            if (required != _fanSnapshotsSubscribed)
            {
                if (required) TelemetryCoordinator.SnapshotAvailable += OnFanSnapshot;
                else TelemetryCoordinator.SnapshotAvailable -= OnFanSnapshot;
                _fanSnapshotsSubscribed = required;
            }
            TelemetryCoordinator.SetDemand(TelemetryDemand.FanController, required);
        }
    }

    private void OnFanSnapshot(TelemetrySnapshot snapshot)
    {
        if (!_disposed && _fanSnapshotsSubscribed)
            ProcessFanCurves(snapshot.ToHardwareTelemetry());
    }

    private void DisposeFanTelemetry()
    {
        lock (_fanControlGate)
        {
            TelemetryCoordinator.SnapshotAvailable -= OnFanSnapshot;
            _fanSnapshotsSubscribed = false;
            TelemetryCoordinator.SetDemand(TelemetryDemand.FanController, false);
        }
    }

    public int? AppliedCpuFanPercent
    {
        get { lock (_fanControlGate) return !_fanOverrideActive ? null : _sentMaxFanMode ? 100 : _sentCpuFan; }
    }
    public int? AppliedGpuFanPercent
    {
        get { lock (_fanControlGate) return !_fanOverrideActive ? null : _sentMaxFanMode ? 100 : _sentGpuFan; }
    }
    public FanCurveProfile LoadFanProfile(byte mode) => FanCurveStorage.Load(mode);
    public void SaveFanProfile(byte mode, FanCurveProfile profile)
    {
        FanCurveStorage.Save(mode, profile);
        DiagnosticMessage = $"{ProfileManager.ModeToProfileName(mode)} fan settings saved.";
    }
    private void ResetFanFollower()
    {
        _fanFollower.Reset();
        _runningFanProfile = null;
        _runningFanProfileMode = 0xFF;
        _sentCpuFan = _sentGpuFan = null;
        _sentMaxFanMode = false;
        _fanWriteFailed = false;
        _autoFanModeApplied = false;
        _fanOffResends = 0;
        _fanOffCheckAt = 0;
        _fanControllerState = FanControllerState.Inactive;
        // Keep override ownership until hardware successfully returns to Auto.
    }
    private void ProcessFanCurves(HardwareTelemetry telemetry)
    {
        if (_disposed) return;
        lock (_fanControlGate)
        {
            if (_disposed || _fanWriteFailed) return;
            // Mode changes already invalidate this profile through the mode event/apply paths.
            // Avoid another ACPI query on every telemetry sample.
            byte mode = _runningFanProfileMode;
            if (_runningFanProfile == null && !_hw.TryGetPowerMode(out mode)) return;
            if (_runningFanProfileMode != mode || _runningFanProfile == null)
            {
                ResetFanFollower();
                _runningFanProfile = FanCurveStorage.Load(mode);
                _runningFanProfile.UseSlider = FanCustomUseSlider;
                _runningFanProfileMode = mode;
                _hw.InvalidateFanTargets();
                _fanModeSettlesAt = Environment.TickCount64 + 3000;
            }
            if (_runningFanProfile.ControlMode == FanControlMode.Auto)
            {
                if (!_autoFanModeApplied)
                {
                    // Auto hands control back to firmware; one failure pauses (no OEM reclaim retries).
                    if (!_hw.SetFanMode(0, 0)) { FanWriteFailed(); return; }
                    _fanOverrideActive = false;
                    _autoFanModeApplied = true;
                    _fanControllerState = FanControllerState.FirmwareAuto;
                    _sentCpuFan = _sentGpuFan = null;
                    UpdateFanDemand();
                }
                return;
            }
            if (_runningFanProfile.ControlMode == FanControlMode.Max)
            {
                if (!_sentMaxFanMode)
                {
                    _fanOverrideActive = true;
                    if (_hw.SetFanMode(1, 1))
                    {
                        _sentMaxFanMode = _fanOverrideActive = true;
                        _fanControllerState = FanControllerState.HardwareMax;
                        _autoFanModeApplied = false;
                        _sentCpuFan = _sentGpuFan = null;
                        UpdateFanDemand();
                    }
                    else FanWriteFailed();
                }
                return;
            }
            if (_runningFanProfile.ControlMode == FanControlMode.Custom && _runningFanProfile.UseSlider)
            {
                int manualCpu = Math.Clamp(_runningFanProfile.ManualCpuDutyPercent, 0, 100);
                int manualGpu = Math.Clamp(_runningFanProfile.ManualGpuDutyPercent, 0, 100);
                _fanControllerState = FanControllerState.ManualDuty;
                if (_sentCpuFan == manualCpu && _sentGpuFan == manualGpu) return;
                _fanOverrideActive = true;
                if (_hw.SetFanSpeeds((byte)manualCpu, (byte)manualGpu))
                {
                    _sentCpuFan = manualCpu; _sentGpuFan = manualGpu;
                    _fanOverrideActive = true;
                    _autoFanModeApplied = _sentMaxFanMode = false;
                }
                else FanWriteFailed();
                return;
            }
            bool valid = FanCurveProfile.ValidTemperatures(telemetry.CpuTemp, telemetry.GpuTemp);
            if (Environment.TickCount64 < _fanModeSettlesAt)
            {
                _fanControllerState = FanControllerState.Settling;
                return;
            }
            if (!valid)
            {
                _fanControllerState = FanControllerState.WaitingForCpuTemperature;
                return;
            }
            int gpuTemp = telemetry.GpuTemp is > 0 and <= 125 ? telemetry.GpuTemp : 0;
            var (cpu, gpu, _) = _fanFollower.Evaluate(
                telemetry.CpuTemp, gpuTemp, _runningFanProfile.Stages);
            _fanControllerState = FanControllerState.Following;
            if (_sentCpuFan == cpu && _sentGpuFan == gpu)
            {
                if (cpu == 0 || gpu == 0) CheckFansStayedOffLocked(cpu, gpu);
                return;
            }
            _fanOverrideActive = true;
            if (_hw.SetFanSpeeds((byte)cpu, (byte)gpu))
            {
                _fanTargetSentAt = Environment.TickCount64;
                _sentCpuFan = cpu; _sentGpuFan = gpu;
                _fanOverrideActive = true;
                _autoFanModeApplied = _sentMaxFanMode = false;
            }
            else FanWriteFailed();
        }
    }
    // ── Fans that should be off (fork) ───────────────────────────────────────

    /// <summary>How long after a 0% request the fans have to spin down, and how often PreySense checks they did.</summary>
    internal static readonly TimeSpan FanOffCheckInterval = TimeSpan.FromMinutes(2);
    /// <summary>After this many re-sends in a row the firmware is ignoring 0%: check only every few minutes.</summary>
    private const int FanOffResendsBeforeBackoff = 3;
    private static readonly TimeSpan FanOffBackoffInterval = TimeSpan.FromMinutes(5);

    private long _fanTargetSentAt;
    private long _fanOffCheckAt;
    private int _fanOffResends;

    /// <summary>
    /// The firmware takes the fans back by itself at times (after Modern Standby, which tells apps nothing, or a
    /// firmware mode change), and PreySense only writes when its target changes: with the curve at 0% the fans then
    /// ran at the firmware's own speed until the next temperature step. While a fan should be off, its measured
    /// speed is checked every 2 minutes (a backup: it's rare); if it's spinning, the curve is sent again.
    /// </summary>
    private void CheckFansStayedOffLocked(int cpu, int gpu)
    {
        long now = Environment.TickCount64;
        if (now - _fanTargetSentAt < (long)FanOffCheckInterval.TotalMilliseconds || now < _fanOffCheckAt) return;
        var interval = _fanOffResends >= FanOffResendsBeforeBackoff ? FanOffBackoffInterval : FanOffCheckInterval;
        _fanOffCheckAt = now + (long)interval.TotalMilliseconds;
        if (_hw.ReadFanRpms() is not { } rpms) return;
        var (cpuRpm, gpuRpm) = rpms;
        if (!FanIgnoredOffRequest(cpu, gpu, cpuRpm, gpuRpm))
        {
            _fanOffResends = 0;
            return;
        }
        _fanOffResends++;
        AppLogger.Error($"[Fans] Fans running ({cpuRpm}/{gpuRpm} rpm) while the curve has them off; sending the curve again ({_fanOffResends}).");
        _hw.InvalidateFanTargets(); // re-selects custom fan control too, in case the firmware went back to its own
        if (_hw.SetFanSpeeds((byte)cpu, (byte)gpu)) _fanTargetSentAt = now;
        else FanWriteFailed();
    }

    /// <summary>A fan the curve has at 0% is measurably spinning (beyond a stray reading).</summary>
    internal static bool FanIgnoredOffRequest(int cpuDuty, int gpuDuty, int cpuRpm, int gpuRpm) =>
        (cpuDuty == 0 && cpuRpm >= 1000) || (gpuDuty == 0 && gpuRpm >= 1000);

    private void FanWriteFailed()
    {
        _fanWriteFailed = true;
        _fanControllerState = FanControllerState.WriteFailed;
        UpdateFanDemand();
        _sentCpuFan = _sentGpuFan = null;
        _sentMaxFanMode = false;
        _dispatcher.InvokeAsync(() => DiagnosticMessage = "Fan update failed. Apply fan settings again to resume.");
    }
    private void RestoreFanMode()
    {
        lock (_fanControlGate)
        {
            ResetFanFollower();
            if (!_hw.TryGetPowerMode(out byte mode))
            {
                _fanWriteFailed = true;
                _fanControllerState = FanControllerState.WriteFailed;
                UpdateFanDemand();
                return;
            }
            _runningFanProfile = FanCurveStorage.Load(mode);
            _runningFanProfile.UseSlider = FanCustomUseSlider;
            _runningFanProfileMode = mode;
            _hw.InvalidateFanTargets();
            _fanModeSettlesAt = Environment.TickCount64 + 3000;
            _fanControllerState = _runningFanProfile.ControlMode == FanControlMode.Custom
                ? (_runningFanProfile.UseSlider ? FanControllerState.ManualDuty : FanControllerState.Settling)
                : FanControllerState.Inactive;
            if (!RequiresFanTemperatures)
            {
                UpdateFanDemand();
                ProcessFanCurves(default);
                return;
            }
            UpdateFanDemand();
            // Custom fan control waits for the next shared sample.
        }
    }

    private void ReleaseCustomFans()
    {
        lock (_fanControlGate)
        {
            if (!_fanOverrideActive) return;
            try
            {
                _autoFanModeApplied = _hw.SetFanMode(0, 0);
                if (_autoFanModeApplied)
                {
                    _fanOverrideActive = _sentMaxFanMode = false;
                    _sentCpuFan = _sentGpuFan = null;
                    _fanControllerState = FanControllerState.FirmwareAuto;
                }
            }
            catch (Exception ex) { AppLogger.Log($"Could not return fans to Auto: {ex.Message}"); }
        }
    }
    public async Task ApplyFanProfileAsync()
    {
        await Task.Run(RestoreFanMode);
        lock (_fanControlGate)
        {
            if (_runningFanProfile == null || _fanWriteFailed)
                throw new InvalidOperationException("Fan settings could not be applied.");
        }
        DiagnosticMessage = "Fan settings saved; following the selected mode.";
    }

    public async Task ApplyManualFanDutyAsync(byte mode, FanCurveProfile snapshot)
    {
        int cpu = Math.Clamp(snapshot.ManualCpuDutyPercent, 0, 100);
        int gpu = Math.Clamp(snapshot.ManualGpuDutyPercent, 0, 100);
        if (!await TryEnterModeSwitchGateAsync()) return;
        try
        {
            bool applied = await Task.Run(() =>
            {
                FanCurveStorage.Save(mode, snapshot);
                if (mode != ActivePowerMode || !_hw.TryGetPowerMode(out byte actual) || actual != mode)
                    return false;

                lock (_fanControlGate)
                {
                    _runningFanProfile = snapshot.Copy();
                    _runningFanProfileMode = mode;
                    _fanOverrideActive = true;
                    _fanControllerState = FanControllerState.ManualDuty;
                    if (_sentCpuFan != cpu || _sentGpuFan != gpu || _fanWriteFailed)
                    {
                        if (!_hw.SetFanSpeeds((byte)cpu, (byte)gpu))
                        {
                            FanWriteFailed();
                            throw new InvalidOperationException("Could not apply manual fan speeds.");
                        }

                        _sentCpuFan = cpu;
                        _sentGpuFan = gpu;
                        _autoFanModeApplied = _sentMaxFanMode = _fanWriteFailed = false;
                    }
                    UpdateFanDemand();
                    return true;
                }
            });
            string name = ProfileManager.ModeToProfileName(mode);
            DiagnosticMessage = applied ? $"{name} fan speed set ({cpu}% / {gpu}%)." : $"{name} fan speeds saved.";
        }
        finally { ExitModeSwitchGate(); }
    }
}
