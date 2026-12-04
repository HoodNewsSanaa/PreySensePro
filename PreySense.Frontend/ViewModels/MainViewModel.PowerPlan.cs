using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PreySense.Core.Configuration;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Fork (ParkControl section): per-mode Windows power plan, Dynamic Boost (another plan while the PC sits idle) and
/// the "PreySense Highest Performance" plan. The plan that was active before is saved the first time PreySense
/// switches plans and switched back to when the mode sets none.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Test seams: list installed plans, read the active plan, activate a plan.</summary>
    internal Func<IReadOnlyList<WindowsPowerPlan>>? PowerPlanLister { get; set; }
    internal Func<Guid?>? ActivePowerPlanReader { get; set; }
    internal Func<Guid, bool>? PowerPlanActivator { get; set; }

    internal IReadOnlyList<WindowsPowerPlan> InstalledPowerPlans()
    {
        try { return (PowerPlanLister ?? WindowsPowerPlans.List)(); }
        catch (Exception ex)
        {
            AppLogger.Error("[Power plan] Listing plans failed: " + ex.Message);
            return Array.Empty<WindowsPowerPlan>();
        }
    }

    internal Guid? PowerPlanForModeIndex(int modeIndex) =>
        Guid.TryParse(SavedTuningMode(modeIndex).PowerPlan, out Guid id) ? id : null;

    internal async Task SetPowerPlanForModeIndexAsync(int modeIndex, Guid? plan)
    {
        byte mode = ModeIndexToByte(modeIndex);
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).PowerPlan = plan?.ToString("D"));
        if (mode == ActivePowerMode) await Task.Run(() => ApplyPowerPlanForMode(mode)); // PowerPlanGuard re-applies held settings to the new plan
    }

    /// <summary>
    /// Adds Windows' hidden High performance or Ultimate performance plan and returns its id, or null when
    /// Windows has no such plan on this PC.
    /// </summary>
    internal static Guid? AddPowerPlanFromTemplate(Guid template)
    {
        try
        {
            var id = WindowsPowerPlans.AddFromTemplate(template);
            if (id is null) AppLogger.Error($"[Power plan] Windows could not add plan {template:D}.");
            return id;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Power plan] " + ex.Message);
            return null;
        }
    }

    private static readonly object PowerPlanGate = new();

    /// <summary>
    /// Fork: puts the mode's Windows power mode overlay back for the current power source (Windows keeps one for
    /// plugged in and one for battery, and PreySense only set the current one when the mode was picked).
    /// </summary>
    internal void SyncOverlayForMode(byte mode)
    {
        if (_dispatcher is null || TuningConfigurationReader is not null || _disposed) return; // tests
        try
        {
            if (!ProfileManager.IsSupportedMode(mode)) return;
            if (WindowsPowerPolicy.EnsureOverlayForMode(mode))
                AppLogger.Error($"[Power plan] {GetModeTitle(mode)}: Windows power mode was out of step for this power source; set again.");
        }
        catch (Exception ex) { AppLogger.Error("[Power plan] Overlay: " + ex.Message); }
        // Fork: a mode switch or plugging in/unplugging could leave the OLED panel's content-based dimming (darker
        // corners) in the wrong state for the power source; the setting is sent to the screen again.
        PreySense.Helpers.ContentBrightness.ReapplySoon($"{GetModeTitle(mode)}");
    }

    /// <summary>
    /// Switches to the mode's plan (or its idle plan while Dynamic Boost sees no input), or back to the plan from
    /// before when the mode sets none. Runs before the mode's other plan settings, so they are written to the plan
    /// that ends up active (PowerPlanGuard also puts held values on a newly active plan).
    /// </summary>
    internal void ApplyPowerPlanForMode(byte mode)
    {
        lock (PowerPlanGate)
        {
            try { ApplyPowerPlanLocked(mode); }
            catch (Exception ex) { AppLogger.Error("[Power plan] " + ex.Message); }
        }
    }

    private void ApplyPowerPlanLocked(byte mode)
    {
        if (!ProfileManager.IsSupportedMode(mode)) return;
        var tuning = (TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning;
        var profile = ProfileForMode(tuning, mode);
        var plans = InstalledPowerPlans();
        Guid? wanted = InstalledPlanOrNull(mode, plans, profile.PowerPlan);
        Guid? idlePlan = InstalledPlanOrNull(mode, plans, profile.IdlePowerPlan);
        UpdateDynamicBoost(mode, idlePlan is not null, IdleAfter(profile));
        if (idlePlan is not null && _dynamicBoostIdle) wanted = idlePlan; // Dynamic Boost: no input for a while

        Guid? active = (ActivePowerPlanReader ?? WindowsPowerPlans.Active)();
        var activate = PowerPlanActivator ?? WindowsPowerPlans.Activate;

        if (wanted is Guid target)
        {
            string? original = tuning.OriginalPowerPlan ?? active?.ToString("D");
            if (active != target && !activate(target))
            {
                AppLogger.Error($"[Power plan] Windows refused to switch to {PlanName(plans, target)}.");
                return;
            }
            if (active != target)
            {
                AppLogger.Error($"[Power plan] {GetModeTitle(mode)}: switched to {PlanName(plans, target)}.");
                ReapplyCpuBoostAfterPlanSwitch(mode);
            }
            TuningStore.Update(cfg =>
            {
                cfg.Tuning.OriginalPowerPlan = original;
                cfg.Tuning.LastAppliedPowerPlan = target.ToString("D");
            });
        }
        else if (tuning.OriginalPowerPlan is not null)
        {
            // Switch back only if the plan is still the one PreySense chose: a plan the user picked themselves stays.
            if (Guid.TryParse(tuning.OriginalPowerPlan, out Guid original) && active != original
                && active?.ToString("D") == tuning.LastAppliedPowerPlan
                && (plans.Count == 0 || plans.Any(p => p.Id == original)))
            {
                if (activate(original))
                {
                    AppLogger.Error($"[Power plan] {GetModeTitle(mode)}: back to {PlanName(plans, original)}.");
                    ReapplyCpuBoostAfterPlanSwitch(mode);
                }
                else
                    AppLogger.Error($"[Power plan] Windows refused to switch back to {PlanName(plans, original)}.");
            }
            TuningStore.Update(cfg =>
            {
                cfg.Tuning.OriginalPowerPlan = null;
                cfg.Tuning.LastAppliedPowerPlan = null;
            });
        }
    }

    /// <summary>
    /// A mode's CPU Boost value is written to the active plan when the mode is set, before the mode extras switch
    /// plans; written again here so it lands on the plan that is now active.
    /// </summary>
    private void ReapplyCpuBoostAfterPlanSwitch(byte mode)
    {
        try
        {
            if (!IsModeCpuBoostTuningEnabled(mode)) return;
            if (!(CpuBoostWriter ?? PowerLimitController.SetCpuBoost)(CpuBoostModeForMode(mode)))
                AppLogger.Error("[Power plan] CPU boost could not be written to the new plan.");
        }
        catch (Exception ex) { AppLogger.Error("[Power plan] CPU boost: " + ex.Message); }
    }

    private Guid? InstalledPlanOrNull(byte mode, IReadOnlyList<WindowsPowerPlan> plans, string? saved)
    {
        if (!Guid.TryParse(saved, out Guid id)) return null;
        if (plans.Count > 0 && plans.All(p => p.Id != id))
        {
            AppLogger.Error($"[Power plan] {GetModeTitle(mode)}: plan {id:D} is no longer installed.");
            return null;
        }
        return id;
    }

    private static string PlanName(IReadOnlyList<WindowsPowerPlan> plans, Guid id) =>
        plans.FirstOrDefault(p => p.Id == id).Name ?? id.ToString("D");

    // ---- Dynamic Boost -------------------------------------------------------------------------------------------

    internal const int DefaultIdleMinutes = 5;

    /// <summary>Idle-time choices in minutes for Dynamic Boost.</summary>
    internal static readonly int[] IdleMinutesChoices = { 1, 2, 5, 10, 15, 30 };

    private static TimeSpan IdleAfter(ModeTuningConfig profile) =>
        TimeSpan.FromMinutes(profile.IdleMinutes is >= 1 and <= 120 ? profile.IdleMinutes.Value : DefaultIdleMinutes);

    /// <summary>Test seam: time since the last keyboard, mouse or touch input (null = unknown).</summary>
    internal Func<TimeSpan?>? LastInputReader { get; set; }

    /// <summary>Test seam: true while an app keeps the display on.</summary>
    internal Func<bool>? DisplayKeptOnReader { get; set; }

    private System.Threading.Timer? _dynamicBoostTimer;
    private volatile bool _dynamicBoostIdle;
    private byte _dynamicBoostMode;
    private TimeSpan _dynamicBoostIdleAfter;

    /// <summary>True while Dynamic Boost has the idle plan in place.</summary>
    internal bool DynamicBoostIdle => _dynamicBoostIdle;

    internal Guid? IdlePowerPlanForModeIndex(int modeIndex) =>
        Guid.TryParse(SavedTuningMode(modeIndex).IdlePowerPlan, out Guid id) ? id : null;

    internal int IdleMinutesForModeIndex(int modeIndex) => (int)IdleAfter(SavedTuningMode(modeIndex)).TotalMinutes;

    internal async Task SetIdlePowerPlanForModeIndexAsync(int modeIndex, Guid? plan)
    {
        byte mode = ModeIndexToByte(modeIndex);
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).IdlePowerPlan = plan?.ToString("D"));
        if (mode == ActivePowerMode) await Task.Run(() => ApplyPowerPlanForMode(mode));
    }

    internal async Task SetIdleMinutesForModeIndexAsync(int modeIndex, int minutes)
    {
        byte mode = ModeIndexToByte(modeIndex);
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).IdleMinutes = minutes == DefaultIdleMinutes ? null : minutes);
        if (mode == ActivePowerMode) await Task.Run(() => ApplyPowerPlanForMode(mode));
    }

    /// <summary>
    /// Starts, retimes or stops the idle check. It sleeps until the idle time could be reached; once idle, it looks
    /// for input every second so the mode's plan is back almost as soon as the PC is used.
    /// </summary>
    private void UpdateDynamicBoost(byte mode, bool enabled, TimeSpan idleAfter)
    {
        if (!enabled || _disposed)
        {
            StopDynamicBoost();
            return;
        }
        _dynamicBoostMode = mode;
        _dynamicBoostIdleAfter = idleAfter;
        if (_dispatcher is null) return; // tests call DynamicBoostTick themselves
        _dynamicBoostTimer ??= new System.Threading.Timer(_ => DynamicBoostTick(), null,
            System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
        ScheduleDynamicBoost(_dynamicBoostIdle ? TimeSpan.Zero : idleAfter);
    }

    private void ScheduleDynamicBoost(TimeSpan due)
    {
        if (due < TimeSpan.FromSeconds(1)) due = TimeSpan.FromSeconds(1);
        try { _dynamicBoostTimer?.Change(due, System.Threading.Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Stops holding the mode's core parking and minimum processor state while the idle plan is in place, so
    /// PowerPlanGuard doesn't copy them onto it. Their saved Windows values stay, for when the mode lets go of them.
    /// </summary>
    private void ReleaseParkControlHolds()
    {
        if (PlanSettingWriter is not null) return; // tests
        foreach (var setting in ParkControlHeldSettings)
            PowerPlanGuard.Release(setting);
    }

    private static readonly PowerPlanSetting[] ParkControlHeldSettings =
    {
        ProcessorPolicySettings.UnparkedCoresEfficient, ProcessorPolicySettings.UnparkedCoresPerformance,
        ProcessorPolicySettings.MinStateEfficientCores, ProcessorPolicySettings.MinStatePerformanceCores,
        ProcessorPolicySettings.MaxUnparkedCoresEfficient, ProcessorPolicySettings.MaxUnparkedCoresPerformance,
        ProcessorPolicySettings.ParkingIncreasePolicy, ProcessorPolicySettings.ParkingDecreasePolicy,
        ProcessorPolicySettings.ParkingIncreaseTime, ProcessorPolicySettings.ParkingDecreaseTime,
    };

    /// <summary>Stops the idle check (mode without Dynamic Boost, or PreySense closing).</summary>
    internal void StopDynamicBoost()
    {
        lock (PowerPlanGate)
        {
            _dynamicBoostTimer?.Dispose();
            _dynamicBoostTimer = null;
            _dynamicBoostIdle = false;
        }
    }

    internal void DynamicBoostTick()
    {
        if (_disposed) { StopDynamicBoost(); return; }
        lock (PowerPlanGate)
        {
            try
            {
                TimeSpan? since = (LastInputReader ?? WindowsPowerPlans.TimeSinceLastInput)();
                if (since is not TimeSpan idleFor) { ScheduleDynamicBoost(TimeSpan.FromSeconds(30)); return; }
                // A game or video keeping the display on is in use, even with no keyboard or mouse input.
                bool idle = idleFor >= _dynamicBoostIdleAfter && !(DisplayKeptOnReader ?? WindowsPowerPlans.DisplayKeptOn)();
                if (idle != _dynamicBoostIdle)
                {
                    _dynamicBoostIdle = idle;
                    AppLogger.Error(idle
                        ? $"[Dynamic Boost] No input for {(int)idleFor.TotalMinutes} min: idle plan."
                        : "[Dynamic Boost] Input again: back to the mode's plan.");
                    ApplyPowerPlanLocked(_dynamicBoostMode); // also retimes the check
                    // The idle plan keeps its own core parking and frequency scaling; the mode's come back on input.
                    if (idle) ReleaseParkControlHolds();
                    else ApplyProcessorPolicyForMode(_dynamicBoostMode);
                    return;
                }
                ScheduleDynamicBoost(idle ? TimeSpan.FromSeconds(1)
                    : idleFor >= _dynamicBoostIdleAfter ? TimeSpan.FromSeconds(30) // display kept on: look again later
                    : _dynamicBoostIdleAfter - idleFor);
            }
            catch (Exception ex) { AppLogger.Error("[Dynamic Boost] " + ex.Message); }
        }
    }

    /// <summary>
    /// Live state for the ParkControl section: the active plan's name, parked logical processors, and whether
    /// Dynamic Boost is running and has the idle plan in place. Reads Windows, so call it off the UI thread.
    /// </summary>
    internal (string? Plan, (int Parked, int Total)? Cores, bool BoostRunning, bool BoostIdle) ParkControlSnapshot()
    {
        string? plan = null;
        try
        {
            if ((ActivePowerPlanReader ?? WindowsPowerPlans.Active)() is Guid active)
                plan = PlanName(InstalledPowerPlans(), active);
        }
        catch { }
        return (plan, WindowsPowerPlans.ParkedCores(), _dynamicBoostTimer is not null, _dynamicBoostIdle);
    }

    // ---- PreySense Highest Performance ---------------------------------------------------------------------------

    /// <summary>Makes the "PreySense Highest Performance" plan (or finds the one made before) and returns its id.</summary>
    internal Guid? EnsurePreySensePowerPlan()
    {
        try
        {
            var existing = InstalledPowerPlans().FirstOrDefault(p => WindowsPowerPlans.IsPreySensePlan(p.Name));
            if (existing.Id != Guid.Empty) return existing.Id;
            var id = WindowsPowerPlans.CreateHighestPerformance();
            if (id is Guid made)
            {
                TuningStore.Update(cfg => cfg.Tuning.PreySensePowerPlan = made.ToString("D"));
                AppLogger.Error($"[Power plan] Made {WindowsPowerPlans.PreySenseHighestPerformanceName} ({made:D}).");
            }
            else AppLogger.Error("[Power plan] Windows refused to make the PreySense Highest Performance plan.");
            return id;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Power plan] " + ex.Message);
            return null;
        }
    }
}
