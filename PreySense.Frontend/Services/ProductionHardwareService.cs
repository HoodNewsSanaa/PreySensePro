using System;
using System.Drawing;
using PreySense.Battery;
using PreySense.Core.Services;
using PreySense.Gpu;
using PreySense.Helpers;
using PreySense.Mode;
using PreySense.Rgb;

namespace PreySense.Frontend.Services
{
    public sealed class ProductionHardwareService : IHardwareService, ITelemetrySources, IExtendedLightingHardware, IDisposable
    {
        private readonly WmiController _wmi;
        private readonly Lazy<CustomLightingEffectsEngine> _lightingEngine;
        private readonly Lazy<int?> _memorySpeed = new(ReadMemorySpeed);
        private int _kbdTimeoutSeconds;
        private readonly HardwareKeyboardIdleTimeout? _hardwareIdleTimeout;

        public event EventHandler<byte>? PowerModeChanged;

        /// <summary>Fork: tells Battery Max apart from Eco, which the firmware reports for both.</summary>
        private readonly SelectedPowerMode _selectedMode = new();

        public byte CurrentPowerMode
        {
            get
            {
                if (TryGetPowerMode(out byte mode))
                    return mode;
                return byte.MaxValue; // Unavailable, never claim a hardware mode.
            }
        }

        private NvidiaGpuControl Gpu => NvidiaGpuControl.Shared;
        public bool TryGetPowerMode(out byte mode)
        {
            if (!_wmi.TryGetPowerProfile(out byte firmware)) { mode = firmware; return false; }
            mode = _selectedMode.FromFirmware(firmware);
            return true;
        }
        public CustomLightingEffectsEngine LightingEngine => _lightingEngine.Value;
        public WmiController Wmi => _wmi;

        public ProductionHardwareService()
        {
            _wmi = new WmiController();
            _lightingEngine = new Lazy<CustomLightingEffectsEngine>(() =>
            {
                var engine = new CustomLightingEffectsEngine(_wmi);
                engine.SetIdleTimeoutSeconds(_kbdTimeoutSeconds);
                _wmi.AttachLightingEngine(engine);
                return engine;
            }, true);
            // Force attach before any WMI lighting path can lazy-create a second engine.
            _ = LightingEngine;
            // Hardwired Acer targets: probe HID/EC once at process start, never again.
            _ = _wmi.OemLighting.Discover();
            // Some models store the EC backlight timeout but never apply it to the ENE keyboard.
            if (PreySense.Core.Hardware.AcerModel.RequiresSoftwareKeyboardIdleTimeout && _wmi.IsEnekRgbAvailable)
            {
                _hardwareIdleTimeout = new HardwareKeyboardIdleTimeout(
                    _wmi.TurnOffKeyboardBacklight,
                    _wmi.ApplyRgbState,
                    () => _lightingEngine.IsValueCreated && LightingEngine.IsRunning);
                _wmi.KeyboardLightingWritten += _hardwareIdleTimeout.NoteLightingWritten;
            }
            TelemetryCoordinator.ConfigureMetricSampler(SampleTelemetrySnapshot);
        }

        public PowerSourceKind GetPowerSource() => _wmi.ReadPowerSource();

        private TelemetrySnapshot SampleTelemetrySnapshot(TelemetryMetrics requested, bool fanOnly) =>
            TelemetryCollector.Read(requested, this, fanOnly);

        CpuTelemetrySnapshot? ITelemetrySources.ReadCpuUsage() => CpuUsageMonitor.GetSnapshot(aggregateOnly: true);
        int? ITelemetrySources.ReadCpuTemperature() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadPackageTemperature();
        float? ITelemetrySources.ReadCpuVoltage() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadCoreVoltageVid();
        float? ITelemetrySources.ReadCpuPower() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadPackagePowerWatts();
        ulong? ITelemetrySources.ReadCpuThrottleReasons() => PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.ReadPackageThrottleReasons();
        int? ITelemetrySources.ReadRamSpeed() => _memorySpeed.Value;
        string? ITelemetrySources.ReadDisplayGpuName() => DisplayManager.GetPrimaryDisplayGpuName();
        NvidiaGpuControl.Metrics ITelemetrySources.ReadGpu(TelemetryMetrics metrics)
        {
            // Read Windows' cached power data before touching NVAPI/NVML or even
            // constructing the GPU client. Missing/asleep adapters remain asleep.
            if (DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") != 1)
            {
                NvmlHelper.Shutdown();
                _fanOnlyGpuReadAt = 0;
                return default;
            }
            // Fork: with only the fan curve asking (window hidden), the RTX's temperature is read at most every
            // 10 seconds. Each read is three NVIDIA driver calls, and a call every second or two kept resetting the
            // RTX's idle timer, so an RTX that woke briefly stayed awake.
            if (TelemetryCoordinator.HasFanOnlyDemand && (metrics & TelemetryMetrics.Gpu) == TelemetryMetrics.GpuTemperature)
            {
                long now = Environment.TickCount64;
                if (_fanOnlyGpuReadAt != 0 && now - _fanOnlyGpuReadAt < FanOnlyGpuReadIntervalMs) return _fanOnlyGpu;
                _fanOnlyGpu = Gpu.ReadMetrics(metrics);
                _fanOnlyGpuReadAt = now;
                return _fanOnlyGpu;
            }
            return Gpu.ReadMetrics(metrics);
        }

        private const long FanOnlyGpuReadIntervalMs = 10_000;
        private NvidiaGpuControl.Metrics _fanOnlyGpu;
        private long _fanOnlyGpuReadAt;

        CpuClockSnapshot ITelemetrySources.ReadCpuClockSnapshot(TelemetryMetrics requested) => ReadDriverClocks(requested);

        private static CpuClockSnapshot ReadDriverClocks(TelemetryMetrics requested)
        {
            bool active = (requested & TelemetryMetrics.CpuClock) != 0;
            bool effective = (requested & TelemetryMetrics.CpuEffectiveClock) != 0;
            if (!active && !effective) return default;
            var sample = PreySense.Core.Hardware.CpuDriverRuntime.Telemetry?.SampleTopologyClocks(includeEffective: effective);
            if (sample is not { } clocks) return default;
            static int? Max(int? a, int? b) => a.HasValue && b.HasValue ? Math.Max(a.Value, b.Value) : a ?? b;
            return new(active ? clocks.PCoreActiveMhz : null, active ? clocks.ECoreActiveMhz : null,
                active ? Max(clocks.PCoreActiveMhz, clocks.ECoreActiveMhz) : null,
                effective ? Max(clocks.PCoreEffectiveMhz, clocks.ECoreEffectiveMhz) : null);
        }

        (int? Performance, int? Efficiency) ITelemetrySources.ReadCpuClocks()
        {
            var clocks = ReadDriverClocks(TelemetryMetrics.CpuClock);
            return (clocks.PerformanceMhz, clocks.EfficiencyMhz);
        }

        (int? ActiveMhz, int? EffectiveMhz) ITelemetrySources.ReadCpuActiveEffectiveClocks()
        {
            var clocks = ReadDriverClocks(TelemetryMetrics.CpuClock | TelemetryMetrics.CpuEffectiveClock);
            return (clocks.ActiveMhz, clocks.EffectiveMhz);
        }

        (int? Pl1Watts, int? Pl2Watts) ITelemetrySources.ReadCpuPowerLimits()
        {
            var backend = PreySense.Core.Hardware.CpuDriverRuntime.Backend;
            var controller = PreySense.Core.Hardware.CpuDriverRuntime.PowerLimits;
            if (backend is null || controller is null || !backend.TryReadMchbar(out ulong mchbar))
                return default;

            var snap = controller.ReadMmioPowerLimits(mchbar);
            if (snap is not { Success: true })
                return default;

            return (snap.Pl1Watts > 0 ? snap.Pl1Watts : null, snap.Pl2Watts > 0 ? snap.Pl2Watts : null);
        }

        (int? Percent, int? UsedMb) ITelemetrySources.ReadRamUsage()
        {
            var memory = SystemMemoryMonitor.GetMemoryInfo();
            return (memory?.UsedPercent, memory?.UsedMb);
        }

        (int? Cpu, int? Gpu) ITelemetrySources.ReadFanRpms(bool cpu, bool gpu)
        {
            var fans = _wmi.ReadThermalSensors(includeTemperatures: false, readCpuRpm: cpu, readGpuRpm: gpu);
            return (fans.CpuRpm >= 0 ? fans.CpuRpm : null, fans.GpuRpm >= 0 ? fans.GpuRpm : null);
        }

        private static int? ReadMemorySpeed()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT ConfiguredClockSpeed FROM Win32_PhysicalMemory");
                using var results = searcher.Get();
                foreach (System.Management.ManagementObject module in results)
                {
                    using (module)
                        if (module["ConfiguredClockSpeed"] is uint speed && speed > 0) return (int)speed;
                }
            }
            catch (System.Management.ManagementException) { }
            return null;
        }


        public void RefreshGpuAdapter() => NvidiaGpuControl.Shared.RefreshDevice();

        public bool SetPowerMode(byte mode)
        {
            // Fork: Battery Max runs the firmware's Eco mode; the choice is remembered for readbacks.
            bool ok = _wmi.SetPowerMode(SelectedPowerMode.ToFirmware(mode));
            if (ok)
            {
                _selectedMode.Selected(mode);
                PowerModeChanged?.Invoke(this, mode);
            }
            return ok;
        }

        public bool EnsurePowerMode(byte mode)
        {
            if (_wmi.TryGetPowerProfile(out byte firmware) && firmware == SelectedPowerMode.ToFirmware(mode))
            {
                _selectedMode.Selected(mode); // Battery Max is still told apart from Eco
                return true;
            }
            return SetPowerMode(mode);
        }

        public bool SetFanMode(byte cpuMode, byte gpuMode)
        {
            return _wmi.SetFanControl(cpuMode);
        }

        public bool SetFanSpeeds(byte cpuPercentage, byte gpuPercentage)
        {
            return _wmi.SetFanControl(2, cpuPercentage, gpuPercentage);
        }

        public void InvalidateFanTargets() => _wmi.InvalidateFanTargets();

        public (int CpuRpm, int GpuRpm)? ReadFanRpms()
        {
            int cpu = _wmi.CpuFanRpm, gpu = _wmi.GpuFanRpm;
            return cpu < 0 && gpu < 0 ? null : (cpu, gpu);
        }

        public int GetBatteryChargeLimit()
        {
            return BatteryControl.GetBatteryLimit();
        }

        public bool SetBatteryChargeLimit(int limitMode)
        {
            return BatteryControl.SetBatteryLimit(_wmi, limitMode);
        }

        public int? GetGpuMuxMode()
        {
            return _wmi.GetGpuMuxModeWmi();
        }

        public bool SetGpuMuxMode(int muxMode)
        {
            return _wmi.SetGpuMuxMode(muxMode);
        }

        public bool IsBiosDiscreteGpuActive
        {
            get
            {
                // BIOS dGPU only keeps the iGPU device node, but Windows reports it Off Line.
                return DeviceHelper.IsDiscreteGpuOnlyDisplay();
            }
        }

        public bool IsDdsAvailable => NvidiaDdsService.Instance.IsAvailable;
        // Fork: NVIDIA's display-switch session is closed after each read instead of being kept for good, so a session
        // that goes bad can't block GPU-mode reads and switches until PreySense restarts, and none is held open.
        public bool IsDdsSupported() { try { return NvidiaDdsService.Instance.IsDdsSupported(); } finally { NvidiaDdsService.Instance.Dispose(); } }
        public DdsStatus? GetDdsStatus() { try { return NvidiaDdsService.Instance.GetStatus(); } finally { NvidiaDdsService.Instance.Dispose(); } }
        public bool HasDdsBlockers() { try { return NvidiaDdsService.Instance.HasBlockingApps(); } finally { NvidiaDdsService.Instance.Dispose(); } }
        public (bool Success, string Message) SetDdsMode(DdsDisplayMode mode) => NvidiaDdsService.Instance.SetMode(mode);

        public bool? IsDiscreteGpuDisabled() => DeviceHelper.IsDisplayDeviceDisabled("VEN_10DE");

        public bool SetDiscreteGpuEnabled(bool enabled)
        {
            if (!enabled)
            {
                // Release our own NVIDIA handles first so nothing in PreySense holds the adapter.
                try { NvmlHelper.Shutdown(); } catch { }
                try { NvidiaDdsService.Instance.Dispose(); } catch { }
                bool off = DeviceHelper.SetDisplayDeviceEnabled("VEN_10DE", false);
                try { NvidiaGpuControl.Shared.RefreshDevice(); } catch { }
                return off && DeviceHelper.IsDisplayDeviceDisabled("VEN_10DE") == true;
            }

            if (!DeviceHelper.SetDisplayDeviceEnabled("VEN_10DE", true))
                return false;
            for (int i = 0; i < 40 && DeviceHelper.IsDisplayDeviceDisabled("VEN_10DE") != false; i++)
                System.Threading.Thread.Sleep(250);
            // Give the NVIDIA driver time to start before its APIs are used again.
            System.Threading.Thread.Sleep(1500);
            try { NvidiaDdsService.Instance.Dispose(); } catch { }
            try { NvmlHelper.Shutdown(); } catch { } // clears NVML's retry back-off
            try { NvidiaGpuControl.Shared.RefreshDevice(); } catch { }
            bool on = DeviceHelper.IsDisplayDeviceDisabled("VEN_10DE") == false;
            // The driver restarted, so a per-mode RTX clock limit has to be sent again.
            if (on) GpuClockLock.MarkDriverRestarted();
            return on;
        }

        public bool WakeDiscreteGpu()
        {
            try
            {
                DeviceHelper.InvalidateDisplayDevicePowerStateCache();
                int? state = DeviceHelper.GetDisplayDevicePowerState("VEN_10DE");
                if (state == 1) return true;
                if (state is null) return DeviceHelper.IsDisplayDeviceDisabled("VEN_10DE") == false;
                // Any NVML query powers the RTX up; then wait (up to 3 s) for Windows to see it awake.
                try { NvmlHelper.GetGpuPower(); } catch { }
                for (int i = 0; i < 30; i++)
                {
                    DeviceHelper.InvalidateDisplayDevicePowerStateCache();
                    if (DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") == 1) return true;
                    System.Threading.Thread.Sleep(100);
                }
                return false;
            }
            catch { return false; }
        }

        public System.Collections.Generic.IReadOnlyList<string>? GetDiscreteGpuAppNames()
        {
            try
            {
                // Ask Windows first (cached device power data, no driver call). An RTX that is asleep (D3)
                // or disabled has no apps running on it, and asking NVIDIA's driver would wake it up.
                DeviceHelper.InvalidateDisplayDevicePowerStateCache();
                int? state = DeviceHelper.GetDisplayDevicePowerState("VEN_10DE");
                if (state is >= 2 and <= 4) return System.Array.Empty<string>();
                if (state is null && DeviceHelper.IsDisplayDeviceDisabled("VEN_10DE") == true) return System.Array.Empty<string>();
                var control = NvidiaGpuControl.Shared;
                if (!control.IsValid) control.RefreshDevice();
                return control.IsValid ? control.GetActiveUserAppNames() : null;
            }
            catch { return null; }
        }

        public int? GetDiscreteGpuPowerState()
        {
            DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            return DeviceHelper.GetDisplayDevicePowerState("VEN_10DE");
        }

        public bool? IsScreenOnDiscreteGpu() => DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA");

        public bool IsRgbAvailable => _wmi.IsEnekRgbAvailable || _wmi.OemLighting.HasKeyboard;
        public System.Collections.Generic.IReadOnlyList<LightingDeviceInfo> DiscoverLightingDevices(bool refresh = false) =>
            _wmi.OemLighting.Discover(refresh: refresh);
        public int? TryGetLightingDeviceBrightness(string deviceId) =>
            _wmi.OemLighting.TryGetDeviceBrightness(deviceId);
        public void ApplyLightingDevice(string deviceId, PreySense.Core.Configuration.DeviceLightingConfig settings)
        {
            if (_wmi.OemLighting.Discover().Any(d => d.Id == deviceId && d.Kind == "Keyboard") && _lightingEngine.IsValueCreated)
                LightingEngine.StopAndWait();
            // The view model already resolved the shared palette for the confirmed mode.
            // Reading firmware again here can return the previous mode during a transition.
            _wmi.OemLighting.Apply(deviceId, settings);
            if (_hardwareIdleTimeout != null && _wmi.OemLighting.Discover().Any(d => d.Id == deviceId && d.Kind == "Keyboard"))
                _hardwareIdleTimeout.NoteLightingWritten();
        }

        public void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4) =>
            SetRgbAllZones(z1, z2, z3, z4, _wmi.Brightness);

        public void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4, byte brightness)
        {
            LightingEngine.StopAndWait();
            _wmi.SetZoneColors([z1, z2, z3, z4], brightness);
        }

        public void SetRgbHardwareEffect(int mode, byte r, byte g, byte b, byte brightness, byte speed, byte direction)
        {
            LightingEngine.StopAndWait();
            _wmi.SetRgbMode(mode, r, g, b, brightness, speed, direction);
        }

        public bool IsCoverLightingAvailable => _wmi.IsCoverLogoHidAvailable;
        public void SetCoverLogoLighting(int mode, Color color, byte brightness, byte speed, bool enabled = true)
        {
            _wmi.SetLogoLighting(mode, color.R, color.G, color.B, brightness, speed, enabled);
        }

        // WMI / platform system controls
        public bool TryGetLcdOverdrive(out bool enabled) => _wmi.TryGetLcdOverdrive(out enabled);
        public bool SetLcdOverdrive(bool enable)
        {
            return _wmi.SetLcdOverdrive(enable);
        }

        public void SetKbdBacklightTimeoutSeconds(int seconds)
        {
            _kbdTimeoutSeconds = Math.Max(0, seconds);
            bool softwareOwnsTimeout = _lightingEngine.IsValueCreated && LightingEngine.IsRunning && _kbdTimeoutSeconds > 0;
            // Animation frames reset the EC idle timer. While a software effect is running, keep the hardware timeout off.
            try { _wmi.SetLedTimeoutSeconds(softwareOwnsTimeout ? 0 : _kbdTimeoutSeconds); }
            finally
            {
                if (_lightingEngine.IsValueCreated)
                    LightingEngine.SetIdleTimeoutSeconds(_kbdTimeoutSeconds);
                _hardwareIdleTimeout?.SetTimeoutSeconds(_kbdTimeoutSeconds);
            }
        }

        public int GetUsbChargingLevel() => _wmi.GetUsbChargingLevel();
        public void SetUsbChargingLevel(int percent) => _wmi.SetUsbChargingLevel(percent);

        public int GetDisplayRefreshRate() => DisplayManager.GetCurrentRefreshRate();
        public bool SetDisplayRefreshRate(int hz) => DisplayManager.SetRefreshRate(hz);
        public System.Collections.Generic.List<int> GetSupportedRefreshRates() => DisplayManager.GetSupportedRefreshRates();




        public void Dispose()
        {
            if (_hardwareIdleTimeout != null)
            {
                _wmi.KeyboardLightingWritten -= _hardwareIdleTimeout.NoteLightingWritten;
                _hardwareIdleTimeout.Dispose();
            }
            if (_lightingEngine.IsValueCreated)
                _lightingEngine.Value.Dispose();
            _wmi.Dispose();
            TelemetryCoordinator.Reset();
            GC.SuppressFinalize(this);
        }
    }
}
