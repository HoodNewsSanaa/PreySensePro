using System;
using System.Linq;

namespace PreySense.Gpu;

/// <summary>
/// Hides NVIDIA's Vulkan driver from apps started while RTX Guard keeps apps on Intel. Chromium and Electron apps
/// (browsers, Discord, Steam, WhatsApp, Claude) look at every Vulkan device when they start, which loads NVIDIA's
/// driver and wakes the RTX even when the app then draws on Intel. The Vulkan loader (1.3.234 and later) skips
/// drivers whose manifest file name matches VK_LOADER_DRIVERS_DISABLE, so the user variable is set while guarded and
/// put back afterwards. Only apps started after a change see it; apps already open keep what they started with.
/// </summary>
public static class VulkanDriverFilter
{
    public const string VariableName = "VK_LOADER_DRIVERS_DISABLE";

    /// <summary>Matches NVIDIA's Vulkan manifests (nv-vk64.json, nv-vk32.json) and no one else's.</summary>
    public const string NvidiaFilter = "*nv-vk*";

    /// <summary>The variable's value with NVIDIA's driver added, keeping any filters already there.</summary>
    public static string WithNvidiaHidden(string? current)
    {
        if (string.IsNullOrWhiteSpace(current)) return NvidiaFilter;
        bool present = current.Split(',', StringSplitOptions.TrimEntries)
            .Any(part => part.Equals(NvidiaFilter, StringComparison.OrdinalIgnoreCase));
        return present ? current : current.TrimEnd(',', ' ') + "," + NvidiaFilter;
    }

    /// <summary>
    /// Whether to write the user's original value back: only when the variable still holds what PreySense wrote,
    /// so a value the user changed since is left as they set it.
    /// </summary>
    public static bool ShouldRestore(string? current, string? original) =>
        current != original && current == WithNvidiaHidden(original);

    public static string? ReadUserValue() =>
        Environment.GetEnvironmentVariable(VariableName, EnvironmentVariableTarget.User);

    /// <summary>Writes (null removes) the user variable; Windows tells Explorer, so apps started after it see it.</summary>
    public static void WriteUserValue(string? value) =>
        Environment.SetEnvironmentVariable(VariableName, value, EnvironmentVariableTarget.User);
}
