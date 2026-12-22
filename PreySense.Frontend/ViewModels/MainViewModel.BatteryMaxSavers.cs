using System;
using System.Linq;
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
                    PauseBackgroundWakersForBatteryMax();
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

    /// <summary>
    /// Programs seen waking the RTX on battery: Office's and NVIDIA's scheduled updaters, Intel Graphics Software, and
    /// WebView2 apps' DirectX 12 info collection. Each is recorded first, so a crash can't leave it paused.
    /// </summary>
    private void PauseBackgroundWakersForBatteryMax()
    {
        var tuning = TuningStore.GetCurrent().Tuning;
        try
        {
            var paused = BackgroundWakers.PauseTasks();
            if (paused.Count > 0)
                TuningStore.Update(cfg =>
                {
                    var list = cfg.Tuning.BatteryMaxPausedTasks ??= new();
                    list.AddRange(paused.Where(p => !list.Contains(p, StringComparer.OrdinalIgnoreCase)));
                });
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] Pausing background tasks: " + ex.Message); }

        if (BackgroundWakers.StopIntelGraphicsSoftware())
        {
            TuningStore.Update(cfg => cfg.Tuning.BatteryMaxStoppedIntelGraphics = true);
            AppLogger.Log("[Battery Max] Intel Graphics Software stopped.");
        }

        string? current = BackgroundWakers.ReadWebView2Arguments();
        string value = BackgroundWakers.WithSkipDx12Info(current);
        if (!tuning.BatteryMaxWebView2FlagSet)
            TuningStore.Update(cfg =>
            {
                cfg.Tuning.BatteryMaxWebView2FlagSet = true;
                cfg.Tuning.BatteryMaxWebView2Original = current;
            });
        if (value != current) BackgroundWakers.WriteWebView2Arguments(value);
        AppLogger.Log("[Battery Max] WebView2 apps started from now on skip DirectX 12 info collection.");

        TurnEnergySaverOnForBatteryMax();
    }

    /// <summary>Windows' own energy saver, on while Battery Max is (plugged into USB-C too).</summary>
    private void TurnEnergySaverOnForBatteryMax()
    {
        try
        {
            int? state = WindowsEnergySaver.ReadState();
            if (state is null)
            {
                AppLogger.Info("[Battery Max] This Windows has no energy saver switch PreySense can set.");
                return;
            }
            // Recorded first, so the next mode turns it off even after a crash.
            if (TuningStore.GetCurrent().Tuning.BatteryMaxEnergySaverOriginal is null)
                TuningStore.Update(cfg => cfg.Tuning.BatteryMaxEnergySaverOriginal = state);
            if (state == WindowsEnergySaver.On) return;
            WindowsEnergySaver.Write(WindowsEnergySaver.On);
            AppLogger.Info($"[Battery Max] Windows energy saver turned on (was {state}); now reads {WindowsEnergySaver.ReadState()}.");
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] Turning on Windows energy saver: " + ex.Message); }
    }

    /// <summary>Any mode other than Battery Max: Windows energy saver off.</summary>
    private void TurnEnergySaverOff()
    {
        try
        {
            if (WindowsEnergySaver.ShouldTurnOff(WindowsEnergySaver.ReadState()))
            {
                WindowsEnergySaver.Write(WindowsEnergySaver.Off);
                AppLogger.Info($"Windows energy saver turned off for this mode; now reads {WindowsEnergySaver.ReadState()}.");
            }
            if (TuningStore.GetCurrent().Tuning.BatteryMaxEnergySaverOriginal is not null)
                TuningStore.Update(cfg => cfg.Tuning.BatteryMaxEnergySaverOriginal = null);
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] Putting back Windows energy saver; trying again next time: " + ex.Message); }
    }

    private void RestoreBackgroundWakers()
    {
        var tuning = TuningStore.GetCurrent().Tuning;
        TurnEnergySaverOff(); // every other mode: off, however it got turned on
        if (tuning.BatteryMaxPausedTasks is { Count: > 0 } paused)
        {
            try
            {
                BackgroundWakers.ResumeTasks(paused);
                TuningStore.Update(cfg => cfg.Tuning.BatteryMaxPausedTasks = null);
            }
            catch (Exception ex) { AppLogger.Error("[Battery Max] Resuming background tasks; trying again next time: " + ex.Message); }
        }
        if (tuning.BatteryMaxStoppedIntelGraphics)
        {
            if (BackgroundWakers.StartIntelGraphicsSoftware())
                TuningStore.Update(cfg => cfg.Tuning.BatteryMaxStoppedIntelGraphics = false);
        }
        if (tuning.BatteryMaxWebView2FlagSet)
        {
            string? original = tuning.BatteryMaxWebView2Original;
            if (BackgroundWakers.ShouldRestoreWebView2(BackgroundWakers.ReadWebView2Arguments(), original))
                BackgroundWakers.WriteWebView2Arguments(original);
            TuningStore.Update(cfg =>
            {
                cfg.Tuning.BatteryMaxWebView2FlagSet = false;
                cfg.Tuning.BatteryMaxWebView2Original = null;
            });
            AppLogger.Log("[Battery Max] WebView2 arguments put back.");
        }
    }

    /// <summary>Gives back what Battery Max turned off. At quit Bluetooth is only asked to start, not waited for.</summary>
    private void RestoreBatteryMaxSavers(bool waitForBluetooth)
    {
        try { RestoreBackgroundWakers(); }
        catch (Exception ex) { AppLogger.Error("[Battery Max] background programs: " + ex.Message); }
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
        bool locked = false;
        try
        {
            System.Threading.Monitor.TryEnter(_batteryMaxSaversGate, ExitLockTimeout, ref locked);
            if (locked) RestoreBatteryMaxSavers(waitForBluetooth: false);
            else AppLogger.Error("[Battery Max] exit cleanup skipped: a change is still running.");
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] savers at exit: " + ex.Message); }
        finally { if (locked) System.Threading.Monitor.Exit(_batteryMaxSaversGate); }
    }
}
