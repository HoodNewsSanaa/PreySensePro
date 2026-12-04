using System;
using System.Linq;
using System.Threading;
using PreySense.Core.Configuration;
using PreySense.Core.Hardware;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Helpers;
using PreySense.Mode;

namespace PreySense.Frontend.Services
{
    /// <summary>
    /// Fork: PreySense's step at boot, before anyone signs in, like PredatorSense's own services. It puts the firmware
    /// in the saved power mode for the current power source (AC or battery), and then gives that mode what Windows
    /// and the CPU need from it before the desktop appears: Windows' power mode, the mode's power plan, and the CPU
    /// power limits (PL1, PL2, Tau). PreySense, starting at sign-in, then finds them already set. It sends nothing
    /// to the NVIDIA driver and touches no lighting or display, and it exits at once. Nothing is sent that is
    /// already in place.
    /// </summary>
    internal static class BootRestore
    {
        public const string Argument = "--boot-restore";

        /// <summary>How long the firmware is given to load its own CPU limits after a mode switch, before ours go in.</summary>
        private const int FirmwareSettleMs = 2000;

        internal static bool IsInvocation(string[] args) =>
            args.Length == 1 && args[0].Equals(Argument, StringComparison.OrdinalIgnoreCase);

        /// <summary>The mode to restore for this power source, or null to leave the firmware alone.</summary>
        internal static byte? ModeFor(PowerSourceKind source, byte acMode, byte batteryMode) => source switch
        {
            PowerSourceKind.Battery => ProfileManager.IsSupportedMode(batteryMode) ? batteryMode : ProfileManager.DefaultBatterySourceMode,
            PowerSourceKind.Ac => ProfileManager.IsSupportedMode(acMode) ? acMode : null,
            _ => null
        };

        /// <summary>
        /// The CPU limits to write at boot for the mode, or null when the mode keeps the firmware's own: tuning off,
        /// CPU limits off, the mode has none of its own, or they are out of range (the same checks as at sign-in).
        /// </summary>
        internal static (int Pl1, int Pl2, int Tau)? CpuLimitsFor(PreySenseConfig config, byte mode)
        {
            if (!config.General.HardwareTuningEnabled || !config.Tuning.EnableCpuPowerLimitControl) return null;
            if (!ProfileManager.IsSupportedMode(mode)) return null;
            var profile = MainViewModel.ProfileForMode(config.Tuning, mode);
            if (!profile.ApplyCpuLimits || profile.CpuPl1Watts is not int pl1 || profile.CpuPl2Watts is not int pl2) return null;
            int tau = profile.TauSeconds ?? 0;
            if (pl1 is < 5 or > 300 || pl2 < pl1 || pl2 > 300 || tau is < 0 or > 449) return null;
            return (pl1, pl2, tau);
        }

        /// <summary>
        /// The power plan to switch to at boot, or null. Only once PreySense has saved the plan from before (so it
        /// can still switch back to it), and only a plan that is installed and isn't already active. Dynamic Boost's
        /// idle plan waits for sign-in: it follows input.
        /// </summary>
        internal static Guid? PowerPlanFor(TuningConfig tuning, byte mode, Guid? active, System.Collections.Generic.IReadOnlyList<Guid> installed)
        {
            if (!ProfileManager.IsSupportedMode(mode) || tuning.OriginalPowerPlan is null) return null;
            if (!Guid.TryParse(MainViewModel.ProfileForMode(tuning, mode).PowerPlan, out Guid plan)) return null;
            if (plan == active || !installed.Contains(plan)) return null;
            return plan;
        }

        public static int Run()
        {
            try
            {
                var config = ConfigurationService.Instance.GetCurrent();
                var session = config.Session;
                byte? mode;
                bool switched = false;
                using (var wmi = new WmiController())
                {
                    // Fork: with switching off, the last mode comes back at boot, whatever the power source.
                    mode = config.General.SwitchModeWithPowerSource
                        ? ModeFor(wmi.ReadPowerSource(), session.AcPowerMode, session.BatteryPowerMode)
                        : ProfileManager.IsSupportedMode(session.ActivePowerMode) ? session.ActivePowerMode : null;
                    if (mode is null) return 0;
                    byte firmware = ProfileManager.FirmwareMode(mode.Value);
                    if (!wmi.TryGetPowerProfile(out byte current) || current != firmware)
                    {
                        if (!wmi.SetPowerMode(firmware))
                        {
                            AppLogger.Error($"[Boot restore] Could not set mode 0x{firmware:X2}: failed.");
                            return 1;
                        }
                        switched = true;
                    }
                }
                ApplyWindowsPower(config.Tuning, mode.Value);
                ApplyCpuLimits(config, mode.Value, switched);
                return 0;
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Boot restore] error: " + ex.Message);
                return 1;
            }
        }

        private static void ApplyWindowsPower(TuningConfig tuning, byte mode)
        {
            try
            {
                if (WindowsPowerPolicy.EnsureOverlayForMode(mode))
                    AppLogger.Log($"[Boot restore] Windows power mode set for {ProfileManager.FactoryProfileName(mode)}.");
            }
            catch (Exception ex) { AppLogger.Error("[Boot restore] Windows power mode: " + ex.Message); }
            try
            {
                var installed = WindowsPowerPlans.List().Select(p => p.Id).ToList();
                if (PowerPlanFor(tuning, mode, WindowsPowerPlans.Active(), installed) is Guid plan)
                {
                    if (WindowsPowerPlans.Activate(plan)) AppLogger.Log($"[Boot restore] Power plan {plan:D} switched on.");
                    else AppLogger.Error($"[Boot restore] Windows refused power plan {plan:D}.");
                }
            }
            catch (Exception ex) { AppLogger.Error("[Boot restore] Power plan: " + ex.Message); }
        }

        private static void ApplyCpuLimits(PreySenseConfig config, byte mode, bool firmwareSwitched)
        {
            if (CpuLimitsFor(config, mode) is not { } limits) return;
            try
            {
                // A firmware mode switch reloads the CPU limits a moment later: ours go in after it.
                if (firmwareSwitched) Thread.Sleep(FirmwareSettleMs);
                var backend = CpuDriverRuntime.Backend;
                var cpu = CpuDriverRuntime.PowerLimits;
                if (backend is null || cpu is null)
                {
                    AppLogger.Error("[Boot restore] CPU limits: " + CpuDriverRuntime.Status);
                    return;
                }
                if (!backend.TryReadMchbar(out ulong mchbar))
                {
                    AppLogger.Error("[Boot restore] CPU limits: could not find the CPU power registers.");
                    return;
                }
                var result = cpu.ExecuteCombinedTransaction(mchbar, limits.Pl1, limits.Pl2, true, limits.Tau,
                    config.Tuning.FactoryStaticCpuPl1Watts, config.Tuning.FactoryStaticCpuPl2Watts);
                if (result.Success)
                    AppLogger.Log($"[Boot restore] CPU limits PL1 {limits.Pl1} W, PL2 {limits.Pl2} W, Tau {limits.Tau} s.");
                else
                    AppLogger.Error("[Boot restore] CPU limits: " + result.Status);
            }
            catch (Exception ex) { AppLogger.Error("[Boot restore] CPU limits: " + ex.Message); }
            finally { CpuDriverRuntime.Dispose(); }
        }
    }
}
