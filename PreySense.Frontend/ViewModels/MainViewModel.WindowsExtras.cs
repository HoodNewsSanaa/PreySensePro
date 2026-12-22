using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PreySense.Core.Configuration;
using PreySense.Frontend.Services;
using PreySense.Mode;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Per-mode ZeroHook-style Windows extras (Edge background mode/startup boost, Game DVR capture, Dynamic Lighting,
/// MMCSS background reserve). Each changed value is recorded with its original and put back when another mode is
/// selected or PreySense quits; values changed by the user meanwhile are left alone.
/// </summary>
public partial class MainViewModel
{
    private readonly object _windowsExtrasGate = new();
    private IRegistryBackupStore? _windowsExtraStore;

    /// <summary>Registry seam for tests; production uses the real per-user / machine registry.</summary>
    internal IRegistryBackupStore WindowsExtraStore
    {
        get => _windowsExtraStore ??= new WindowsRegistryBackupStore();
        set => _windowsExtraStore = value;
    }

    private bool WindowsExtrasEnabledHere => _hw is ProductionHardwareService && TuningConfigurationReader is null;

    internal void ApplyWindowsExtrasForMode(byte mode)
    {
        if (!WindowsExtrasEnabledHere || !ProfileManager.IsSupportedMode(mode)) return;
        try
        {
            lock (_windowsExtrasGate)
            {
                if (_disposed) return;
                var store = TuningStore;
                var tuning = store.GetCurrent().Tuning;
                var desired = WindowsExtraSavers.BuildTweaks(ProfileForMode(tuning, mode));
                var backups = tuning.WindowsExtraRegistryBackups?.Select(b => b.Clone()).ToList() ?? new List<OwnedRegistryBackup>();
                string before = Fingerprint(backups);
                var registry = WindowsExtraStore;

                // Values the new mode doesn't want (or wants set differently) go back first. Restore removes what it put
                // back from the list it is given, so keep the matching backup objects aside to remove them from the stored list.
                var toRestore = backups.Where(b => !desired.Any(t => SameTarget(b, t) && b.AppliedDword == t.Value)).ToList();
                int restored = 0;
                if (toRestore.Count > 0)
                {
                    var pending = toRestore.ToList();
                    restored = WindowsExtraSavers.Restore(registry, pending);
                    // One that couldn't be put back stays recorded and is tried again at the next mode change or start.
                    backups.RemoveAll(b => toRestore.Any(r => ReferenceEquals(r, b)) && !pending.Any(r => ReferenceEquals(r, b)));
                    if (pending.Count > 0)
                        AppLogger.Error($"[Windows extras] {pending.Count} setting(s) could not be put back; trying again later.");
                }
                int applied = WindowsExtraSavers.Apply(desired, registry, backups);
                if (Fingerprint(backups) != before)
                {
                    var saved = backups.Count == 0 ? null : backups;
                    store.Update(cfg => cfg.Tuning.WindowsExtraRegistryBackups = saved?.Select(b => b.Clone()).ToList());
                }
                if (applied > 0 || restored > 0)
                    AppLogger.Log($"[Windows extras] {GetModeTitle(mode)}: {applied} setting(s) applied, {restored} restored.");
            }
        }
        catch (Exception ex) { AppLogger.Error("[Windows extras] " + ex.Message); }
    }

    internal void RestoreWindowsExtrasForExit()
    {
        if (!WindowsExtrasEnabledHere) return;
        bool locked = false;
        try
        {
            System.Threading.Monitor.TryEnter(_windowsExtrasGate, ExitLockTimeout, ref locked);
            if (!locked)
            {
                AppLogger.Error("[Windows extras] exit cleanup skipped: an apply is still running.");
                return;
            }
            var store = TuningStore;
            var backups = store.GetCurrent().Tuning.WindowsExtraRegistryBackups?.Select(b => b.Clone()).ToList();
            if (backups is not { Count: > 0 }) return;
            int restored = WindowsExtraSavers.Restore(WindowsExtraStore, backups);
            store.Update(cfg => cfg.Tuning.WindowsExtraRegistryBackups = backups.Count > 0 ? backups : null);
            if (backups.Count > 0)
                AppLogger.Error($"[Windows extras] exit: {backups.Count} setting(s) could not be put back; trying again at the next start.");
            if (restored > 0) AppLogger.Log($"[Windows extras] exit: {restored} setting(s) put back.");
        }
        catch (Exception ex) { AppLogger.Error("[Windows extras] exit: " + ex.Message); }
        finally { if (locked) System.Threading.Monitor.Exit(_windowsExtrasGate); }
    }

    /// <summary>Mode settings window: saves the extras for a mode now, and applies them if it is active.</summary>
    internal void SaveWindowsExtrasForModeIndex(int modeIndex, Action<ModeTuningConfig> update)
    {
        byte mode = ModeIndexToByte(modeIndex);
        var store = TuningStore;
        store.Update(cfg => update(ProfileForMode(cfg.Tuning, mode)));
        if (mode == ActivePowerMode)
            _ = Task.Run(() =>
            {
                ApplyWindowsExtrasForMode(mode);
                ApplyBatteryMaxExtrasForMode(mode);
            });
    }

    private static bool SameTarget(OwnedRegistryBackup backup, ExtraRegistryTweak tweak) =>
        string.Equals(backup.Hive, tweak.Hive, StringComparison.OrdinalIgnoreCase)
        && string.Equals(backup.Path, tweak.Path, StringComparison.OrdinalIgnoreCase)
        && string.Equals(backup.Name, tweak.Name, StringComparison.OrdinalIgnoreCase);

    private static string Fingerprint(IReadOnlyList<OwnedRegistryBackup> backups) =>
        string.Join("|", backups.Select(b => $"{b.Hive}\\{b.Path}\\{b.Name}:{b.ExistedBefore}:{b.OriginalKind}:{b.OriginalDword}:{b.OriginalString}:{b.AppliedKind}:{b.AppliedDword}:{b.AppliedString}"));
}
