using System;
using PreySense.Frontend.Services;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Battery Max's Windows savers, applied once each time Battery Max is entered and undone when another mode is chosen
/// or PreySense quits: Bluetooth goes off when no Bluetooth device is connected, and transparency effects go off.
/// Only what PreySense itself turned off is turned back on; a change made by hand meanwhile is left alone.
/// </summary>
public partial class MainViewModel
{
    private readonly object _batteryMaxSaversGate = new();
    private bool _batteryMaxSaversApplied;

    internal void ApplyBatteryMaxSaversForMode(byte mode)
    {
        if (_hw is not ProductionHardwareService || !ProfileManager.IsSupportedMode(mode)) return;
        try
        {
            lock (_batteryMaxSaversGate)
            {
                if (_disposed) return;
                if (mode == ProfileManager.BatteryMax)
                {
                    if (_batteryMaxSaversApplied) return; // once per Battery Max: a Bluetooth turned on by hand stays on
                    _batteryMaxSaversApplied = true;
                    TurnTransparencyOffForBatteryMax();
                    TurnBluetoothOffForBatteryMax();
                }
                else
                {
                    _batteryMaxSaversApplied = false;
                    RestoreBatteryMaxSavers(waitForBluetooth: true);
                }
            }
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] savers: " + ex.Message); }
    }

    private void TurnTransparencyOffForBatteryMax()
    {
        if (TuningStore.GetCurrent().Tuning.BatteryMaxTurnedTransparencyOff || TransparencyEffects.Read() != true) return;
        if (!TransparencyEffects.Write(false)) return;
        TuningStore.Update(cfg => cfg.Tuning.BatteryMaxTurnedTransparencyOff = true);
        AppLogger.Log("[Battery Max] Transparency effects off.");
    }

    private void TurnBluetoothOffForBatteryMax()
    {
        if (TuningStore.GetCurrent().Tuning.BatteryMaxTurnedBluetoothOff) return;
        var result = BluetoothRadio.TurnOffIfIdle();
        if (result == BluetoothRadio.Result.TurnedOff)
            TuningStore.Update(cfg => cfg.Tuning.BatteryMaxTurnedBluetoothOff = true);
        AppLogger.Log(result switch
        {
            BluetoothRadio.Result.TurnedOff => "[Battery Max] Bluetooth off (no device connected).",
            BluetoothRadio.Result.InUse => "[Battery Max] Bluetooth left on: a device is connected.",
            BluetoothRadio.Result.AlreadyOff => "[Battery Max] Bluetooth was already off.",
            BluetoothRadio.Result.NoRadio => "[Battery Max] No Bluetooth radio.",
            _ => "[Battery Max] Couldn't switch Bluetooth.",
        });
    }

    /// <summary>Gives back what Battery Max turned off. At quit Bluetooth is only asked to start, not waited for.</summary>
    private void RestoreBatteryMaxSavers(bool waitForBluetooth)
    {
        var tuning = TuningStore.GetCurrent().Tuning;
        if (tuning.BatteryMaxTurnedTransparencyOff)
        {
            if (TransparencyEffects.Read() == false && TransparencyEffects.Write(true))
                AppLogger.Log("[Battery Max] Transparency effects back on.");
            TuningStore.Update(cfg => cfg.Tuning.BatteryMaxTurnedTransparencyOff = false);
        }
        if (tuning.BatteryMaxTurnedBluetoothOff)
        {
            var result = BluetoothRadio.TurnOn(waitForBluetooth);
            if (result is BluetoothRadio.Result.TurnedOn or BluetoothRadio.Result.AlreadyOn)
            {
                TuningStore.Update(cfg => cfg.Tuning.BatteryMaxTurnedBluetoothOff = false);
                AppLogger.Log("[Battery Max] Bluetooth back on.");
            }
            else AppLogger.Error("[Battery Max] Couldn't turn Bluetooth back on; trying again next time.");
        }
    }

    private void RestoreBatteryMaxSaversForExit()
    {
        try
        {
            lock (_batteryMaxSaversGate) RestoreBatteryMaxSavers(waitForBluetooth: false);
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] savers at exit: " + ex.Message); }
    }
}
