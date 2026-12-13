using System;
using PreySense.Battery;
using PreySense.Frontend.Services;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Reads the firmware's real charge mode after PreySense sends the charge limit (start and wake) and at exit, logs it
/// to the log file, and sends the 80% limit again when the firmware has dropped it.
/// </summary>
public partial class MainViewModel
{
    internal void CheckChargeLimitInFirmware(string moment)
    {
        if (_hw is not ProductionHardwareService) return;
        try
        {
            bool wanted = IsBatteryLimitEnabled;
            var firmware = _hw.ReadBatteryHealthControlStatus().State;
            var action = ChargeLimitCheck.Decide(wanted, firmware);
            if (action != ChargeLimitCheck.Action.Resend)
            {
                AppLogger.Info($"[Charge limit] {moment}: firmware reports {firmware} (PreySense setting: {(wanted ? "80%" : "100%")}).");
                return;
            }

            bool sent = _hw.SetBatteryChargeLimit(1);
            var after = _hw.ReadBatteryHealthControlStatus().State;
            AppLogger.Warn($"[Charge limit] {moment}: firmware had dropped the 80% limit (reported Full); sent it again " +
                           $"({(sent ? "accepted" : "refused")}), now reports {after}.");
        }
        catch (Exception ex) { AppLogger.Error($"[Charge limit] {moment}: reading the firmware's charge mode: {ex.Message}"); }
    }
}
