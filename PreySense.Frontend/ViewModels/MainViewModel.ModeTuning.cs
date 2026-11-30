using System;
using PreySense.Core.Driver;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

public partial class MainViewModel
{
    // Per-mode CPU boost and Tau helpers live separately from driver tuning
    // and calibration workflows so mode editing is easier to navigate.
    public static readonly string[] CpuBoostModeNames =
    [
        "Disabled",
        "Enabled",
        "Aggressive",
        "Efficient Enabled",
        "Efficient Aggressive",
        "Aggressive At Guaranteed",
        "Efficient Aggressive At Guaranteed"
    ];

    public int CpuBoostForMode(byte mode) => mode switch
    {
        0x05 => CustomTurboCpuBoost,
        0x04 => CustomPerfCpuBoost,
        0x01 => CustomBalancedCpuBoost,
        0x06 => CustomEcoCpuBoost,
        PreySense.Mode.ProfileManager.BatteryMax => CustomBatteryMaxCpuBoost,
        _ => CustomQuietCpuBoost
    };

    public int CpuBoostForModeIndex(int modeIndex) => modeIndex switch
    {
        0 => CustomEcoCpuBoost,
        1 => CustomQuietCpuBoost,
        2 => CustomBalancedCpuBoost,
        3 => CustomPerfCpuBoost,
        4 => CustomTurboCpuBoost,
        5 => CustomBatteryMaxCpuBoost,
        _ => CustomTurboCpuBoost
    };

    public void SetCpuBoostForModeIndex(int modeIndex, int boostMode)
    {
        int boost = Math.Clamp(boostMode, 0, 6);
        switch (modeIndex)
        {
            case 0: CustomEcoCpuBoost = boost; break;
            case 1: CustomQuietCpuBoost = boost; break;
            case 2: CustomBalancedCpuBoost = boost; break;
            case 3: CustomPerfCpuBoost = boost; break;
            case 5: CustomBatteryMaxCpuBoost = boost; break;
            default: CustomTurboCpuBoost = boost; break;
        }
    }

    public int CpuBoostModeForMode(byte mode) => Math.Clamp(CpuBoostForMode(mode), 0, 6);

    public int CpuBoostModeForModeIndex(int index) => Math.Clamp(CpuBoostForModeIndex(index), 0, 6);

    private bool _lastCpuBoostApplySucceeded = true;

    internal Func<int, bool>? CpuBoostWriter { get; set; }

    private bool IsModeCpuBoostTuningEnabled(byte mode)
    {
        var tuning = (TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning;
        return tuning.EnableCpuBoostTuningControl && ProfileForMode(tuning, mode).ApplyCpuBoost;
    }

    public bool ApplyCpuBoostForMode(byte mode)
    {
        QueueModeExtras(mode);
        if (!IsModeCpuBoostTuningEnabled(mode)) return true;
        int boost = CpuBoostModeForMode(mode);
        if (_dispatcher == null || _dispatcher.CheckAccess()) CpuBoostMode = boost;
        else _ = _dispatcher.BeginInvoke(() => CpuBoostMode = boost);
        _lastCpuBoostApplySucceeded = (CpuBoostWriter ?? PowerLimitController.SetCpuBoost)(boost);
        if (!_lastCpuBoostApplySucceeded) DiagnosticMessage = "Could not apply CPU boost.";
        return _lastCpuBoostApplySucceeded;
    }

    private static readonly object ModeExtrasLock = new();
    private System.Threading.Tasks.Task? _modeExtrasChain;
    private int _modeExtrasGeneration;

    /// <summary>
    /// Fork: the Mode Extras (CPU caps, EPP, PCIe, NVIDIA settings, keyboard lighting, RTX guard) run in
    /// the background, one switch at a time, after the mode itself is confirmed. Some of them can take seconds
    /// (stopping NVIDIA's services, waking NVIDIA's driver), and the mode switcher must not wait for them. When
    /// modes are switched quickly, only the latest mode's extras are applied.
    /// </summary>
    private void QueueModeExtras(byte mode)
    {
        if (_dispatcher is null) { ApplyModeExtrasNow(mode); return; } // tests and design-time: run in place
        int generation = System.Threading.Interlocked.Increment(ref _modeExtrasGeneration);
        lock (ModeExtrasLock)
        {
            var previous = _modeExtrasChain ?? System.Threading.Tasks.Task.CompletedTask;
            _modeExtrasChain = previous.ContinueWith(_ =>
            {
                if (generation != System.Threading.Volatile.Read(ref _modeExtrasGeneration) || _disposed) return;
                ApplyModeExtrasNow(mode);
            }, System.Threading.Tasks.TaskScheduler.Default);
        }
    }

    /// <summary>When this PreySense process started (Environment.TickCount64).</summary>
    private static readonly long ProcessStartedAt = Environment.TickCount64 -
        (long)Math.Max(0, (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds);

    /// <summary>
    /// Fork: right after sign-in, Windows, NVIDIA's driver and its services are still starting. The settings that
    /// talk to them (PCIe link saving, the RTX clock cap, NVIDIA's preferred GPU, the RTX guard) wait until
    /// PreySense has been running this long, so they don't pile onto the desktop appearing. They usually match
    /// what was set before the restart anyway.
    /// </summary>
    internal static readonly TimeSpan SignInSettleTime = TimeSpan.FromSeconds(20);

    private void WaitForSignInToSettle()
    {
        long remaining = (long)SignInSettleTime.TotalMilliseconds - (Environment.TickCount64 - ProcessStartedAt);
        if (remaining > 0 && !_disposed) System.Threading.Thread.Sleep((int)remaining);
    }

    private void ApplyModeExtrasNow(byte mode)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        SyncOverlayForMode(mode);
        ApplyPowerPlanForMode(mode); // first, so the settings below land on the plan that ends up active
        ApplyCpuFrequencyCapForMode(mode);
        ApplyCpuMaxStateForMode(mode);
        ApplyProcessorPolicyForMode(mode);
        ApplyKeyboardLightingForMode(mode);
        ApplyPhysxForMode(mode);
        // NVIDIA's driver, its services and the RTX's PCIe link: never during a GPU mode switch or an RTX restart,
        // nor in the seconds after one (overlapping them froze the system).
        if (_dispatcher is null) // tests
        {
            ApplyPcieLinkPowerSavingForMode(mode);
            ApplyGpuClockLockForMode(mode);
            ApplyPreferredGpuForMode(mode);
            ApplyRtxGuardForMode(mode);
        }
        else
        {
            WaitForSignInToSettle();
            WaitForGpuSwitchToSettle();
            ApplyPcieLinkPowerSavingForMode(mode);
            // The NVIDIA calls inside take the hardware gate themselves, so they never overlap a switch.
            ApplyGpuClockLockForMode(mode);
            ApplyPreferredGpuForMode(mode);
            // Stopping the NVIDIA app container can take a while; it doesn't affect display switching, so it runs
            // outside the gate and never holds up a GPU tile click.
            ApplyRtxGuardForMode(mode);
        }
        if (started.ElapsedMilliseconds > 3000)
            AppLogger.Log($"[Mode extras] {GetModeTitle(mode)} took {started.ElapsedMilliseconds} ms (in the background).");
    }

    private async System.Threading.Tasks.Task<bool> ApplyCpuBoostForModeAsync(byte mode)
    {
        QueueModeExtras(mode);
        if (!IsModeCpuBoostTuningEnabled(mode)) return true;
        return await WriteCpuBoostAsync(mode);
    }

    private async System.Threading.Tasks.Task<bool> WriteCpuBoostAsync(byte mode)
    {
        int boost = CpuBoostModeForMode(mode);
        if (_dispatcher == null || _dispatcher.CheckAccess()) CpuBoostMode = boost;
        else _ = _dispatcher.BeginInvoke(() => CpuBoostMode = boost);
        bool applied = await System.Threading.Tasks.Task.Run(() => (CpuBoostWriter ?? PowerLimitController.SetCpuBoost)(boost));
        _lastCpuBoostApplySucceeded = applied;
        if (!applied) DiagnosticMessage = "Could not apply CPU boost.";
        return applied;
    }

    public int TauForMode(byte mode) => Math.Clamp(mode switch
    {
        0x05 => CustomTurboTau,
        0x04 => CustomPerfTau,
        0x01 => CustomBalancedTau,
        0x06 => CustomEcoTau,
        PreySense.Mode.ProfileManager.BatteryMax => CustomBatteryMaxTau,
        _ => CustomQuietTau
    }, 0, CpuPowerLimitConfiguration.InfiniteTauSliderValue);

    public void SetTauForModeIndex(int modeIndex, int tauSeconds)
    {
        int tau = Math.Clamp(tauSeconds, 0, CpuPowerLimitConfiguration.InfiniteTauSliderValue);
        switch (modeIndex)
        {
            case 0: CustomEcoTau = tau; break;
            case 1: CustomQuietTau = tau; break;
            case 2: CustomBalancedTau = tau; break;
            case 3: CustomPerfTau = tau; break;
            case 5: CustomBatteryMaxTau = tau; break;
            default: CustomTurboTau = tau; break;
        }
        TauSeconds = tau;
    }

    public int EffectivePlatformPl1Limit => CpuPowerLimitConfiguration.MaxPowerLimitWatts;

    public int LimitPl1ToPlatform(int pl1Watts) =>
        Math.Clamp(pl1Watts, 5, EffectivePlatformPl1Limit);

    public int LimitPl2(int pl1Watts, int pl2Watts) =>
        Math.Clamp(pl2Watts, LimitPl1ToPlatform(pl1Watts),
            CpuPowerLimitConfiguration.MaxPowerLimitWatts);
}
