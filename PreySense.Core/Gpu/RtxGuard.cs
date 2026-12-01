using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.ServiceProcess;
using Microsoft.Win32;

namespace PreySense.Gpu;

/// <summary>
/// Fork: building blocks for the per-mode "RTX guard", which keeps things from waking the RTX while it
/// is meant to sleep. Nothing here talks to NVIDIA's driver: services are stopped through Windows, the apps on the
/// RTX are read from Windows' own GPU counters, and apps are moved with Windows' per-app graphics preference.
/// </summary>
public static class RtxGuard
{
    /// <summary>
    /// Fork: the app ID ("Microsoft.YourPhone_8wekyb3d8bbwe!App") of a Microsoft Store app's process, or null for a
    /// regular program. Windows keeps a Store app's graphics choice under this ID, which stays the same across the
    /// app's updates; its program folder under WindowsApps changes with every version.
    /// </summary>
    public static string? PackagedAppId(System.Diagnostics.Process process)
    {
        try
        {
            int length = 0;
            if (GetApplicationUserModelId(process.Handle, ref length, null) != ErrorInsufficientBuffer || length <= 0) return null;
            var id = new System.Text.StringBuilder(length);
            return GetApplicationUserModelId(process.Handle, ref length, id) == 0 && id.Length > 0 ? id.ToString() : null;
        }
        catch { return null; }
    }

    /// <summary>True for a Store app ID such as "Microsoft.YourPhone_8wekyb3d8bbwe!App" (not a program path).</summary>
    public static bool IsPackagedAppId(string? entry) =>
        !string.IsNullOrWhiteSpace(entry) && !entry.Contains('\\') && entry.IndexOf('_') > 0 && entry.IndexOf('!') > entry.IndexOf('_');

    private const int ErrorInsufficientBuffer = 122;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref int length, System.Text.StringBuilder? id);
    /// <summary>
    /// NVIDIA background services that poll the GPU (NVIDIA app container, FrameView). The Display Container is
    /// deliberately not stopped: NVIDIA's display switching (Hybrid / Auto / Advanced Optimus) needs it, and
    /// stopping it broke GPU mode switches and, together with a switch, froze the system.
    /// </summary>
    public static readonly string[] PollingServices =
    {
        "NvContainerLocalSystem",
        "FvSvc"
    };

    /// <summary>Stops the given services; returns the ones that were running (so they can be started again).</summary>
    public static List<string> StopServices(IEnumerable<string> names)
    {
        // Ask all of them to stop first, then wait (some, like the NVIDIA app container, take a while).
        var stopping = new List<string>();
        foreach (string name in names)
        {
            try
            {
                using var sc = new ServiceController(name);
                if (sc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending) continue;
                sc.Stop();
                stopping.Add(name);
            }
            catch (InvalidOperationException) { /* not installed, or can't be stopped */ }
            catch (Exception ex) { AppLogger.Error($"[RTX guard] Could not stop {name}: {ex.Message}"); }
        }
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        foreach (string name in stopping)
        {
            try
            {
                using var sc = new ServiceController(name);
                var left = deadline - DateTime.UtcNow;
                if (left > TimeSpan.Zero) sc.WaitForStatus(ServiceControllerStatus.Stopped, left);
                AppLogger.Log($"[RTX guard] Stopped {name}.");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                AppLogger.Log($"[RTX guard] {name} is still stopping.");
            }
            catch (Exception ex) { AppLogger.Error($"[RTX guard] {name}: {ex.Message}"); }
        }
        return stopping; // a slow stop still counts, so the service is started again later
    }

    /// <summary>True when any of the given services is running again (for example restarted by its recovery settings).</summary>
    public static bool AnyRunning(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            try
            {
                using var sc = new ServiceController(name);
                if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>
    /// True when Windows started the RTX well after boot, i.e. it was restarted (Move apps off the RTX, Device Manager)
    /// or dropped off the bus and came back. NVIDIA's display switching API then fails until Windows restarts.
    /// Reads Windows' device record only; never wakes the RTX.
    /// </summary>
    public static bool RtxRestartedSinceBoot()
    {
        try
        {
            DateTime boot = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_PnPEntity WHERE PNPClass = 'Display' AND DeviceID LIKE 'PCI\\\\VEN_10DE%'");
            foreach (ManagementObject device in searcher.Get())
            {
                using (device)
                {
                    var args = device.GetMethodParameters("GetDeviceProperties");
                    args["devicePropertyKeys"] = new[] { "DEVPKEY_Device_LastArrivalDate" };
                    using var result = device.InvokeMethod("GetDeviceProperties", args, null);
                    if (result?["deviceProperties"] is not ManagementBaseObject[] properties) continue;
                    foreach (var property in properties)
                    {
                        DateTime? arrival = property["Data"] switch
                        {
                            DateTime value => value,
                            string text when text.Length >= 14 => ManagementDateTimeConverter.ToDateTime(text),
                            _ => null
                        };
                        if (arrival > boot + TimeSpan.FromMinutes(3)) return true;
                    }
                }
            }
        }
        catch (Exception ex) { AppLogger.Error("[RTX guard] Could not read the RTX's start time: " + ex.Message); }
        return false;
    }

    /// <summary>The service NVIDIA's display switching (Hybrid / Auto / Advanced Optimus) goes through.</summary>
    public const string DisplayContainerService = "NVDisplay.ContainerLocalSystem";

    /// <summary>Starts a service and waits until it runs. Returns true when it was stopped and is now running.</summary>
    public static bool StartAndWait(string name, TimeSpan timeout)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status is ServiceControllerStatus.Running) return false;
            if (sc.Status is ServiceControllerStatus.StopPending)
                sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
            AppLogger.Log($"[RTX guard] Started {name} for a GPU mode switch.");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[RTX guard] Could not start {name}: {ex.Message}");
            return false;
        }
    }

    public static void StartServices(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            try
            {
                using var sc = new ServiceController(name);
                if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) continue;
                sc.Start();
                AppLogger.Log($"[RTX guard] Started {name} again.");
            }
            catch (Exception ex) { AppLogger.Error($"[RTX guard] Could not start {name}: {ex.Message}"); }
        }
    }

    // ---- Windows per-app graphics preference (Settings → System → Display → Graphics) ----

    private const string GpuPreferencesKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string PowerSavingValue = "GpuPreference=1;";

    /// <summary>
    /// Sets an app to "Power saving" in Windows' graphics settings. Returns false (and changes nothing) when the app
    /// already has a choice of its own, so a choice the user made is never overwritten.
    /// </summary>
    public static bool SetPowerSaving(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(GpuPreferencesKey, writable: true);
            if (key.GetValue(exePath) is not null) return false;
            key.SetValue(exePath, PowerSavingValue, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX guard] Could not set the graphics preference: " + ex.Message);
            return false;
        }
    }

    // ---- Overriding "High performance" while the RTX is meant to sleep ----
    // The RTX never reaches D3cold on this laptop, so it can't be switched off; it can only be kept from being called.
    // An app set to "High performance" wakes it whenever it starts, so in Intel-preferred modes PreySense switches
    // those apps to Power saving and puts the user's choice back afterwards.

    private const string PreferenceField = "GpuPreference=";
    private const int HighPerformancePreference = 2, PowerSavingPreference = 1;

    /// <summary>The GpuPreference number in a graphics-settings value such as "AutoHDREnable=2097;GpuPreference=2;".</summary>
    internal static int? PreferenceOf(string value)
    {
        foreach (string part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.StartsWith(PreferenceField, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(part.AsSpan(PreferenceField.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                return n;
        return null;
    }

    /// <summary>The same value with its GpuPreference set to <paramref name="preference"/>; other settings are kept.</summary>
    internal static string WithPreference(string value, int preference)
    {
        var parts = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        int index = parts.FindIndex(p => p.StartsWith(PreferenceField, StringComparison.OrdinalIgnoreCase));
        string field = PreferenceField + preference.ToString(CultureInfo.InvariantCulture);
        if (index >= 0) parts[index] = field; else parts.Add(field);
        return string.Join(";", parts) + ";";
    }

    /// <summary>
    /// Entries that may be switched: anything but Windows' global settings, NVIDIA's own driver components and
    /// PreySense. Packaged (Microsoft Store) apps are included; their entries are named by app ID.
    /// </summary>
    internal static bool IsOverridableEntry(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Equals("DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("\\DriverStore\\", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("\\NVIDIA Corporation\\", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith("\\PreySense.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Apps set to "High performance" that may be switched: entry name → its current value.</summary>
    public static Dictionary<string, string> HighPerformanceApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GpuPreferencesKey);
            return key is null ? new(StringComparer.OrdinalIgnoreCase) : HighPerformanceApps(key);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX guard] Could not read the graphics preferences: " + ex.Message);
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    internal static Dictionary<string, string> HighPerformanceApps(RegistryKey key)
    {
        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in key.GetValueNames())
            if (IsOverridableEntry(name) && key.GetValue(name) is string value && PreferenceOf(value) == HighPerformancePreference)
                apps[name] = value;
        return apps;
    }

    /// <summary>Switches a "High performance" entry to Power saving. False when it is no longer High performance.</summary>
    public static bool OverrideToPowerSaving(string name, string original) =>
        WithPreferencesKey(key => OverrideToPowerSaving(key, name, original));

    internal static bool OverrideToPowerSaving(RegistryKey key, string name, string original)
    {
        if (!IsOverridableEntry(name) || key.GetValue(name) is not string current || current != original
            || PreferenceOf(current) != HighPerformancePreference)
            return false;
        key.SetValue(name, WithPreference(original, PowerSavingPreference), RegistryValueKind.String);
        return true;
    }

    /// <summary>Puts an overridden entry back, unless the user changed or removed it since.</summary>
    public static void RestoreOverride(string name, string original) =>
        WithPreferencesKey(key => { RestoreOverride(key, name, original); return true; });

    internal static void RestoreOverride(RegistryKey key, string name, string original)
    {
        if (key.GetValue(name) is string current && current == WithPreference(original, PowerSavingPreference))
            key.SetValue(name, original, RegistryValueKind.String);
    }

    private static bool WithPreferencesKey(Func<RegistryKey, bool> action)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(GpuPreferencesKey, writable: true);
            return action(key);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX guard] Could not change the graphics preference: " + ex.Message);
            return false;
        }
    }

    /// <summary>Removes a preference PreySense added, unless it was changed since.</summary>
    public static void RemovePowerSaving(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GpuPreferencesKey, writable: true);
            if (key?.GetValue(exePath) is string value && value == PowerSavingValue)
                key.DeleteValue(exePath, throwOnMissingValue: false);
        }
        catch (Exception ex) { AppLogger.Error("[RTX guard] Could not remove the graphics preference: " + ex.Message); }
    }

    // ---- Which processes are on the RTX (from Windows' GPU performance counters) ----

    /// <summary>
    /// The LUIDs (as Windows' GPU counters spell them, "0xHIGH_0xLOW") of NVIDIA adapters, from the adapter list
    /// DirectX keeps in the registry.
    /// </summary>
    public static HashSet<string> NvidiaAdapterLuids()
    {
        var luids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var directX = hklm.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            if (directX is null) return luids;
            foreach (string sub in directX.GetSubKeyNames())
            {
                using var adapter = directX.OpenSubKey(sub);
                if (adapter?.GetValue("VendorId") is not int vendor || vendor != 0x10DE) continue;
                if (adapter.GetValue("AdapterLuid") is long luid)
                    luids.Add(FormatLuid(luid));
            }
        }
        catch (Exception ex) { AppLogger.Error("[RTX guard] " + ex.Message); }
        return luids;
    }

    public static string FormatLuid(long luid) =>
        string.Format(CultureInfo.InvariantCulture, "0x{0:X8}_0x{1:X8}", (uint)(luid >> 32), (uint)luid);

    /// <summary>
    /// Process IDs with graphics work or video memory on one of the given adapters. Empty when nothing is there;
    /// null when the counters can't be read.
    /// </summary>
    public static HashSet<int>? ProcessesOnAdapters(ISet<string> luids)
    {
        if (luids.Count == 0) return null;
        var pids = new HashSet<int>();
        try
        {
            if (!CollectFast(GpuCounters.DedicatedUsage, luids, pids))
                Collect("SELECT Name, DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory",
                    "DedicatedUsage", luids, pids);
            if (!CollectFast(GpuCounters.EngineUtilization, luids, pids))
                Collect("SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine",
                    "UtilizationPercentage", luids, pids);
            return pids;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX guard] GPU counters: " + ex.Message);
            return null;
        }
    }

    /// <summary>Fork: the same as <see cref="Collect"/>, read without WMI. False when the counter can't be read.</summary>
    private static bool CollectFast(string counter, ISet<string> luids, HashSet<int> pids)
    {
        if (GpuCounters.Read(counter) is not { } values) return false;
        foreach (var (name, value) in values)
            if (value > 0 && TryParseCounterInstance(name, out int pid, out string luid) && luids.Contains(luid))
                pids.Add(pid);
        return true;
    }

    private static void Collect(string query, string property, ISet<string> luids, HashSet<int> pids)
    {
        using var searcher = new ManagementObjectSearcher(@"root\cimv2", query);
        foreach (ManagementObject item in searcher.Get())
        {
            using (item)
            {
                if (item["Name"] is not string name || Convert.ToUInt64(item[property] ?? 0UL) == 0) continue;
                if (TryParseCounterInstance(name, out int pid, out string luid) && luids.Contains(luid))
                    pids.Add(pid);
            }
        }
    }

    /// <summary>
    /// Every process with graphics work or memory (dedicated or shared) on any GPU, as (process ID, LUID) pairs.
    /// Null when the counters can't be read.
    /// </summary>
    public static List<(int Pid, string Luid)>? ProcessesByAdapter()
    {
        var pairs = new HashSet<(int, string)>();
        try
        {
            bool fast = CollectPairsFast(GpuCounters.DedicatedUsage, pairs) && CollectPairsFast(GpuCounters.SharedUsage, pairs);
            if (!fast)
                CollectPairs("SELECT Name, DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory",
                    new[] { "DedicatedUsage", "SharedUsage" }, pairs);
            if (!CollectPairsFast(GpuCounters.EngineUtilization, pairs))
                CollectPairs("SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine",
                    new[] { "UtilizationPercentage" }, pairs);
            return pairs.ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Error("[GPU follow] GPU counters: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Fork: each process's graphics memory in use per GPU (bytes, "Local Usage": video memory on the RTX, the shared
    /// memory the Intel GPU draws in), or null when the counters can't be read.
    /// </summary>
    public static List<(int Pid, string Luid, ulong Bytes)>? GraphicsMemoryByAdapter()
    {
        var list = new List<(int, string, ulong)>();
        if (GpuCounters.Read(GpuCounters.LocalUsage) is { } values)
        {
            foreach (var (name, value) in values)
                if (value >= 1 && TryParseCounterInstance(name, out int pid, out string luid)) list.Add((pid, luid, (ulong)value));
            return list;
        }
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\cimv2",
                "SELECT Name, LocalUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (item["Name"] is not string name) continue;
                    ulong bytes = Convert.ToUInt64(item["LocalUsage"] ?? 0UL);
                    if (bytes > 0 && TryParseCounterInstance(name, out int pid, out string luid)) list.Add((pid, luid, bytes));
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[GPU follow] GPU memory counters: " + ex.Message);
            return null;
        }
    }

    /// <summary>Fork: the same as <see cref="CollectPairs"/>, read without WMI. False when the counter can't be read.</summary>
    private static bool CollectPairsFast(string counter, HashSet<(int, string)> pairs)
    {
        if (GpuCounters.Read(counter) is not { } values) return false;
        foreach (var (name, value) in values)
            if (value > 0 && TryParseCounterInstance(name, out int pid, out string luid)) pairs.Add((pid, luid));
        return true;
    }

    private static void CollectPairs(string query, string[] properties, HashSet<(int, string)> pairs)
    {
        using var searcher = new ManagementObjectSearcher(@"root\cimv2", query);
        foreach (ManagementObject item in searcher.Get())
        {
            using (item)
            {
                if (item["Name"] is not string name) continue;
                bool used = properties.Any(p => Convert.ToUInt64(item[p] ?? 0UL) > 0);
                if (used && TryParseCounterInstance(name, out int pid, out string luid)) pairs.Add((pid, luid));
            }
        }
    }

    /// <summary>
    /// Starts a program as the signed-in user, not elevated like PreySense, by asking Explorer to open it.
    /// </summary>
    public static bool LaunchAsUser(string exePath)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + exePath + "\"")
            {
                UseShellExecute = false
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[GPU follow] Could not start " + exePath + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>Parses "pid_1234_luid_0x00000000_0x0000ABCD_phys_0..." into its process ID and LUID.</summary>
    public static bool TryParseCounterInstance(string name, out int pid, out string luid)
    {
        pid = 0;
        luid = string.Empty;
        const string pidPrefix = "pid_", luidPrefix = "_luid_";
        if (!name.StartsWith(pidPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        int luidAt = name.IndexOf(luidPrefix, StringComparison.OrdinalIgnoreCase);
        if (luidAt < 0 || !int.TryParse(name.AsSpan(pidPrefix.Length, luidAt - pidPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out pid))
            return false;
        int start = luidAt + luidPrefix.Length;
        int physAt = name.IndexOf("_phys", start, StringComparison.OrdinalIgnoreCase);
        luid = physAt > start ? name[start..physAt] : name[start..];
        return luid.Length > 0;
    }
}
