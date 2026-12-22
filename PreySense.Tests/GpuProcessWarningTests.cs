using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;
using PreySense.Frontend.Views;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
public sealed class GpuProcessWarningTests
{
    [TestMethod]
    public void ResolveFriendlyApplicationName_PrefersMetadataAndStripsRawPaths()
    {
        Assert.AreEqual(
            "Blender",
            MainViewModel.ResolveFriendlyApplicationName("Blender", "Blender 4.2", @"C:\Program Files\Blender\blender.exe"));

        Assert.AreEqual(
            "Google Chrome",
            MainViewModel.ResolveFriendlyApplicationName("  ", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"));

        Assert.AreEqual(
            "Cyberpunk2077",
            MainViewModel.ResolveFriendlyApplicationName(null, null, @"C:\Games\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe"));

        Assert.AreEqual(
            "obs64",
            MainViewModel.ResolveFriendlyApplicationName(null, null, "obs64.exe"));
    }

    [TestMethod]
    public void DetectActiveNvidiaGpuProcessesCore_DeduplicatesAndFiltersSystemAndSelfProcesses()
    {
        var candidates = new List<MainViewModel.GpuProcessCandidate>
        {
            new(100, 1, "PreySense", "PreySense", "PreySense", @"C:\Apps\PreySense.exe"),
            new(101, 0, "nvcontainer", "NVIDIA Container", "NVIDIA Container", @"C:\Windows\System32\nvcontainer.exe"),
            new(102, 1, "dwm", "Desktop Window Manager", "Windows", @"C:\Windows\System32\dwm.exe"),
            new(201, 1, "chrome", "Google Chrome", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
            new(202, 1, "chrome", "google chrome", "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
            new(203, 1, "blender", null, null, @"C:\Program Files\Blender\blender.exe")
        };

        var snapshot = MainViewModel.DetectActiveNvidiaGpuProcessesCore(
            readDisplayPowerState: () => 1,
            queryActiveProcesses: () => candidates,
            currentProcessId: 100);

        Assert.IsTrue(snapshot.IsAvailable);
        CollectionAssert.AreEqual(new[] { "Google Chrome", "blender" }, snapshot.Applications.ToArray());
    }

    [TestMethod]
    public void DetectActiveNvidiaGpuProcessesCore_DoesNotWakeSleepingDgpu()
    {
        bool queriedNvapi = false;

        var asleepSnapshot = MainViewModel.DetectActiveNvidiaGpuProcessesCore(
            readDisplayPowerState: () => 4,
            queryActiveProcesses: () =>
            {
                queriedNvapi = true;
                return Array.Empty<MainViewModel.GpuProcessCandidate>();
            });

        Assert.IsFalse(queriedNvapi, "NVAPI must not be queried when the dGPU is asleep (D3Cold).");
        Assert.IsTrue(asleepSnapshot.IsAvailable);
        Assert.IsEmpty(asleepSnapshot.Applications);

        var unavailableSnapshot = MainViewModel.DetectActiveNvidiaGpuProcessesCore(
            readDisplayPowerState: () => null,
            queryActiveProcesses: () =>
            {
                queriedNvapi = true;
                return Array.Empty<MainViewModel.GpuProcessCandidate>();
            });

        Assert.IsFalse(queriedNvapi, "NVAPI must not be queried when dGPU power state is unreadable.");
        Assert.IsFalse(unavailableSnapshot.IsAvailable);
        Assert.IsEmpty(unavailableSnapshot.Applications);
    }

    [TestMethod]
    [TestCategory("UI")]
    public void CustomModalDialog_TogglesWarningPanelVisibilityAndDeduplicatesItems()
    {
        WpfTestApplication.Invoke(() =>
        {
            var dialog = new CustomModalDialog();
            try
            {
                var panel = (Border)dialog.FindName("WarningPanel");
                var warningTitle = (TextBlock)dialog.FindName("WarningTitleText");
                var warningMessage = (TextBlock)dialog.FindName("WarningMessageText");
                var itemsList = (ItemsControl)dialog.FindName("WarningItemsList");
                var cancelButton = (Button)dialog.FindName("CancelButton");
                var confirmButton = (Button)dialog.FindName("ConfirmButton");

                Assert.AreEqual(Visibility.Collapsed, panel.Visibility);
                Assert.AreEqual(Visibility.Collapsed, warningMessage.Visibility);

                dialog.Title = "PreySense • Switch to iGPU Only?";
                dialog.HeaderSubtitle = " • Switch to iGPU Only?";
                dialog.Message = "Switching to iGPU Only disables the NVIDIA GPU to reduce power consumption.\n\nYou can re-enable it at any time by selecting Auto. No restart is required.";
                dialog.WarningTitle = "Active NVIDIA GPU Applications";
                dialog.WarningMessage = "The following applications may be interrupted:";
                dialog.WarningItems = new[] { "Blender", "blender", " ", "OBS Studio" };
                dialog.ConfirmText = "Switch";

                Assert.AreEqual(Visibility.Visible, panel.Visibility);
                Assert.AreEqual("Active NVIDIA GPU Applications", warningTitle.Text);
                Assert.AreEqual(Visibility.Visible, warningMessage.Visibility);
                Assert.AreEqual("The following applications may be interrupted:", warningMessage.Text);
                Assert.AreEqual("Cancel", cancelButton.Content?.ToString());
                Assert.AreEqual("Switch", confirmButton.Content?.ToString());
                var items = itemsList.ItemsSource.Cast<string>().ToArray();
                CollectionAssert.AreEqual(new[] { "Blender", "OBS Studio" }, items);

                dialog.WarningMessage = string.Empty;
                dialog.WarningItems = Array.Empty<string>();
                Assert.AreEqual(Visibility.Collapsed, panel.Visibility);
                Assert.AreEqual(Visibility.Collapsed, warningMessage.Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }
}
