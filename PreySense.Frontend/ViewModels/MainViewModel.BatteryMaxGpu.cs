using System;
using System.Threading;
using System.Threading.Tasks;
using PreySense.Core.Configuration;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Gpu;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Fork: "Battery Max on Intel only". Selecting Battery Max puts everything on the integrated GPU in one go: the
/// GPU mode is switched to Optimus if the screen could be on the RTX (Advanced Optimus or Auto), the RTX guard runs
/// and NVIDIA's preferred GPU is Integrated graphics whatever the mode's own settings say, and once the switch has
/// settled PreySense offers to restart the apps still on the RTX and sets the screen's lowest refresh rate. On by
/// default; Settings turns it off.
/// </summary>
public partial class MainViewModel
{
    public bool IsBatteryMaxIntelOnlyEnabled
    {
        get
        {
            try { return TuningStore.GetCurrent().General.BatteryMaxIntelOnly; }
            catch { return true; }
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ToggleBatteryMaxIntelOnly()
    {
        bool enabled = !IsBatteryMaxIntelOnlyEnabled;
        try { TuningStore.Update(cfg => cfg.General.BatteryMaxIntelOnly = enabled); }
        catch (Exception ex)
        {
            DiagnosticMessage = $"Could not save Battery Max on Intel only: {ex.Message}";
            return;
        }
        OnPropertyChanged(nameof(IsBatteryMaxIntelOnlyEnabled));
        DiagnosticMessage = enabled
            ? "Battery Max will switch to Optimus, keep everything on the integrated GPU and use the lowest refresh rate."
            : "Battery Max will use its own GPU settings.";
        if (ActivePowerMode == ProfileManager.BatteryMax)
        {
            byte mode = ActivePowerMode;
            _ = Task.Run(() => { ApplyPreferredGpuForMode(mode); ApplyRtxGuardForMode(mode); });
        }
    }

    /// <summary>True when this mode is Battery Max and "Battery Max on Intel only" is on.</summary>
    internal static bool BatteryMaxOnIntel(PreySenseConfig config, byte mode) =>
        mode == ProfileManager.BatteryMax && config.General.BatteryMaxIntelOnly;

    private bool BatteryMaxOnIntel(byte mode)
    {
        if (mode != ProfileManager.BatteryMax) return false;
        try { return BatteryMaxOnIntel(TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent(), mode); }
        catch { return false; }
    }

    /// <summary>
    /// Set from the moment Battery Max decides to switch the GPU mode until that switch ends, so the mode's extras
    /// (NVIDIA's driver, its services, the PCIe link) wait for it instead of running next to the display switch.
    /// </summary>
    private volatile bool _gpuSwitchQueued;

    /// <summary>
    /// What Battery Max needs from the GPU tile: Optimus when the screen could be on the RTX (Advanced Optimus or
    /// Auto), nothing when it's already Optimus. Firmware dGPU Only needs a restart, so it is only reported.
    /// </summary>
    internal enum BatteryMaxGpuStep { None, SwitchToOptimus, NeedsRestart }

    internal static BatteryMaxGpuStep BatteryMaxGpuStepFor(bool biosDiscrete, int gpuModePreference) =>
        biosDiscrete ? BatteryMaxGpuStep.NeedsRestart
        : gpuModePreference == 0 ? BatteryMaxGpuStep.None
        : BatteryMaxGpuStep.SwitchToOptimus;

    /// <summary>
    /// Called once Battery Max is confirmed, before its extras are queued. Reads only PreySense's own settings
    /// (never NVIDIA's API, which would wake the RTX) to decide whether the GPU mode has to change. The screen's
    /// lowest refresh rate is set last, once any switch has settled: moving the screen to another GPU can change
    /// which rates it offers, and changing the rate next to a display switch is asking for trouble.
    /// </summary>
    private void StartBatteryMaxGpuSwitch(byte mode)
    {
        if (TuningConfigurationReader is not null || _dispatcher is null || _hw is not ProductionHardwareService) return; // tests
        if (!BatteryMaxOnIntel(mode)) return;
        int preference;
        try { preference = ConfigurationService.Instance.GetCurrent().Session.GpuModePreference; }
        catch { return; }
        var step = BatteryMaxGpuStepFor(IsBiosDiscreteGpuActive, preference);
        if (step == BatteryMaxGpuStep.NeedsRestart)
            DiagnosticMessage = "Battery Max can't move the screen to the integrated GPU while dGPU Only is set: select Auto and restart.";
        else if (step == BatteryMaxGpuStep.None)
            OfferToMoveOffRtxSoon(); // already Optimus: the guard takes it from here

        bool switching = step == BatteryMaxGpuStep.SwitchToOptimus;
        if (switching)
        {
            _gpuSwitchQueued = true;
            AppLogger.Log("[Battery Max] Switching the GPU mode to Optimus.");
        }
        _ = Task.Run(async () =>
        {
            try
            {
                // Let the mode switch itself finish first; the extras wait for a queued switch meanwhile.
                await Task.Delay(TimeSpan.FromSeconds(1));
                if (_disposed || ActivePowerMode != ProfileManager.BatteryMax) return;
                if (switching)
                {
                    // Optimus moves the screen to Intel; once it has settled, OnGpuModeSwitched re-applies what
                    // follows the screen and offers to restart the apps still on the RTX.
                    try { await _dispatcher.InvokeAsync(() => SetGpuMuxModeAsync((int)DdsDisplayMode.Optimus)).Task.Unwrap(); }
                    finally { _gpuSwitchQueued = false; }
                }
                await WaitForGpuSwitchToSettleAsync();
                if (_disposed || ActivePowerMode != ProfileManager.BatteryMax) return;
                await SetLowestRefreshRateAsync();
            }
            catch (Exception ex) { AppLogger.Error("[Battery Max] GPU switch or refresh rate failed: " + ex.Message); }
            finally { _gpuSwitchQueued = false; }
        });
    }

    /// <summary>The screen's lowest refresh rate, read now (the list depends on which GPU drives it).</summary>
    private async Task SetLowestRefreshRateAsync()
    {
        var rates = await Task.Run(() => _hw.GetSupportedRefreshRates());
        int? lowest = LowestRefreshRate(rates);
        if (lowest is not int hz) return;
        await _dispatcher.InvokeAsync(() =>
        {
            ApplyRefreshRateOptions(rates, CurrentRefreshRate);
            return SetRefreshRateAsync(hz);
        }).Task.Unwrap();
    }

    internal static int? LowestRefreshRate(System.Collections.Generic.IEnumerable<int>? rates)
    {
        int? lowest = null;
        foreach (int rate in rates ?? Array.Empty<int>())
            if (rate > 0 && (lowest is null || rate < lowest)) lowest = rate;
        return lowest;
    }
}
