using System;
using PreySense.Core.Configuration;
using PreySense;
using PreySense.Helpers;

namespace PreySense.Battery
{
    public static class BatteryControl
    {
        private const int BatteryLimitDisabled = 0;
        private const int BatteryLimitEnabled = 1;

        public static int GetBatteryLimit()
        {
            try
            {
                return ConfigurationService.Instance.GetCurrent().Battery.ChargeLimitEnabled
                    ? BatteryLimitEnabled
                    : BatteryLimitDisabled;
            }
            catch
            {
                return BatteryLimitDisabled;
            }
        }

        public static void SaveBatteryLimit(int mode)
        {
            try
            {
                bool enabled = NormalizeMode(mode) == BatteryLimitEnabled;
                ConfigurationService.Instance.Update(cfg => cfg.Battery.ChargeLimitEnabled = enabled);
            }
            catch
            {
                // Intentionally ignore write failures.
            }
        }

        public static bool ApplyBatteryLimit(WmiController wmi, int mode)
        {
            int normalizedMode = NormalizeMode(mode);
            if (wmi is null) return false;
            return BatteryCalibrationService.ExecuteSerialized(() =>
            {
                try
                {
                    // Never change the charge mode in the middle of a firmware calibration cycle.
                    bool calibrationActive = ConfigurationService.Instance.GetCurrent().Battery.CalibrationInProgress
                        || wmi.ReadBatteryHealthControlStatus().State == BatteryHealthControlState.Calibration;
                    if (calibrationActive)
                    {
                        AppLogger.Log($"BatteryControl: not applying charge limit mode {normalizedMode} while battery calibration is active.");
                        return false;
                    }
                    bool applied = wmi.SetBatteryMode(normalizedMode);
                    AppLogger.Log($"BatteryControl: {(applied ? "applied" : "failed to apply")} battery charge limit mode {normalizedMode} ({GetLimitLabel(normalizedMode)}).");
                    return applied;
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"BatteryControl: failed to apply battery charge limit mode {normalizedMode}: {ex.Message}");
                    return false;
                }
            });
        }

        public static bool SetBatteryLimit(WmiController wmi, int mode)
        {
            int normalizedMode = NormalizeMode(mode);
            if (!ApplyBatteryLimit(wmi, normalizedMode))
                return false;
            SaveBatteryLimit(normalizedMode);
            return true;
        }

        private static int NormalizeMode(int mode) => mode == BatteryLimitEnabled ? BatteryLimitEnabled : BatteryLimitDisabled;

        private static string GetLimitLabel(int mode) => mode == BatteryLimitEnabled ? "80%" : "100%";
    }
}
