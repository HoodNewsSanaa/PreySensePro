using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;

namespace PreySense.Gpu;

/// <summary>
/// Building blocks for the per-mode "RTX Guard", which keeps things from waking the RTX while it is meant to sleep.
/// Nothing here talks to NVIDIA's driver: services are stopped through Windows, the apps on the RTX are read from
/// Windows' own GPU counters, and apps are moved with Windows' per-app graphics preference.
/// </summary>
public static class RtxGuard
{
    // ---- NVIDIA's polling services ----

    /// <summary>
    /// NVIDIA background services that poll the GPU (NVIDIA app container, FrameView). Kept separate from the
    /// Display Container, which NVIDIA's display switching needs while a switch or an RTX-driven screen is active.
    /// </summary>
    public static readonly string[] PollingServices =
    [
        "NvContainerLocalSystem",
        "FvSvc"
    ];

    /// <summary>The service NVIDIA's display switching (Hybrid / Auto / Advanced Optimus) goes through.</summary>
    public const string DisplayContainerService = "NVDisplay.ContainerLocalSystem";

    /// <summary>
    /// Every NVIDIA background service PreySense keeps stopped while guarded with the screen on Intel: the polling
    /// services plus the Display Container, which otherwise polls the driver and wakes the RTX. The Display Container
    /// is started again before a GPU mode switch (and whenever the RTX drives the screen).
    /// </summary>
    public static readonly string[] GuardedServices =
    [
        "NvContainerLocalSystem",
        "FvSvc",
        DisplayContainerService
    ];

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
            catch (Exception ex) { AppLogger.Error($"[RTX Guard] Could not stop {name}: {ex.Message}"); }
        }
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        foreach (string name in stopping)
        {
            try
            {
                using var sc = new ServiceController(name);
                var left = deadline - DateTime.UtcNow;
                if (left > TimeSpan.Zero) sc.WaitForStatus(ServiceControllerStatus.Stopped, left);
                AppLogger.Log($"[RTX Guard] Stopped {name}.");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                AppLogger.Log($"[RTX Guard] {name} is still stopping.");
            }
            catch (Exception ex) { AppLogger.Error($"[RTX Guard] {name}: {ex.Message}"); }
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
            AppLogger.Log($"[RTX Guard] Started {name} for a GPU mode switch.");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[RTX Guard] Could not start {name}: {ex.Message}");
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
                AppLogger.Log($"[RTX Guard] Started {name} again.");
            }
            catch (Exception ex) { AppLogger.Error($"[RTX Guard] Could not start {name}: {ex.Message}"); }
        }
    }

    // ---- Windows per-app graphics preference (Settings → System → Display → Graphics) ----

    private const string GpuPreferencesKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string PowerSavingValue = "GpuPreference=1;";

    /// <summary>
    /// Sets an app to "Power saving" in Windows' graphics settings. Returns false (and changes nothing) when the app
    /// already has a choice of its own, so a choice the user made is never overwritten.
    /// </summary>
    public static bool SetPowerSaving(string entry)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(GpuPreferencesKey, writable: true);
            if (key.GetValue(entry) is not null) return false;
            key.SetValue(entry, PowerSavingValue, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[RTX Guard] Could not set the graphics preference: " + ex.Message);
            return false;
        }
    }

    /// <summary>Removes a preference PreySense added, unless it was changed since.</summary>
    public static void RemovePowerSaving(string entry)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GpuPreferencesKey, writable: true);
            if (key?.GetValue(entry) is string value && value == PowerSavingValue)
                key.DeleteValue(entry, throwOnMissingValue: false);
        }
        catch (Exception ex) { AppLogger.Error("[RTX Guard] Could not remove the graphics preference: " + ex.Message); }
    }

    // ---- Overriding "High performance" while guarded ----
    // An app set to "High performance" wakes the RTX whenever it starts, and Windows' per-app choice beats NVIDIA's
    // global setting. While guarded, those apps are switched to Power saving and the user's choice is put back after.

    private const string PreferenceField = "GpuPreference=";
    private const int HighPerformancePreference = 2, PowerSavingPreference = 1;

    /// <summary>True when an app's saved graphics choice is Power saving.</summary>
    public static bool IsSetToPowerSaving(string entry)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GpuPreferencesKey);
            return key?.GetValue(entry) is string value && PreferenceOf(value) == PowerSavingPreference;
        }
        catch { return false; }
    }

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
    /// PreySense. Packaged (Microsoft Store) apps are included; their entries are named by app ID. NVIDIA's Display
    /// Container is the one driver component let through: NVIDIA's installer sets it to High performance, so it would
    /// wake the RTX whenever it draws, and it doesn't need the RTX to draw (it still talks to the RTX through NVIDIA's
    /// driver either way). Its entry is put back like any other.
    /// </summary>
    internal static bool IsOverridableEntry(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Equals("DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase)
        && (IsNvidiaDisplayContainer(name)
            || (!name.Contains("\\DriverStore\\", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("\\NVIDIA Corporation\\", StringComparison.OrdinalIgnoreCase)))
        && !name.EndsWith("\\PreySense.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>NVIDIA's Display Container, as installed with the driver (its DriverStore folder changes per driver).</summary>
    internal static bool IsNvidiaDisplayContainer(string name) =>
        name.Contains("\\DriverStore\\", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith("\\Display.NvContainer\\NVDisplay.Container.exe", StringComparison.OrdinalIgnoreCase);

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
            AppLogger.Error("[RTX Guard] Could not read the graphics preferences: " + ex.Message);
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
            AppLogger.Error("[RTX Guard] Could not change the graphics preference: " + ex.Message);
            return false;
        }
    }

    // ---- Store apps ----

    /// <summary>
    /// The app ID ("Microsoft.YourPhone_8wekyb3d8bbwe!App") of a Microsoft Store app's process, or null for a regular
    /// program. Windows keeps a Store app's graphics choice under this ID, which stays the same across updates.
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref int length, System.Text.StringBuilder? id);

    // ---- Which processes are on the RTX (from Windows' GPU performance counters) ----

    /// <summary>
    /// The LUIDs (as Windows' GPU counters spell them, "0xHIGH_0xLOW") of NVIDIA adapters, from the adapter list
    /// DirectX keeps in the registry.
    /// </summary>
    public static HashSet<string> NvidiaAdapterLuids() => AdapterLuids(0x10DE);

    /// <summary>The LUIDs of Intel adapters (the integrated GPU), spelled as in <see cref="NvidiaAdapterLuids"/>.</summary>
    public static HashSet<string> IntelAdapterLuids() => AdapterLuids(0x8086);

    private static HashSet<string> AdapterLuids(int vendorId)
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
                if (adapter?.GetValue("VendorId") is not int vendor || vendor != vendorId) continue;
                if (adapter.GetValue("AdapterLuid") is long luid)
                    luids.Add(FormatLuid(luid));
            }
        }
        catch (Exception ex) { AppLogger.Error("[RTX Guard] " + ex.Message); }
        return luids;
    }

    /// <summary>
    /// Graphics memory each process has on each GPU (process ID, LUID, bytes), from Windows' GPU counters ("Local
    /// Usage": dedicated memory on the RTX, the reserved part of system memory on Intel). Null when unreadable.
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
                    ulong bytes = Convert.ToUInt64(item["LocalUsage"] ?? 0UL, CultureInfo.InvariantCulture);
                    if (bytes > 0 && TryParseCounterInstance(name, out int pid, out string luid)) list.Add((pid, luid, bytes));
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Move to RTX] GPU memory counters: " + ex.Message);
            return null;
        }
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
            AppLogger.Error("[RTX Guard] GPU counters: " + ex.Message);
            return null;
        }
    }

    /// <summary>The same as <see cref="Collect"/>, read without WMI. False when the counter can't be read.</summary>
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

    // ---- Where the screens are ----

    /// <summary>
    /// True when any screen on the desktop is attached to an adapter whose name contains the text (the laptop screen
    /// with the RTX driving it, or a monitor wired to the RTX). Null when the outputs cannot be listed. Reads
    /// Windows' display configuration only.
    /// </summary>
    public static bool? IsDesktopScreenOnAdapter(string adapterNameSubstring)
    {
        try
        {
            bool any = false, found = false;
            for (uint i = 0; ; i++)
            {
                var dd = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if ((dd.StateFlags & DisplayDeviceAttachedToDesktop) == 0) continue;
                any = true;
                if ((dd.DeviceString ?? string.Empty).Contains(adapterNameSubstring, StringComparison.OrdinalIgnoreCase))
                    found = true;
            }
            return any ? found : null;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"[RTX Guard] Could not list the screens: {ex.Message}");
            return null;
        }
    }

    private const int DisplayDeviceAttachedToDesktop = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint devNum, ref DisplayDevice displayDevice, uint flags);

    // ---- The RTX's HDMI/DisplayPort audio controller ----

    /// <summary>True when the RTX's audio controller is disabled, false when enabled, null when there is none.</summary>
    public static bool? IsNvidiaAudioDisabled()
    {
        bool? disabled = null;
        try
        {
            ForEachNvidiaAudioController(devInst =>
            {
                if (CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) != CrSuccess) return true;
                bool off = (status & DnHasProblem) != 0 && problem == CmProbDisabled;
                disabled = (disabled ?? true) && off; // "disabled" only when every controller is off
                return true;
            });
        }
        catch (Exception ex) { AppLogger.Log($"[RTX Guard] Could not read the RTX audio controller: {ex.Message}"); }
        return disabled;
    }

    /// <summary>Enables or disables the RTX's audio controller. False when it isn't there or Windows refused.</summary>
    public static bool SetNvidiaAudioEnabled(bool enable)
    {
        try
        {
            return ForEachNvidiaAudioController(devInst =>
            {
                // Not persistent: if PreySense doesn't get to turn it back on, a restart of Windows does.
                int result = enable ? CM_Enable_DevNode(devInst, 0) : CM_Disable_DevNode(devInst, 0);
                if (result == CrSuccess)
                    AppLogger.Log($"[RTX Guard] RTX audio controller {(enable ? "enabled" : "disabled")}.");
                else
                    AppLogger.Error($"[RTX Guard] RTX audio controller change failed: 0x{result:X}.");
                return result == CrSuccess;
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[RTX Guard] Could not change the RTX audio controller: {ex.Message}");
            return false;
        }
    }

    /// <summary>Runs <paramref name="action"/> on the RTX's audio controller(s). False when none is found or one failed.</summary>
    private static bool ForEachNvidiaAudioController(Func<int, bool> action)
    {
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, "PCI", IntPtr.Zero, DigcfAllClasses | DigcfPresent);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return false;
        bool found = false;
        try
        {
            var data = new SpDevinfoData { cbSize = Marshal.SizeOf<SpDevinfoData>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!ReadMultiString(set, ref data, SpdrpHardwareId).Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) continue;
                if (!ReadMultiString(set, ref data, SpdrpService).Trim().Equals("HDAudBus", StringComparison.OrdinalIgnoreCase)) continue;
                found = true;
                if (!action(data.devInst)) return false;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return found;
    }

    private static string ReadMultiString(IntPtr set, ref SpDevinfoData data, int property)
    {
        var buffer = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, property, out _, buffer, buffer.Length, out int size) || size <= 0)
            return string.Empty;
        return System.Text.Encoding.Unicode.GetString(buffer, 0, Math.Min(size, buffer.Length)).Replace('\0', ' ');
    }

    private const uint DigcfPresent = 0x2, DigcfAllClasses = 0x4;
    private const int SpdrpHardwareId = 0x1, SpdrpService = 0x4;
    private const int CrSuccess = 0;
    private const uint DnHasProblem = 0x400;
    private const uint CmProbDisabled = 22;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public int cbSize;
        public Guid classGuid;
        public int devInst;
        public IntPtr reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevinfoData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SpDevinfoData data, int property,
        out int regType, byte[] buffer, int bufferSize, out int requiredSize);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, int devInst, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Enable_DevNode(int devInst, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Disable_DevNode(int devInst, uint flags);
}
