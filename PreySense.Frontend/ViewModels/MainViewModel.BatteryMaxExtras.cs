using System;
using System.Threading.Tasks;
using PreySense.Core.Configuration;
using PreySense.Mode;
using PreySense.Rgb;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Battery Max's keyboard light and hibernate savers, each with its own switch. What they change in Windows is
/// recorded first and put back in any other mode, at quit or after a crash; a change made by hand meanwhile is kept.
/// </summary>
public partial class MainViewModel
{
    private readonly object _batteryMaxExtrasGate = new();
    private bool _keyboardLightSaverOn;
    private volatile bool _keyboardLightHeldOff;

    internal static (bool KeyboardLightOff, bool Hibernate) WantedBatteryMaxExtras(byte mode, ModeTuningConfig profile)
    {
        bool on = mode == ProfileManager.BatteryMax && profile.ApplyWindowsExtras;
        return (on && profile.WindowsExtraKeyboardLightOff, on && profile.WindowsExtraHibernate);
    }

    internal void ApplyBatteryMaxExtrasForMode(byte mode)
    {
        if (!WindowsExtrasEnabledHere || !ProfileManager.IsSupportedMode(mode)) return;
        lock (_batteryMaxExtrasGate)
        {
            if (_disposed) return;
            var wanted = WantedBatteryMaxExtras(mode, ProfileForMode(TuningStore.GetCurrent().Tuning, mode));
            ApplyPlanSaver(wanted.Hibernate, "hibernate after", WindowsPlanSetting.HibernateAfter,
                now => (now.Ac, WindowsPlanSetting.HibernateSeconds(now.Dc)), // on battery only
                t => t.BatteryMaxHibernateOriginal, (t, saved) => t.BatteryMaxHibernateOriginal = saved);
            ApplyKeyboardLightSaver(wanted.KeyboardLightOff);
        }
    }

    private void ApplyPlanSaver(bool on, string name, WindowsPlanSetting setting, Func<(uint Ac, uint Dc), (uint Ac, uint Dc)> target,
        Func<TuningConfig, PlanSettingBackup?> read, Action<TuningConfig, PlanSettingBackup?> write)
    {
        try
        {
            var saved = read(TuningStore.GetCurrent().Tuning);
            if (on == saved is not null) return;
            if (on)
            {
                if (WindowsPlanSetting.ActiveScheme() is not { } scheme || setting.Read(scheme) is not { } now) return;
                var wanted = target(now);
                if (wanted == now) return;
                TuningStore.Update(cfg => write(cfg.Tuning, new PlanSettingBackup(scheme, now.Ac, now.Dc, wanted.Ac, wanted.Dc)));
                if (setting.Write(scheme, wanted.Ac, wanted.Dc))
                    AppLogger.Log($"[Battery Max] {name}: {wanted.Ac} plugged in, {wanted.Dc} on battery (was {now.Ac}, {now.Dc}).");
                else
                    AppLogger.Error($"[Battery Max] Windows refused the setting \"{name}\".");
                return;
            }
            // A plan that was deleted meanwhile has nothing left to put back.
            if (setting.Read(saved!.Scheme) is { } current
                && !setting.Write(saved.Scheme, WindowsPlanSetting.ValueToRestore(current.Ac, saved.AppliedAc, saved.Ac),
                    WindowsPlanSetting.ValueToRestore(current.Dc, saved.AppliedDc, saved.Dc)))
            {
                AppLogger.Error($"[Battery Max] Couldn't put back \"{name}\"; trying again next time.");
                return;
            }
            TuningStore.Update(cfg => write(cfg.Tuning, null));
            AppLogger.Log($"[Battery Max] {name} put back.");
        }
        catch (Exception ex) { AppLogger.Error($"[Battery Max] {name}: {ex.Message}"); }
    }

    private void ApplyKeyboardLightSaver(bool on)
    {
        if (on == _keyboardLightSaverOn) return;
        _keyboardLightSaverOn = on;
        if (on == _keyboardLightHeldOff) return; // already switched back on by hand
        _keyboardLightHeldOff = on;
        AppLogger.Log(on ? "[Battery Max] Keyboard light off." : "[Battery Max] Keyboard light back.");
        // Before the startup lighting has run, that applies it.
        if (_startupLightingRan != 0) _ = ReapplyKeyboardLightAsync();
    }

    /// <summary>Raising the brightness by hand turns the light back on until the next time Battery Max starts.</summary>
    internal bool ReleaseKeyboardLight()
    {
        if (!_keyboardLightHeldOff) return false;
        _keyboardLightHeldOff = false;
        AppLogger.Log("[Battery Max] Keyboard light turned back on by hand.");
        _ = ReapplyKeyboardLightAsync();
        return true;
    }

    private async Task ReapplyKeyboardLightAsync()
    {
        try { await ApplySavedLightingAsync(); }
        catch (Exception ex) { AppLogger.Error("[Battery Max] Keyboard light: " + ex.Message); }
    }

    /// <summary>What to send a lighting device now: its saved look, but dark while the keyboard light is held off.</summary>
    internal DeviceLightingConfig ResolveDeviceLighting(LightingDeviceInfo device, DeviceLightingConfig settings, LightingConfig lighting)
    {
        var resolved = ModeKeyLighting.ResolveForApply(settings, ActivePowerMode, lighting.PowerModeColors, lighting.ModeBrightness);
        if (!_keyboardLightHeldOff || !(device.IsModeKey || device.Kind.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)))
            return resolved;
        var dark = resolved.Clone(); // never the saved settings themselves
        dark.Brightness = 0;
        return dark;
    }

    private void RestoreBatteryMaxExtrasForExit()
    {
        bool locked = false;
        try
        {
            System.Threading.Monitor.TryEnter(_batteryMaxExtrasGate, ExitLockTimeout, ref locked);
            if (!locked)
            {
                AppLogger.Error("[Battery Max] hibernate cleanup skipped: a change is still running.");
                return;
            }
            ApplyPlanSaver(false, "hibernate after", WindowsPlanSetting.HibernateAfter, now => now,
                t => t.BatteryMaxHibernateOriginal, (t, saved) => t.BatteryMaxHibernateOriginal = saved);
        }
        catch (Exception ex) { AppLogger.Error("[Battery Max] hibernate at exit: " + ex.Message); }
        finally { if (locked) System.Threading.Monitor.Exit(_batteryMaxExtrasGate); }
    }
}
