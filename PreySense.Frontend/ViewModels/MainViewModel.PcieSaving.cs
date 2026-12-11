using System;
using PreySense.Core.Configuration;
using PreySense.Frontend.Services;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Battery Max turns PCIe link power saving to Maximum (as the fork did), so the SSD and Wi-Fi links can sleep and the
/// processor can reach its deepest idle states. The plan's own values are saved first and written back in any other
/// mode, while the screen is on the RTX (its link sleeping between frames stutters scrolling), and at quit.
/// </summary>
public partial class MainViewModel
{
    private readonly object _pcieSavingGate = new();

    /// <summary>Whether Battery Max's PCIe link power saving should be on.</summary>
    internal static bool WantsPcieSaving(byte mode, bool screenOnRtx) =>
        mode == ProfileManager.BatteryMax && !screenOnRtx;

    internal void ApplyPcieSavingForMode(byte mode)
    {
        if (_hw is not ProductionHardwareService || !ProfileManager.IsSupportedMode(mode)) return;
        try
        {
            lock (_pcieSavingGate)
            {
                if (_disposed) return;
                var saved = TuningStore.GetCurrent().Tuning.BatteryMaxPcieOriginal;
                if (WantsPcieSaving(mode, ScreenOnRtx()))
                {
                    if (PcieLinkPowerSaving.Read() is not { } now) return;
                    if (now == (PcieLinkPowerSaving.Maximum, PcieLinkPowerSaving.Maximum)) return;
                    if (saved is null)
                        TuningStore.Update(cfg => cfg.Tuning.BatteryMaxPcieOriginal = new PcieSavingConfig(now.Ac, now.Dc));
                    if (PcieLinkPowerSaving.Write(PcieLinkPowerSaving.Maximum, PcieLinkPowerSaving.Maximum))
                        AppLogger.Log($"[PCIe] Battery Max: link power saving Maximum (was {now.Ac} plugged in, {now.Dc} on battery).");
                    else
                        AppLogger.Error("[PCIe] Windows refused the PCIe link power setting.");
                }
                else if (saved is not null)
                    RestorePcieSavingLocked(saved);
            }
        }
        catch (Exception ex) { AppLogger.Error("[PCIe] " + ex.Message); }
    }

    /// <summary>At quit: the plan's own PCIe values come back; Battery Max sets Maximum again at the next start.</summary>
    private void RestorePcieSavingForExit()
    {
        try
        {
            lock (_pcieSavingGate)
                if (TuningStore.GetCurrent().Tuning.BatteryMaxPcieOriginal is { } saved)
                    RestorePcieSavingLocked(saved);
        }
        catch (Exception ex) { AppLogger.Error("[PCIe] exit: " + ex.Message); }
    }

    private void RestorePcieSavingLocked(PcieSavingConfig saved)
    {
        if (!PcieLinkPowerSaving.Write(saved.Ac, saved.Dc))
        {
            AppLogger.Error("[PCIe] Couldn't put the plan's PCIe link power saving back; trying again later.");
            return;
        }
        TuningStore.Update(cfg => cfg.Tuning.BatteryMaxPcieOriginal = null);
        AppLogger.Log($"[PCIe] Link power saving back to the plan's {saved.Ac} plugged in, {saved.Dc} on battery.");
    }
}
