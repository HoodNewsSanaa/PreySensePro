using System;
using PreySense.Core.Configuration;
using PreySense.Core.Services;
using PreySense.Helpers;
using PreySense.Mode;

namespace PreySense.Frontend.Services
{
    /// <summary>
    /// Fork: PreySense's step at boot, before anyone signs in, like PredatorSense's own services. It puts the firmware
    /// in the saved power mode for the current power source (AC or battery), so the laptop is already in the right
    /// mode when the desktop appears and PreySense, starting at sign-in, has nothing to switch. It only talks to the
    /// firmware: no window, no NVIDIA driver, no lighting, and it exits at once. Nothing is sent when the firmware is
    /// already in that mode.
    /// </summary>
    internal static class BootRestore
    {
        public const string Argument = "--boot-restore";

        internal static bool IsInvocation(string[] args) =>
            args.Length == 1 && args[0].Equals(Argument, StringComparison.OrdinalIgnoreCase);

        /// <summary>The mode to restore for this power source, or null to leave the firmware alone.</summary>
        internal static byte? ModeFor(PowerSourceKind source, byte acMode, byte batteryMode) => source switch
        {
            PowerSourceKind.Battery => ProfileManager.IsSupportedMode(batteryMode) ? batteryMode : ProfileManager.DefaultBatterySourceMode,
            PowerSourceKind.Ac => ProfileManager.IsSupportedMode(acMode) ? acMode : null,
            _ => null
        };

        public static int Run()
        {
            try
            {
                var session = ConfigurationService.Instance.GetCurrent().Session;
                using var wmi = new WmiController();
                // Fork: with switching off, the last mode comes back at boot, whatever the power source.
                byte? mode = ConfigurationService.Instance.GetCurrent().General.SwitchModeWithPowerSource
                    ? ModeFor(wmi.ReadPowerSource(), session.AcPowerMode, session.BatteryPowerMode)
                    : ProfileManager.IsSupportedMode(session.ActivePowerMode) ? session.ActivePowerMode : null;
                if (mode is null) return 0;
                byte firmware = ProfileManager.FirmwareMode(mode.Value);
                if (wmi.TryGetPowerProfile(out byte current) && current == firmware) return 0;
                if (wmi.SetPowerMode(firmware)) return 0;
                AppLogger.Error($"[Boot restore] Could not set mode 0x{firmware:X2}: failed.");
                return 1;
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Boot restore] error: " + ex.Message);
                return 1;
            }
        }
    }
}
