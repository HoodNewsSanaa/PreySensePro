using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Helpers;

namespace PreySense.Tests;

[TestClass]
public class RestoreReliabilityTests
{
    [TestMethod]
    public void ServicesThatDoNotStart_AreReturnedForAnotherTry_UnlessRemovedOrDisabled()
    {
        var failed = ServiceRestart.Start(["Works", "ShuttingDown", "Disabled", "Removed", "works"], "[Test]", name =>
        {
            int code = name switch { "ShuttingDown" => 1115, "Disabled" => 1058, "Removed" => 1060, _ => 0 };
            if (code != 0) throw new InvalidOperationException(name, new Win32Exception(code));
        });
        CollectionAssert.AreEqual(new[] { "ShuttingDown" }, failed);
        Assert.IsTrue(ServiceRestart.IsWorthRetrying(new System.ServiceProcess.TimeoutException()));
    }

    [TestMethod]
    public void WindowsShutdown_ShortensExitWaits()
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel).GetField("_hw", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, new MockHardwareService());
        Assert.AreEqual(TimeSpan.FromSeconds(5), vm.ExitLockTimeout);
        vm.BeginSessionEnd();
        Assert.AreEqual(TimeSpan.FromSeconds(1), vm.ExitLockTimeout, "Windows gives an app about 5 s in all.");
    }

    /// <summary>
    /// This fork removed upstream's iGPU Only mode: a disabled RTX can't reach D3cold. A merge must not bring it back.
    /// </summary>
    [TestMethod]
    public void IgpuOnlyMode_StaysRemoved()
    {
        string root = FindRepoRoot();
        string window = File.ReadAllText(Path.Combine(root, "PreySense.Frontend", "MainWindow.xaml"));
        Assert.IsFalse(window.Contains("igpu", StringComparison.OrdinalIgnoreCase), "iGPU Only button is back in MainWindow.xaml.");
        string text = File.ReadAllText(Path.Combine(root, "PreySense.Frontend", "Localization", "Strings.resx"));
        Assert.IsFalse(text.Contains("iGPU_Only", StringComparison.OrdinalIgnoreCase), "iGPU Only text is back.");
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        Assert.IsNull(typeof(DeviceHelper).GetMethod("CM_Disable_DevNode", all), "DeviceHelper can disable the NVIDIA GPU again.");
        Assert.IsNull(typeof(MainViewModel).GetMethod("ApplyIgpuOnlyAsync", all));
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PreySense.Frontend", "MainWindow.xaml"))) return dir.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
