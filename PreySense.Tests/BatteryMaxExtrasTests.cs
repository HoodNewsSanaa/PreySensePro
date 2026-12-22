using PreySense.Core.Configuration;
using PreySense.Frontend.ViewModels;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
public class BatteryMaxExtrasTests
{
    [TestMethod]
    public void OnlyBatteryMaxUsesTheSavers_AndHibernateIsOffUntilChosen()
    {
        var profile = TuningConfig.CreateDefaultBatteryMax();
        Assert.AreEqual((true, false), MainViewModel.WantedBatteryMaxExtras(ProfileManager.BatteryMax, profile));
        Assert.AreEqual((false, false), MainViewModel.WantedBatteryMaxExtras(0x01, profile));

        profile.WindowsExtraHibernate = true;
        Assert.AreEqual((true, true), MainViewModel.WantedBatteryMaxExtras(ProfileManager.BatteryMax, profile));

        profile.ApplyWindowsExtras = false;
        Assert.AreEqual((false, false), MainViewModel.WantedBatteryMaxExtras(ProfileManager.BatteryMax, profile));
    }

    [TestMethod]
    [DataRow(0u, 3600u, DisplayName = "never")]
    [DataRow(0x7fffffffu, 3600u, DisplayName = "practically never")]
    [DataRow(900u, 900u, DisplayName = "already sooner")]
    public void HibernateIsNeverPutOff(uint plan, uint expected) =>
        Assert.AreEqual(expected, WindowsPlanSetting.HibernateSeconds(plan));

    [TestMethod]
    public void AValueChangedByHandIsKept()
    {
        Assert.AreEqual(0u, WindowsPlanSetting.ValueToRestore(current: 3600, applied: 3600, original: 0));
        Assert.AreEqual(600u, WindowsPlanSetting.ValueToRestore(current: 600, applied: 3600, original: 0));
    }

    [TestMethod]
    public void OriginalsSurviveAConfigReload()
    {
        string path = Path.Combine(Path.GetTempPath(), $"PreySense-Extras-{Guid.NewGuid():N}.json");
        var backup = new PlanSettingBackup(Guid.NewGuid(), 0, 0, 0, 3600);
        try
        {
            using (var service = new ConfigurationService(path))
                service.Update(cfg =>
                {
                    cfg.Tuning.BatteryMaxHibernateOriginal = backup;
                });
            using var reloaded = new ConfigurationService(path);
            Assert.AreEqual(backup, reloaded.GetCurrent().Tuning.BatteryMaxHibernateOriginal);
        }
        finally { try { File.Delete(path); } catch { } }
    }
}
