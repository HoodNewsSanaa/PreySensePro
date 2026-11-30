using System;
using System.Collections.Generic;
using System.Linq;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Fork: the RTX never reaches D3cold on this laptop, so it can't be switched off, only kept from being called.
/// Apps set to "High performance" in Windows' graphics settings call it every time they start, and Windows' per-app
/// choice beats NVIDIA's global Integrated setting. So while the RTX guard or an Intel-preferred mode is active,
/// those apps are switched to Power saving up front, and the user's choices are put back when that mode ends,
/// when PreySense quits, or at the next start after a crash.
/// </summary>
public partial class MainViewModel
{
    private bool? _highPerformanceOverridden;

    /// <summary>Test seams for Windows' graphics preferences.</summary>
    internal Func<Dictionary<string, string>>? HighPerformanceAppsReader { get; set; }
    internal Func<string, string, bool>? PowerSavingOverrider { get; set; }
    internal Action<string, string>? OverrideRestorer { get; set; }

    internal bool? IsHighPerformanceOverridden => _highPerformanceOverridden;

    /// <summary>Switches "High performance" apps to Power saving, or puts them back. Runs under the guard gate.</summary>
    internal void SyncHighPerformanceOverrides(bool apply)
    {
        if (_highPerformanceOverridden == apply) return;
        if (RtxGuardServiceStopper is not null && HighPerformanceAppsReader is null) return; // tests: never the real registry
        _highPerformanceOverridden = apply;
        if (apply) OverrideHighPerformanceApps();
        else RestoreHighPerformanceApps();
    }

    private void OverrideHighPerformanceApps()
    {
        var apps = (HighPerformanceAppsReader ?? RtxGuard.HighPerformanceApps)();
        var overrider = PowerSavingOverrider ?? RtxGuard.OverrideToPowerSaving;
        var done = apps.Where(app => overrider(app.Key, app.Value)).ToList();
        if (done.Count == 0) return;
        RecordOverrides(done);
        AppLogger.Log($"[RTX guard] Switched {done.Count} High performance app(s) to Power saving: "
            + string.Join(", ", done.Select(app => ShortAppName(app.Key))));
    }

    /// <summary>
    /// The guard caught an app on the RTX that already has a graphics choice of its own. If that choice is
    /// High performance, switch it now as well (the user may have set it after the mode started).
    /// </summary>
    private bool TryOverrideCaughtApp(string path)
    {
        if (_highPerformanceOverridden != true) return false;
        var apps = (HighPerformanceAppsReader ?? RtxGuard.HighPerformanceApps)();
        if (!apps.TryGetValue(path, out string? original)) return false;
        if (!(PowerSavingOverrider ?? RtxGuard.OverrideToPowerSaving)(path, original)) return false;
        RecordOverrides(new[] { new KeyValuePair<string, string>(path, original) });
        AppLogger.Log($"[RTX guard] {ShortAppName(path)} was set to High performance; switched to Power saving.");
        return true;
    }

    private void RecordOverrides(IEnumerable<KeyValuePair<string, string>> overridden) =>
        TuningStore.Update(cfg =>
        {
            var map = cfg.Tuning.RtxGuardOverriddenApps ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (var app in overridden)
                map.TryAdd(app.Key, app.Value); // keep the first original if it was recorded before a crash
        });

    private void RestoreHighPerformanceApps()
    {
        if (RtxGuardServiceStopper is not null && OverrideRestorer is null) return; // tests: never the real registry
        var map = TuningStore.GetCurrent().Tuning.RtxGuardOverriddenApps;
        if (map is not { Count: > 0 }) return;
        var restore = OverrideRestorer ?? RtxGuard.RestoreOverride;
        foreach (var app in map.ToList())
            restore(app.Key, app.Value);
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardOverriddenApps = new(StringComparer.OrdinalIgnoreCase));
        AppLogger.Log($"[RTX guard] Put back High performance for {map.Count} app(s).");
    }

    // ---- NVIDIA's Vulkan driver, hidden from apps started while guarded ----

    private bool? _vulkanHidden;

    /// <summary>Test seams for the user's VK_LOADER_DRIVERS_DISABLE variable.</summary>
    internal Func<string?>? VulkanVariableReader { get; set; }
    internal Action<string?>? VulkanVariableWriter { get; set; }

    internal bool? IsVulkanHidden => _vulkanHidden;

    /// <summary>Hides NVIDIA's Vulkan driver from newly started apps, or puts the user's variable back. Runs under the guard gate.</summary>
    internal void SyncVulkanHide(bool hide)
    {
        if (_vulkanHidden == hide) return;
        if (RtxGuardServiceStopper is not null && VulkanVariableReader is null) return; // tests: never the real variable
        _vulkanHidden = hide;
        var read = VulkanVariableReader ?? VulkanDriverFilter.ReadUserValue;
        var write = VulkanVariableWriter ?? VulkanDriverFilter.WriteUserValue;
        try
        {
            var tuning = TuningStore.GetCurrent().Tuning;
            string? current = read();
            if (hide)
            {
                // After a crash the record still holds the user's original value: keep that one.
                string? original = tuning.RtxGuardVulkanHidden ? tuning.RtxGuardVulkanOriginal : current;
                string value = VulkanDriverFilter.WithNvidiaHidden(current);
                if (value != current) write(value);
                if (!tuning.RtxGuardVulkanHidden)
                    TuningStore.Update(cfg =>
                    {
                        cfg.Tuning.RtxGuardVulkanHidden = true;
                        cfg.Tuning.RtxGuardVulkanOriginal = original;
                    });
                AppLogger.Log("[RTX guard] NVIDIA's Vulkan driver hidden from apps started from now on.");
            }
            else
            {
                if (!tuning.RtxGuardVulkanHidden) return;
                string? original = tuning.RtxGuardVulkanOriginal;
                // Only undo what PreySense wrote; a value the user changed since is left as they set it.
                if (current == VulkanDriverFilter.WithNvidiaHidden(original) && current != original) write(original);
                TuningStore.Update(cfg =>
                {
                    cfg.Tuning.RtxGuardVulkanHidden = false;
                    cfg.Tuning.RtxGuardVulkanOriginal = null;
                });
                AppLogger.Log("[RTX guard] NVIDIA's Vulkan driver visible again to apps started from now on.");
            }
        }
        catch (Exception ex) { AppLogger.Error("[RTX guard] Vulkan driver filter: " + ex.Message); }
    }

    /// <summary>"brave" for a program path, the app ID for a Store app.</summary>
    /// <summary>A program's name, or a Store app's ("Microsoft.YourPhone_8wekyb3d8bbwe!App" → "YourPhone").</summary>
    internal static string ShortAppName(string entry)
    {
        if (entry.Contains('\\')) return System.IO.Path.GetFileNameWithoutExtension(entry);
        // Fork: Windows' Settings app has an internal package name.
        if (entry.StartsWith("windows.immersivecontrolpanel_", StringComparison.OrdinalIgnoreCase)) return "Settings";
        string package = entry.Split('!')[0];
        int underscore = package.IndexOf('_');
        if (underscore > 0) package = package[..underscore];
        return package[(package.LastIndexOf('.') + 1)..];
    }
}
