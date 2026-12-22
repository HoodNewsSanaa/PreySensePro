using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;
using PreySense.Core.Configuration;

namespace PreySense.Mode;

/// <summary>One reversible Windows setting: a DWORD written to a registry value.</summary>
public sealed record ExtraRegistryTweak(string Hive, string Path, string Name, uint Value, string Label);

/// <summary>
/// ZeroHook-style Windows background savers, applied per mode and put back when the mode ends (or after a crash,
/// from the stored backups). Only values PreySense wrote are restored; a value changed by the user in the meantime
/// is left as they set it.
/// </summary>
public static class WindowsExtraSavers
{
    public const string Hkcu = "HKCU";
    public const string Hklm = "HKLM";

    public static IReadOnlyList<ExtraRegistryTweak> BuildTweaks(ModeTuningConfig mode)
    {
        var tweaks = new List<ExtraRegistryTweak>();
        if (!mode.ApplyWindowsExtras) return tweaks;
        if (mode.WindowsExtraEdgeBackgroundOff)
        {
            // Microsoft's recommended Edge policies: no background mode or startup boost.
            tweaks.Add(new(Hkcu, @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, "Edge background mode off"));
            tweaks.Add(new(Hkcu, @"Software\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, "Edge startup boost off"));
        }
        if (mode.WindowsExtraGameDvrOff)
        {
            tweaks.Add(new(Hkcu, @"System\GameConfigStore", "GameDVR_Enabled", 0, "Game DVR off"));
            tweaks.Add(new(Hkcu, @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, "Game capture off"));
        }
        if (mode.WindowsExtraDynamicLightingOff)
            tweaks.Add(new(Hkcu, @"Software\Microsoft\Lighting", "AmbientLightingEnabled", 0, "Dynamic Lighting off"));
        if (mode.WindowsExtraMmcReserveLow)
            tweaks.Add(new(Hklm, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 10, "MMCSS background reserve 10%"));
        return tweaks;
    }

    /// <summary>
    /// Applies the requested tweaks and records what each value was before. Returns how many values were written now
    /// (values already set to the requested value are recorded as not ours and left alone). Under the caller's gate.
    /// </summary>
    public static int Apply(IReadOnlyList<ExtraRegistryTweak> tweaks, IRegistryBackupStore store, List<OwnedRegistryBackup> backups)
    {
        if (tweaks.Count == 0) return 0;
        int written = 0;
        foreach (var tweak in tweaks)
        {
            var existing = backups.FirstOrDefault(b => SameValue(b, tweak));
            var current = store.Read(tweak.Hive, tweak.Path, tweak.Name);
            if (current is not null && current.Kind is not ("DWord" or "String"))
                continue; // a value of another type exists: leave it alone rather than overwrite what we can't restore
            if (existing is not null)
            {
                // Still ours: already at the requested value. Changed by the user since: leave their choice alone.
                if (current is { Kind: "DWord", Dword: uint d } && d == tweak.Value) continue;
                backups.Remove(existing);
                if (current is not null) continue; // the user changed it: don't overwrite
            }
            if (current is { Kind: "DWord", Dword: uint already } && already == tweak.Value)
                continue; // already the requested value: nothing of ours to restore
            if (!store.WriteDWord(tweak.Hive, tweak.Path, tweak.Name, tweak.Value)) continue;
            backups.Add(new OwnedRegistryBackup
            {
                Hive = tweak.Hive,
                Path = tweak.Path,
                Name = tweak.Name,
                ExistedBefore = current is not null,
                OriginalKind = current?.Kind,
                OriginalDword = current?.Dword,
                OriginalString = current?.String,
                AppliedKind = "DWord",
                AppliedDword = tweak.Value,
            });
            written++;
        }
        return written;
    }

    /// <summary>
    /// Puts back every value in <paramref name="backups"/> that still holds what PreySense wrote (or removes it when
    /// it didn't exist before) and removes it from the list. A value that could not be put back stays in the list, so its
    /// original isn't lost. Returns how many were put back.
    /// </summary>
    public static int Restore(IRegistryBackupStore store, List<OwnedRegistryBackup> backups)
    {
        int restored = 0;
        foreach (var backup in backups.ToList())
        {
            var current = store.Read(backup.Hive, backup.Path, backup.Name);
            bool isOurs = backup.AppliedKind == "DWord"
                ? current is { Kind: "DWord", Dword: uint d } && backup.AppliedDword is uint applied && d == applied
                : current is { Kind: "String", String: string s } && backup.AppliedString is string appliedString && s == appliedString;
            if (isOurs)
            {
                bool putBack = false;
                if (!backup.ExistedBefore)
                {
                    store.DeleteValue(backup.Hive, backup.Path, backup.Name);
                    putBack = store.Read(backup.Hive, backup.Path, backup.Name) is null;
                }
                else if (backup.OriginalKind == "DWord" && backup.OriginalDword is uint original)
                    putBack = store.WriteDWord(backup.Hive, backup.Path, backup.Name, original);
                else if (backup.OriginalKind == "String" && backup.OriginalString is string text)
                    putBack = store.WriteString(backup.Hive, backup.Path, backup.Name, text);
                if (!putBack) continue;
                restored++;
            }
            backups.Remove(backup);
        }
        return restored;
    }

    /// <summary>True when the applied extras of two modes would write the same values.</summary>
    public static bool SameTweaks(IReadOnlyList<ExtraRegistryTweak> left, IReadOnlyList<ExtraRegistryTweak> right) =>
        left.Count == right.Count && left.All(l => right.Any(r =>
            string.Equals(l.Hive, r.Hive, StringComparison.OrdinalIgnoreCase)
            && string.Equals(l.Path, r.Path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(l.Name, r.Name, StringComparison.OrdinalIgnoreCase)
            && l.Value == r.Value));

    private static bool SameValue(OwnedRegistryBackup backup, ExtraRegistryTweak tweak) =>
        string.Equals(backup.Hive, tweak.Hive, StringComparison.OrdinalIgnoreCase)
        && string.Equals(backup.Path, tweak.Path, StringComparison.OrdinalIgnoreCase)
        && string.Equals(backup.Name, tweak.Name, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The value as stored in the registry; Kind is "DWord", "String" or "Other" (not touched by PreySense).</summary>
public sealed record RegistryBackupValue(string Kind, uint? Dword, string? String);

/// <summary>Registry access used by <see cref="WindowsExtraSavers"/> (a seam for tests).</summary>
public interface IRegistryBackupStore
{
    RegistryBackupValue? Read(string hive, string path, string name);
    bool WriteDWord(string hive, string path, string name, uint value);
    bool WriteString(string hive, string path, string name, string value);
    void DeleteValue(string hive, string path, string name);
}

/// <summary>The real per-user / machine registry store for the Windows extras.</summary>
public sealed class WindowsRegistryBackupStore : IRegistryBackupStore
{
    public RegistryBackupValue? Read(string hive, string path, string name)
    {
        try
        {
            using var key = Open(hive)?.OpenSubKey(path);
            if (key is null) return null;
            object? value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null) return null;
            RegistryValueKind kind;
            try { kind = key.GetValueKind(name); }
            catch { return new RegistryBackupValue("Other", null, null); }
            return kind switch
            {
                RegistryValueKind.DWord when value is int dword => new RegistryBackupValue("DWord", unchecked((uint)dword), null),
                RegistryValueKind.String when value is string text => new RegistryBackupValue("String", null, text),
                _ => new RegistryBackupValue("Other", null, null),
            };
        }
        catch { return null; }
    }

    public bool WriteDWord(string hive, string path, string name, uint value)
    {
        try
        {
            using var key = Open(hive)?.CreateSubKey(path, writable: true);
            if (key is null) return false;
            key.SetValue(name, unchecked((int)value), RegistryValueKind.DWord);
            return true;
        }
        catch { return false; }
    }

    public bool WriteString(string hive, string path, string name, string value)
    {
        try
        {
            using var key = Open(hive)?.CreateSubKey(path, writable: true);
            if (key is null) return false;
            key.SetValue(name, value, RegistryValueKind.String);
            return true;
        }
        catch { return false; }
    }

    public void DeleteValue(string hive, string path, string name)
    {
        try
        {
            using var key = Open(hive)?.OpenSubKey(path, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
        }
        catch { }
    }

    private static RegistryKey? Open(string hive) =>
        hive.Equals(WindowsExtraSavers.Hkcu, StringComparison.OrdinalIgnoreCase)
            ? Registry.CurrentUser
            : hive.Equals(WindowsExtraSavers.Hklm, StringComparison.OrdinalIgnoreCase)
                ? Registry.LocalMachine
                : null;
}
