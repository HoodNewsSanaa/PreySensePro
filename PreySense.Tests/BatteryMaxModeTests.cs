using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
public sealed class BatteryMaxModeTests
{
    [TestMethod]
    public void BatteryMax_RunsFirmwareEco_AndIsOfferedWhereverEcoIs()
    {
        Assert.AreEqual((byte)0x06, ProfileManager.FirmwareMode(ProfileManager.BatteryMax));
        Assert.AreEqual((byte)0x04, ProfileManager.FirmwareMode(0x04));
        Assert.IsTrue(ProfileManager.IsSupportedMode(ProfileManager.BatteryMax));
        Assert.AreEqual("Eco", ProfileManager.FactoryProfileName(ProfileManager.BatteryMax));

        var withEco = ProfileManager.WithPreySenseModes(new byte[] { 0x06, 0x01 });
        CollectionAssert.Contains(withEco.ToArray(), ProfileManager.BatteryMax);
        var withoutEco = ProfileManager.WithPreySenseModes(new byte[] { 0x01, 0x04 });
        CollectionAssert.DoesNotContain(withoutEco.ToArray(), ProfileManager.BatteryMax);

        Assert.IsTrue(ProfileManager.IsModeAvailableForPowerSource(
            ProfileManager.BatteryMax, PreySense.Core.Services.PowerSourceKind.Battery, new byte[] { 0x06, 0x01 }));
    }

    [TestMethod]
    public void BatteryMax_IsLeftOutOfTheModeKeyCycle()
    {
        var modes = new byte[] { 0x06, 0x00, 0x01, ProfileManager.BatteryMax };
        Assert.AreEqual((byte)0x00, ProfileManager.CycleMode(0x06, modes));
        Assert.AreEqual((byte)0x06, ProfileManager.CycleMode(0x01, modes));
        Assert.AreEqual((byte)0x00, ProfileManager.CycleMode(ProfileManager.BatteryMax, modes), "From Battery Max the cycle goes on as from Eco.");
    }

    [TestMethod]
    public void SelectedPowerMode_ReportsBatteryMaxOnlyWhileTheFirmwareStaysInEco()
    {
        var selected = new SelectedPowerMode();
        Assert.AreEqual((byte)0x06, SelectedPowerMode.ToFirmware(ProfileManager.BatteryMax));
        selected.Selected(ProfileManager.BatteryMax);
        Assert.AreEqual(ProfileManager.BatteryMax, selected.FromFirmware(0x06));
        Assert.AreEqual((byte)0x01, selected.FromFirmware(0x01), "The Mode key moved the firmware on.");
        Assert.AreEqual((byte)0x06, selected.FromFirmware(0x06), "Battery Max is forgotten once the firmware left Eco.");
        selected.Selected(ProfileManager.BatteryMax);
        selected.Selected(0x06);
        Assert.AreEqual((byte)0x06, selected.FromFirmware(0x06));
    }

    [TestMethod]
    public void BatteryMaxNativeCurve_KeepsFansOffUntil70C_AndStopsTwelveBelow()
    {
        var stages = new[]
        {
            Stage(57, 0, 57, 0, 0), Stage(64, 40, 62, 40, 2000), Stage(70, 56, 66, 56, 2600),
            Stage(81, 65, 75, 61, 3400), Stage(127, 77, 127, 70, 4400),
        };
        var shifted = FanCurveProfile.ShiftNativeStagesForBatteryMax(stages);

        Assert.AreEqual(70, shifted[0].CpuRiseC);
        Assert.AreEqual(68, shifted[0].GpuRiseC);
        Assert.AreEqual(58, shifted[1].CpuFallC);
        Assert.AreEqual(56, shifted[1].GpuFallC);
        Assert.AreEqual(77, shifted[1].CpuRiseC, "Later steps keep Eco's spacing.");
        Assert.AreEqual(127, shifted[4].CpuRiseC, "The EC's 'never' marker stays.");
        Assert.AreEqual(0, shifted[0].CpuTargetRpm);
        Assert.AreEqual(2000, shifted[1].CpuTargetRpm, "Speeds stay Eco's.");
        for (int i = 1; i < shifted.Count; i++)
        {
            Assert.IsTrue(shifted[i].CpuFallC < shifted[i - 1].CpuRiseC, $"stage {i} CPU fall below previous rise");
            if (shifted[i].CpuRiseC < 127) Assert.IsTrue(shifted[i].CpuRiseC > shifted[i - 1].CpuRiseC);
        }
        Assert.AreEqual(57, stages[0].CpuRiseC, "The input is left alone.");
    }

    [TestMethod]
    public void BatteryMaxSoftwareCurve_StartsAt70C_FromZeroRpm()
    {
        var points = new[]
        {
            new SoftwareCoolingPoint { CpuTempC = 56, GpuTempC = 56, CpuTargetRpm = 0, GpuTargetRpm = 0 },
            new SoftwareCoolingPoint { CpuTempC = 64, GpuTempC = 62, CpuTargetRpm = 2000, GpuTargetRpm = 2000, CoolingPercent = 30 },
            new SoftwareCoolingPoint { CpuTempC = 81, GpuTempC = 75, CpuTargetRpm = 3400, GpuTargetRpm = 3400, CoolingPercent = 60 },
        };
        var shifted = FanCurveProfile.ShiftSoftwarePointsForBatteryMax(points);
        Assert.AreEqual(70, shifted[0].CpuTempC);
        Assert.AreEqual(68, shifted[0].GpuTempC);
        Assert.AreEqual(0, shifted[0].CpuTargetRpm);
        Assert.AreEqual(78, shifted[1].CpuTempC);
        Assert.AreEqual(95, shifted[2].CpuTempC);
    }

    [TestMethod]
    public void BatteryMaxDefaultProfile_IsCustom()
    {
        var profile = FanCurveProfile.CreateDefault(ProfileManager.BatteryMax);
        Assert.AreEqual(FanControlMode.Custom, profile.ControlMode);
        Assert.AreEqual(FanControlMode.Auto, FanCurveProfile.CreateDefault(0x06).ControlMode, "Eco stays as it is.");
        Assert.AreEqual((int)FanControlMode.Custom, PreySense.Core.Configuration.ModeFanCurveConfig.CreateDefaultBatteryMax().ControlMode);
    }

    private static NativeEcStageConfig Stage(int cpuRise, int cpuFall, int gpuRise, int gpuFall, int rpm) => new()
    {
        CpuRiseC = cpuRise, CpuFallC = cpuFall, GpuRiseC = gpuRise, GpuFallC = gpuFall,
        CpuTargetRpm = rpm, GpuTargetRpm = rpm
    };
}
