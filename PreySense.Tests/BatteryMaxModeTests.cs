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
    public void BatteryMax_DefaultCurveKeepsFansOffUntil70AndStopsAt58()
    {
        var profile = FanCurveProfile.CreateDefault(ProfileManager.BatteryMax);
        profile.Normalize(ProfileManager.BatteryMax);
        Assert.AreEqual(FanControlMode.Custom, profile.ControlMode);
        var follower = new FanCurveFollower();

        Assert.AreEqual(0, follower.Evaluate(69, 0, profile.Stages).CpuPercent, "Off below 70 °C.");
        var (cpu, _, _) = follower.Evaluate(70, 0, profile.Stages);
        Assert.AreEqual(FanStage.RpmToDuty(1800, FanStage.CpuMaxRpm), cpu, "Slowest speed from 70 °C.");
        Assert.AreNotEqual(0, follower.Evaluate(60, 0, profile.Stages).CpuPercent, "Keeps running while cooling down.");
        Assert.AreEqual(0, follower.Evaluate(58, 0, profile.Stages).CpuPercent, "Stops at 58 °C.");
        Assert.IsTrue(follower.Evaluate(95, 0, profile.Stages).CpuPercent >= FanStage.RpmToDuty(3180, FanStage.CpuMaxRpm),
            "A long load still gets cooled.");
    }

    [TestMethod]
    public void BatteryMax_OlderFilesGetTheCurveOnceOnlyIfStillOnAuto()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "preysense-bm-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            string path = System.IO.Path.Combine(dir, "preysense.json");
            var service = new ConfigurationService(path);
            service.Update(cfg => { cfg.Fans.BatteryMax = ModeFanCurveConfig.CreateDefaultEco(); cfg.Fans.BatteryMaxCurveVersion = 0; });
            var upgraded = new ConfigurationService(path).GetCurrent();
            Assert.AreEqual((int)FanControlMode.Custom, upgraded.Fans.BatteryMax.ControlMode);
            Assert.AreEqual(FanConfig.CurrentBatteryMaxCurveVersion, upgraded.Fans.BatteryMaxCurveVersion);

            // Auto chosen afterwards is kept.
            var again = new ConfigurationService(path);
            again.Update(cfg => { cfg.Fans.BatteryMax = ModeFanCurveConfig.CreateDefaultEco(); cfg.Fans.BatteryMaxCurveVersion = FanConfig.CurrentBatteryMaxCurveVersion; });
            Assert.AreEqual(0, new ConfigurationService(path).GetCurrent().Fans.BatteryMax.ControlMode);
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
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
