using System;
using System.Drawing;
using PreySense.Mode;

namespace PreySense.Core.Services
{
    public enum PowerSourceKind
    {
        Unknown = -1,
        Battery = 0,
        Ac = 1
    }

    public readonly record struct HardwareTelemetry(
        int CpuTemp,
        int GpuTemp,
        int CpuRpm,
        int GpuRpm,
        int CpuFanMaxRpm,
        int GpuFanMaxRpm,
        float BatteryPercent,
        bool IsAcConnected,
        int BatteryDischargeRateMw,
        float? CpuPkgPowerWatts = null,
        PowerSourceKind PowerSource = PowerSourceKind.Ac
    );

    /// <summary>
    /// Unified hardware control and telemetry interface for PreySense.
    /// Cleanly isolates the UI from Acer WMI, NVAPI, ENEK HID, and CPU driver MSR specifics.
    /// </summary>
    public interface IHardwareService
    {
        // Power source state (live AC/battery transitions use Acer APGeEvent via TurboKeyWatcher)
        PowerSourceKind GetPowerSource();

        // Power Profiles
        byte CurrentPowerMode { get; }
        bool TryGetPowerMode(out byte mode) { mode = CurrentPowerMode; return true; }
        bool SetPowerMode(byte mode);
        /// <summary>
        /// Fork: like <see cref="SetPowerMode"/>, but sends nothing when the firmware is already in that mode, so
        /// starting PreySense doesn't make the firmware reload its mode (a brief change of fans and power limits).
        /// </summary>
        bool EnsurePowerMode(byte mode) => SetPowerMode(mode);
        event EventHandler<byte>? PowerModeChanged;

        // Fan Control
        bool SetFanMode(byte cpuMode, byte gpuMode);
        bool SetFanSpeeds(byte cpuPercentage, byte gpuPercentage);
        void InvalidateFanTargets() { }
        /// <summary>Fork: the fans' measured speeds (rpm), or null when they can't be read.</summary>
        (int CpuRpm, int GpuRpm)? ReadFanRpms() => null;

        // Battery Control
        int GetBatteryChargeLimit();
        bool SetBatteryChargeLimit(int limitMode);

        // GPU Limits (power limits are governed via NVPCF / driver)
        int? GetGpuMuxMode();
        bool SetGpuMuxMode(int muxMode);
        bool IsBiosDiscreteGpuActive { get; }

        // NVIDIA Advanced Optimus (Dynamic Display Switch / DDS - Reboot-Free)
        bool IsDdsAvailable { get; }
        void RefreshGpuAdapter() { }
        bool IsDdsSupported();
        Gpu.DdsStatus? GetDdsStatus();
        bool HasDdsBlockers();
        (bool Success, string Message) SetDdsMode(Gpu.DdsDisplayMode mode);

        // Switch the NVIDIA adapter off/on in Windows (Device Manager disable/enable): Move apps off the RTX
        // restarts it this way, and startup re-enables an RTX left disabled.
        bool? IsDiscreteGpuDisabled() => null;
        bool SetDiscreteGpuEnabled(bool enabled) => false;
        /// <summary>Apps that may be games or other real work on the NVIDIA GPU; null when it can't be determined.</summary>
        System.Collections.Generic.IReadOnlyList<string>? GetDiscreteGpuAppNames() => null;

        /// <summary>
        /// Fork: the RTX's Windows device power state (1 = D0 awake … 4 = D3 asleep) from cached
        /// device data, without calling the NVIDIA driver. Null when unknown, missing or disabled.
        /// </summary>
        int? GetDiscreteGpuPowerState() => null;

        /// <summary>
        /// Fork: wakes an asleep RTX and waits until it is awake (D0). NVIDIA's display-switch API fails
        /// while the RTX sleeps, so GPU mode switches call this first. Returns true when it is awake.
        /// </summary>
        bool WakeDiscreteGpu() => true;
        bool? IsScreenOnDiscreteGpu() => null;

        // RGB Keyboard Lighting
        bool IsRgbAvailable => true;
        void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4);
        void SetRgbAllZones(Color z1, Color z2, Color z3, Color z4, byte brightness);
        void SetRgbHardwareEffect(int mode, byte r, byte g, byte b, byte brightness, byte speed, byte direction);
        int? TryGetLightingDeviceBrightness(string deviceId) => null;

        // Cover / Top Logo Backlight
        bool IsCoverLightingAvailable => false;
        void SetCoverLogoLighting(int mode, Color color, byte brightness, byte speed, bool enabled = true);

        // Native WMI / platform system controls
        bool TryGetLcdOverdrive(out bool enabled) { enabled = false; return false; }
        bool SetLcdOverdrive(bool enable);
        void SetKbdBacklightTimeoutSeconds(int seconds);
        int GetUsbChargingLevel();
        void SetUsbChargingLevel(int percent);

        // Display & Vision
        int GetDisplayRefreshRate();
        bool SetDisplayRefreshRate(int hz);
        System.Collections.Generic.List<int> GetSupportedRefreshRates();

    }
}
