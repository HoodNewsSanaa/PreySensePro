using System.Runtime.CompilerServices;
using Microsoft.Win32;
using PreySense.Core.Configuration;
using PreySense.Frontend.ViewModels;
using PreySense.Gpu;

namespace PreySense.Tests;

/// <summary>
/// Fork: the RTX can't reach D3cold, so it is kept from being called instead. Apps set to "High performance" are
/// switched to Power saving while an Intel-preferred mode is active, and the user's choices are put back after.
/// </summary>
[TestClass]
public class RtxGuardOverrideTests
{
    private const string Brave = @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe";
    private const string Game = @"D:\Games\Hearts of Iron IV\hoi4.exe";
    private const string Camera = "Microsoft.WindowsCamera_8wekyb3d8bbwe!App";
    private const string NvContainer = @"C:\WINDOWS\System32\DriverStore\FileRepository\nvacegpu.inf_amd64_x\Display.NvContainer\NVDisplay.Container.exe";

    [TestMethod]
    public void Preference_IsReadAndChangedWithoutLosingOtherSettings()
    {
        Assert.AreEqual(2, RtxGuard.PreferenceOf("GpuPreference=2;"));
        Assert.AreEqual(2, RtxGuard.PreferenceOf("AutoHDREnable=2097;GpuPreference=2;"));
        Assert.IsNull(RtxGuard.PreferenceOf("AutoHDREnable=0;SwapEffectUpgradeEnable=1;"));
        Assert.AreEqual("AutoHDREnable=2097;GpuPreference=1;", RtxGuard.WithPreference("AutoHDREnable=2097;GpuPreference=2;", 1));
        Assert.AreEqual("GpuPreference=1;", RtxGuard.WithPreference("GpuPreference=2;", 1));
    }

    [TestMethod]
    public void OnlyWindowsGlobalsNvidiaDriverPartsAndPreySense_AreLeftAlone()
    {
        Assert.IsTrue(RtxGuard.IsOverridableEntry(Brave));
        Assert.IsTrue(RtxGuard.IsOverridableEntry(Game)); // no game detection: games are switched too
        Assert.IsTrue(RtxGuard.IsOverridableEntry(Camera)); // Store apps included
        Assert.IsFalse(RtxGuard.IsOverridableEntry("DirectXUserGlobalSettings"));
        Assert.IsFalse(RtxGuard.IsOverridableEntry(NvContainer));
        Assert.IsFalse(RtxGuard.IsOverridableEntry(@"C:\Program Files\NVIDIA Corporation\NVIDIA app\CEF\NVIDIA app.exe"));
        Assert.IsFalse(RtxGuard.IsOverridableEntry(@"C:\Users\me\Desktop\PreySense\PreySense.exe"));
    }

    [TestMethod]
    public void Registry_OverrideAndRestore_KeepTheUsersLaterChanges()
    {
        string path = @"Software\PreySenseTests\GpuPrefs-" + Guid.NewGuid().ToString("N");
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
        try
        {
            key.SetValue("DirectXUserGlobalSettings", "AutoHDREnable=0;GpuPreference=2;");
            key.SetValue(Brave, "GpuPreference=2;");
            key.SetValue(Game, "AutoHDREnable=2097;GpuPreference=2;");
            key.SetValue(Camera, "GpuPreference=2;");
            key.SetValue(NvContainer, "GpuPreference=2;");
            key.SetValue(@"C:\apps\quiet.exe", "GpuPreference=1;");

            var apps = RtxGuard.HighPerformanceApps(key);
            CollectionAssert.AreEquivalent(new[] { Brave, Game, Camera }, apps.Keys.ToList());

            foreach (var app in apps) Assert.IsTrue(RtxGuard.OverrideToPowerSaving(key, app.Key, app.Value));
            Assert.AreEqual("GpuPreference=1;", key.GetValue(Brave));
            Assert.AreEqual("AutoHDREnable=2097;GpuPreference=1;", key.GetValue(Game));
            Assert.AreEqual("GpuPreference=2;", key.GetValue(NvContainer));
            Assert.IsFalse(RtxGuard.OverrideToPowerSaving(key, Brave, "GpuPreference=2;")); // already switched

            key.SetValue(Camera, "GpuPreference=0;"); // the user changed it meanwhile
            foreach (var app in apps) RtxGuard.RestoreOverride(key, app.Key, app.Value);
            Assert.AreEqual("GpuPreference=2;", key.GetValue(Brave));
            Assert.AreEqual("AutoHDREnable=2097;GpuPreference=2;", key.GetValue(Game));
            Assert.AreEqual("GpuPreference=0;", key.GetValue(Camera)); // their change stays
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
    }

    [TestMethod]
    public void GuardedMode_SwitchesHighPerformanceApps_AndPutsThemBackAfter()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseOverride-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Eco.RtxGuard = true);
            var (vm, prefs) = CreateViewModel(store);

            vm.ApplyRtxGuardForMode(4); // Performance: nothing switched
            Assert.AreEqual("GpuPreference=2;", prefs[Brave]);

            vm.ApplyRtxGuardForMode(6); // Eco: guarded
            Assert.AreEqual("GpuPreference=1;", prefs[Brave]);
            Assert.AreEqual("AutoHDREnable=2097;GpuPreference=1;", prefs[Game]);
            Assert.AreEqual("GpuPreference=2;", store.GetCurrent().Tuning.RtxGuardOverriddenApps[Brave]);

            vm.ApplyRtxGuardForMode(4); // back to a mode that uses the RTX
            Assert.AreEqual("GpuPreference=2;", prefs[Brave]);
            Assert.AreEqual("AutoHDREnable=2097;GpuPreference=2;", prefs[Game]);
            Assert.IsEmpty(store.GetCurrent().Tuning.RtxGuardOverriddenApps);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void ChoicesLeftSwitchedByACrash_AreRestoredAtTheNextStart()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseOverrideCrash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.RtxGuardOverriddenApps[Brave] = "GpuPreference=2;");
            var (vm, prefs) = CreateViewModel(store);
            prefs[Brave] = "GpuPreference=1;"; // still switched from the crashed session

            vm.ApplyRtxGuardForMode(4); // first mode applied after start: not guarded
            Assert.AreEqual("GpuPreference=2;", prefs[Brave]);
            Assert.IsEmpty(store.GetCurrent().Tuning.RtxGuardOverriddenApps);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void VulkanFilter_AddsNvidiaAndKeepsTheUsersOwnFilters()
    {
        Assert.AreEqual("*nv-vk*", VulkanDriverFilter.WithNvidiaHidden(null));
        Assert.AreEqual("*nv-vk*", VulkanDriverFilter.WithNvidiaHidden("  "));
        Assert.AreEqual("*amd*,*nv-vk*", VulkanDriverFilter.WithNvidiaHidden("*amd*"));
        Assert.AreEqual("*amd*, *nv-vk*", VulkanDriverFilter.WithNvidiaHidden("*amd*, *nv-vk*")); // already there
    }

    [TestMethod]
    public void GuardedMode_HidesNvidiasVulkanDriver_AndPutsTheUsersValueBack()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseVulkan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Eco.RtxGuard = true);
            var (vm, _) = CreateViewModel(store);
            string? variable = "*amd*"; // the user's own filter
            vm.VulkanVariableReader = () => variable;
            vm.VulkanVariableWriter = value => variable = value;

            vm.ApplyRtxGuardForMode(6); // Eco: hidden
            Assert.AreEqual("*amd*,*nv-vk*", variable);
            Assert.IsTrue(store.GetCurrent().Tuning.RtxGuardVulkanHidden);

            vm.ApplyRtxGuardForMode(4); // back to a mode that uses the RTX
            Assert.AreEqual("*amd*", variable);
            Assert.IsFalse(store.GetCurrent().Tuning.RtxGuardVulkanHidden);

            vm.ApplyRtxGuardForMode(6);
            variable = "*intel*"; // the user changed it while hidden
            vm.ApplyRtxGuardForMode(4);
            Assert.AreEqual("*intel*", variable); // their change stays
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void VulkanDriverLeftHiddenByACrash_IsVisibleAgainAtTheNextStart()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseVulkanCrash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => { config.Tuning.RtxGuardVulkanHidden = true; config.Tuning.RtxGuardVulkanOriginal = null; });
            var (vm, _) = CreateViewModel(store);
            string? variable = "*nv-vk*"; // still set from the crashed session
            vm.VulkanVariableReader = () => variable;
            vm.VulkanVariableWriter = value => variable = value;

            vm.ApplyRtxGuardForMode(4);
            Assert.IsNull(variable); // removed: the user had none
            Assert.IsFalse(store.GetCurrent().Tuning.RtxGuardVulkanHidden);
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>A view model whose graphics preferences live in a dictionary instead of the registry.</summary>
    private static (MainViewModel vm, Dictionary<string, string> prefs) CreateViewModel(ConfigurationService store)
    {
        var prefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Brave] = "GpuPreference=2;",
            [Game] = "AutoHDREnable=2097;GpuPreference=2;",
        };
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        vm.TuningConfigurationStore = store;
        vm.RtxGuardServiceStopper = _ => new List<string>();
        vm.RtxGuardServiceStarter = _ => { };
        vm.NvidiaAudioSetter = _ => true;
        vm.HighPerformanceAppsReader = () => prefs.Where(p => RtxGuard.PreferenceOf(p.Value) == 2)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        vm.PowerSavingOverrider = (name, original) =>
        {
            if (!prefs.TryGetValue(name, out var current) || current != original) return false;
            prefs[name] = RtxGuard.WithPreference(original, 1);
            return true;
        };
        vm.OverrideRestorer = (name, original) =>
        {
            if (prefs.TryGetValue(name, out var current) && current == RtxGuard.WithPreference(original, 1))
                prefs[name] = original;
        };
        return (vm, prefs);
    }
}
