using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Core.Configuration;
using PreySense.Frontend.ViewModels;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
public class BatteryMaxModeTests
{
    [TestMethod]
    public void BatteryMax_IsAPreySenseModeThatRunsTheFirmwaresEcoMode()
    {
        Assert.IsTrue(ProfileManager.IsSupportedMode(ProfileManager.BatteryMax));
        Assert.AreEqual(ProfileManager.EcoMode, ProfileManager.FirmwareMode(ProfileManager.BatteryMax));
        Assert.AreEqual((byte)0x05, ProfileManager.FirmwareMode(0x05));
        Assert.AreEqual("Battery Max", ProfileManager.ModeToProfileName(ProfileManager.BatteryMax));
        Assert.AreEqual("Eco", ProfileManager.FactoryProfileName(ProfileManager.BatteryMax));
        Assert.AreEqual(5, ProfileManager.SourceProfileIndex(ProfileManager.BatteryMax));
        Assert.AreEqual(ProfileManager.BatteryMax, ProfileManager.SourceProfileMode(5));
    }

    [TestMethod]
    public void SelectedPowerMode_ReportsBatteryMaxUntilTheFirmwareMovesOn()
    {
        var selected = new SelectedPowerMode();
        Assert.AreEqual(ProfileManager.EcoMode, SelectedPowerMode.ToFirmware(ProfileManager.BatteryMax));

        Assert.AreEqual(ProfileManager.EcoMode, selected.FromFirmware(ProfileManager.EcoMode), "Plain Eco before Battery Max is chosen.");

        selected.Selected(ProfileManager.BatteryMax);
        Assert.AreEqual(ProfileManager.BatteryMax, selected.FromFirmware(ProfileManager.EcoMode));

        // The firmware switched by itself (Mode key): Battery Max is forgotten.
        Assert.AreEqual((byte)0x01, selected.FromFirmware(0x01));
        Assert.AreEqual(ProfileManager.EcoMode, selected.FromFirmware(ProfileManager.EcoMode));

        selected.Selected(ProfileManager.BatteryMax);
        selected.Selected(ProfileManager.EcoMode);
        Assert.AreEqual(ProfileManager.EcoMode, selected.FromFirmware(ProfileManager.EcoMode), "Choosing Eco itself forgets Battery Max.");
    }

    [TestMethod]
    public void ModeIndex_RoundTripsBatteryMax()
    {
        Assert.AreEqual(5, MainViewModel.GpuModeIndex(ProfileManager.BatteryMax));
        Assert.AreEqual(ProfileManager.BatteryMax, MainViewModel.ModeIndexToByte(5));
        Assert.AreEqual(0, MainViewModel.GpuModeIndex(ProfileManager.EcoMode));
    }

    [TestMethod]
    public void BatteryMax_HasItsOwnTuningAndFanCurve()
    {
        var config = new PreySenseConfig();
        Assert.IsNotNull(config.Tuning.BatteryMax);
        Assert.AreNotSame(config.Tuning.Eco, config.Tuning.BatteryMax);
        Assert.IsNotNull(config.Fans.BatteryMax);
        Assert.AreNotSame(config.Fans.Eco, config.Fans.BatteryMax);

        config.Tuning.BatteryMax.CpuPl1Watts = 12;
        var clone = config.Tuning.Clone();
        Assert.AreEqual(12, clone.BatteryMax.CpuPl1Watts);
        Assert.IsNull(clone.Eco.CpuPl1Watts);
        Assert.IsNotNull(config.Fans.Clone().BatteryMax);
    }

    [TestMethod]
    public void BatteryMax_UsesEcosFirmwareSlotsAndPowerPlan()
    {
        Assert.AreEqual(PreySense.Core.Hardware.AcerErm4Table.ModeDbOffset(ProfileManager.EcoMode),
            PreySense.Core.Hardware.AcerErm4Table.ModeDbOffset(ProfileManager.BatteryMax));
        Assert.AreEqual(WindowsPowerPolicy.OverlayEfficiency, WindowsPowerPolicy.OverlaySchemeForMode(ProfileManager.BatteryMax));
        Assert.AreSame(FactoryFanReference.GetTable(ProfileManager.EcoMode),
            FactoryFanReference.GetTable(ProfileManager.BatteryMax));
    }
}
