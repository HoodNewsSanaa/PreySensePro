using System.Reflection;
using System.Runtime.CompilerServices;
using PreySense.Core.Configuration;
using PreySense.Core.Hardware;
using PreySense.Core.Services;
using PreySense.Frontend.ViewModels;

namespace PreySense.Tests;

/// <summary>Fork: per-mode CPU frequency cap and other Mode Extras, diagnostics helpers.</summary>
[TestClass]
public class ForkModeExtrasTests
{
    [TestMethod]
    public void FrequencyCap_IsWrittenForCappedMode_AndRemovedOnlyIfPreySenseSetIt()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseCap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Balanced.CpuMaxFrequencyMhz = 4000);
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var writes = new List<int>();
            vm.CpuFrequencyCapWriter = mhz => { writes.Add(mhz); return true; };

            vm.ApplyCpuFrequencyCapForMode(4); // Performance: no cap, none set by PreySense → untouched
            CollectionAssert.AreEqual(Array.Empty<int>(), writes);

            vm.ApplyCpuFrequencyCapForMode(1); // Balanced: 4.0 GHz
            CollectionAssert.AreEqual(new[] { 4000 }, writes);
            Assert.AreEqual(4000, store.GetCurrent().Tuning.LastAppliedCpuFrequencyCapMhz);

            vm.ApplyCpuFrequencyCapForMode(5); // Turbo: no cap → remove ours
            CollectionAssert.AreEqual(new[] { 4000, 0 }, writes);
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedCpuFrequencyCapMhz);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void FrequencyCap_RejectsOutOfRangeValues()
    {
        Assert.IsFalse(PreySense.Mode.CpuFrequencyCap.IsValidCap(null));
        Assert.IsFalse(PreySense.Mode.CpuFrequencyCap.IsValidCap(0));
        Assert.IsFalse(PreySense.Mode.CpuFrequencyCap.IsValidCap(100));
        Assert.IsTrue(PreySense.Mode.CpuFrequencyCap.IsValidCap(4000));
    }

    [TestMethod]
    public void NewModeFields_RoundTripThroughConfigFile()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseExtras-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "preysense.json");
            new ConfigurationService(path).Update(config =>
            {
                config.Tuning.Eco.CpuMaxFrequencyMhz = 2400;
                config.Tuning.Eco.RtxGuard = true;
            });
            var eco = new ConfigurationService(path).GetCurrent().Tuning.Eco;
            Assert.AreEqual(2400, eco.CpuMaxFrequencyMhz);
            Assert.AreEqual(true, eco.RtxGuard);
            Assert.AreEqual(2400, eco.Clone().CpuMaxFrequencyMhz);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void OldPerModeProchotValue_IsDroppedOnLoad()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseProchot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "preysense.json");
            File.WriteAllText(path, "{\"SchemaVersion\":" + PreySenseConfig.CurrentSchemaVersion +
                ",\"Tuning\":{\"Eco\":{\"ProchotOffsetOverrideCelsius\":35,\"CpuMaxFrequencyMhz\":2400}}}");
            var eco = new ConfigurationService(path).GetCurrent().Tuning.Eco;
            Assert.AreEqual(2400, eco.CpuMaxFrequencyMhz);
            Assert.IsFalse(eco.AdditionalSettings?.ContainsKey("ProchotOffsetOverrideCelsius") == true);
        }
        finally { Directory.Delete(folder, true); }
    }
    [TestMethod]
    public void Diagnostics_RestOfSystemIsBatteryMinusPackage()
    {
        var snapshot = new PowerDiagnosticsSnapshot(false, 50, 21.5, 0, 6.5, Array.Empty<PackageCStateResidency>(), false, 4, null);
        Assert.AreEqual(15.0, snapshot.RestOfSystemWatts!.Value, 0.001);
        Assert.AreEqual("D3 (asleep)", PowerDiagnosticsSampler.DescribeGpuState(4, null));
        Assert.AreEqual("Disabled", PowerDiagnosticsSampler.DescribeGpuState(null, true));
    }

    [TestMethod]
    public void Diagnostics_SamplerWithoutDriverReportsNoCStates()
    {
        var sampler = new PowerDiagnosticsSampler(null);
        Assert.IsFalse(sampler.PackageCStatesSupported);
    }

    [TestMethod]
    [DoNotParallelize] // GpuClockLock is process-wide state
    public void GpuClockLock_WaitsWhileAsleep_AndAppliesOnWake()
    {
        var oldState = PreySense.Gpu.GpuClockLock.PowerStateReader;
        var oldWriter = PreySense.Gpu.GpuClockLock.DriverWriter;
        var oldDisabled = PreySense.Gpu.GpuClockLock.DeviceDisabledReader;
        try
        {
            int? state = 4;
            var writes = new List<int>();
            PreySense.Gpu.GpuClockLock.PowerStateReader = () => state;
            PreySense.Gpu.GpuClockLock.DeviceDisabledReader = () => false;
            PreySense.Gpu.GpuClockLock.DriverWriter = mhz => { writes.Add(mhz); return 0; };

            Assert.IsFalse(PreySense.Gpu.GpuClockLock.Request(2000, false)); // asleep: no driver call
            Assert.IsEmpty(writes);
            Assert.IsTrue(PreySense.Gpu.GpuClockLock.IsPending);

            state = 1;
            Assert.IsTrue(PreySense.Gpu.GpuClockLock.Request(2000, false));
            CollectionAssert.AreEqual(new[] { 2000 }, writes);
            Assert.IsFalse(PreySense.Gpu.GpuClockLock.IsPending);

            PreySense.Gpu.GpuClockLock.MarkDriverRestarted(); // driver restarted while awake: sent again
            CollectionAssert.AreEqual(new[] { 2000, 2000 }, writes);

            Assert.IsTrue(PreySense.Gpu.GpuClockLock.Request(0, true)); // remove
            CollectionAssert.AreEqual(new[] { 2000, 2000, 0 }, writes);
            Assert.IsFalse(PreySense.Gpu.GpuClockLock.Request(0, false)); // nothing to do
            Assert.HasCount(3, writes);
        }
        finally
        {
            PreySense.Gpu.GpuClockLock.Stop();
            PreySense.Gpu.GpuClockLock.PowerStateReader = oldState;
            PreySense.Gpu.GpuClockLock.DriverWriter = oldWriter;
            PreySense.Gpu.GpuClockLock.DeviceDisabledReader = oldDisabled;
        }
    }

    [TestMethod]
    public void GpuClockLimit_PerMode_RemovesOnlyItsOwnLimit()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseGpuLock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Quiet.GpuMaxClockMhz = 1800);
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var requests = new List<(int Mhz, bool Reset)>();
            vm.GpuClockLockRequester = (mhz, reset) => { requests.Add((mhz, reset)); return true; };

            vm.ApplyGpuClockLockForMode(1); // Balanced, nothing of ours in place
            Assert.AreEqual((0, false), requests[^1]);

            vm.ApplyGpuClockLockForMode(0); // Quiet: 1800 MHz
            Assert.AreEqual((1800, false), requests[^1]);
            Assert.AreEqual(1800, store.GetCurrent().Tuning.LastAppliedGpuClockLockMhz);

            vm.ApplyGpuClockLockForMode(5); // Turbo: remove ours
            Assert.AreEqual((0, true), requests[^1]);
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedGpuClockLockMhz);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void BackgroundSleep_FollowsWindowAndSetting()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseSleep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var calls = new List<bool>();
            vm.EfficiencyModeSetter = on => calls.Add(on);

            Assert.IsTrue(vm.IsSleepInBackgroundEnabled); // on by default
            vm.SetBackgroundSleep(true); // still restoring startup settings: stays awake
            Assert.IsFalse(vm.IsBackgroundAsleep);
            Assert.AreEqual(0, calls.Count);
            vm.FinishStartupWork(); // the window is still hidden: sleeps now
            Assert.IsTrue(vm.IsBackgroundAsleep);
            vm.SetBackgroundSleep(true);
            vm.SetBackgroundSleep(true); // no repeat
            Assert.IsTrue(vm.IsBackgroundAsleep);
            vm.SetBackgroundSleep(false);
            CollectionAssert.AreEqual(new[] { true, false }, calls);

            store.Update(config => config.General.SleepInBackground = false);
            vm.SetBackgroundSleep(true); // setting off: stays awake
            Assert.IsFalse(vm.IsBackgroundAsleep);
            CollectionAssert.AreEqual(new[] { true, false }, calls);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void PcieLinkPower_SavesWindowsValuesAndRestoresThem()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySensePcie-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.PcieLinkPowerSaving = 2;
                config.Tuning.Balanced.PcieLinkPowerSaving = 1;
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var writes = new List<int>();
            var restores = new List<(int? Ac, int? Dc)>();
            vm.PcieLinkPowerReader = dc => dc ? 1 : 0; // Windows had AC Off, DC Moderate
            vm.PcieLinkPowerWriter = level => { writes.Add(level); return true; };
            vm.PcieLinkPowerRestorer = (ac, dc) => { restores.Add((ac, dc)); return true; };

            vm.ApplyPcieLinkPowerSavingForMode(4); // Performance: leave alone, nothing of ours
            Assert.IsEmpty(writes);
            Assert.IsEmpty(restores);

            vm.ApplyPcieLinkPowerSavingForMode(6); // Eco: maximum
            vm.PcieLinkPowerReader = dc => 2;      // now reads PreySense's own value; must not be saved
            vm.ApplyPcieLinkPowerSavingForMode(1); // Balanced: moderate
            CollectionAssert.AreEqual(new[] { 2, 1 }, writes);
            Assert.AreEqual(0, store.GetCurrent().Tuning.OriginalPcieLinkPowerSavingAc);
            Assert.AreEqual(1, store.GetCurrent().Tuning.OriginalPcieLinkPowerSavingDc);

            vm.ApplyPcieLinkPowerSavingForMode(5); // Turbo: back to Windows' values
            Assert.AreEqual((0, 1), restores.Single());
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedPcieLinkPowerSaving);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void CpuMaxState_KeepsPAndECoresSeparateAndRestoresWindowsValues()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseCpuState-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.CpuMaxStatePercent = 99;
                config.Tuning.Eco.CpuMaxStateEfficientPercent = 70;
                config.Tuning.Balanced.CpuMaxStatePercent = 90; // E-cores left to Windows
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var p = PreySense.Mode.CpuMaxProcessorState.PerformanceCores;
            var e = PreySense.Mode.CpuMaxProcessorState.EfficientCores;
            var writes = new List<(string Name, int Percent)>();
            var restores = new List<(string Name, int? Ac, int? Dc)>();
            vm.CpuMaxStateReader = (setting, dc) => setting == p ? (dc ? 80 : 100) : 100;
            vm.CpuMaxStateWriter = (setting, percent) => { writes.Add((setting.Name, percent)); return true; };
            vm.CpuMaxStateRestorer = (setting, ac, dc) => { restores.Add((setting.Name, ac, dc)); return true; };

            vm.ApplyCpuMaxStateForMode(4); // Performance: nothing set, nothing of ours
            Assert.IsEmpty(writes);
            Assert.IsEmpty(restores);

            vm.ApplyCpuMaxStateForMode(6); // Eco: P 99, E 70
            vm.CpuMaxStateReader = (_, _) => 55; // now reads PreySense's own values; must not be saved
            vm.ApplyCpuMaxStateForMode(1); // Balanced: P 90, E back to Windows
            CollectionAssert.AreEqual(new[] { (p.Name, 99), (e.Name, 70), (p.Name, 90) }, writes);
            Assert.AreEqual((e.Name, (int?)100, (int?)100), restores.Single());
            var tuning = store.GetCurrent().Tuning;
            Assert.AreEqual(100, tuning.OriginalCpuMaxStatePercentAc);
            Assert.AreEqual(80, tuning.OriginalCpuMaxStatePercentDc);
            Assert.AreEqual(90, tuning.LastAppliedCpuMaxStatePercent);
            Assert.IsNull(tuning.LastAppliedCpuMaxStateEfficientPercent);

            vm.ApplyCpuMaxStateForMode(5); // Turbo: P back to Windows' values
            Assert.AreEqual((p.Name, (int?)100, (int?)80), restores.Last());
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedCpuMaxStatePercent);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void CpuMaxState_ClearsAModeCapLeftInThePlan()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseCpuStuck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.CpuMaxStatePercent = 30;
                config.Tuning.Eco.CpuMaxStateEfficientPercent = 30;
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var p = PreySense.Mode.CpuMaxProcessorState.PerformanceCores;
            var writes = new List<(string Name, int Percent)>();
            var restores = new List<(string Name, int? Ac, int? Dc)>();
            // Eco's 30% is still in the plan, though nothing is held; the E-cores carry the user's own 99%.
            vm.CpuMaxStateReader = (setting, dc) => setting == p ? 30 : 99;
            vm.CpuMaxStateWriter = (setting, percent) => { writes.Add((setting.Name, percent)); return true; };
            vm.CpuMaxStateRestorer = (setting, ac, dc) => { restores.Add((setting.Name, ac, dc)); return true; };

            vm.ApplyCpuMaxStateForMode(4); // Performance leaves it alone: the leftover cap is cleared, 99% kept
            Assert.IsEmpty(writes);
            Assert.AreEqual((p.Name, (int?)100, (int?)100), restores.Single());

            vm.ApplyCpuMaxStateForMode(6); // Eco: the leftover 30% isn't saved as Windows' value
            var tuning = store.GetCurrent().Tuning;
            Assert.AreEqual(100, tuning.OriginalCpuMaxStatePercentAc);
            Assert.AreEqual(100, tuning.OriginalCpuMaxStatePercentDc);
            Assert.AreEqual(99, tuning.OriginalCpuMaxStateEfficientPercentAc);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void PreferredGpu_WaitsForTheRtxSkipsRepeatsAndRestoresNvidiaValues()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySensePreferredGpu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.PreferredGpu = (int)PreySense.Gpu.NvidiaPreferredGpu.Integrated;
                config.Tuning.Quiet.PreferredGpu = (int)PreySense.Gpu.NvidiaPreferredGpu.Integrated;
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var original = new PreySense.Gpu.NvidiaPreferredGpuValues(null, 0x10); // McCompat at driver default
            var result = PreySense.Gpu.NvidiaSettingsResult.NoNvidiaGpu;
            var writes = new List<uint>();
            var restores = new List<PreySense.Gpu.NvidiaPreferredGpuValues>();
            vm.PreferredGpuReader = () => (result, original);
            vm.PreferredGpuWriter = value => { writes.Add(value); return PreySense.Gpu.NvidiaSettingsResult.Ok; };
            vm.PreferredGpuRestorer = values => { restores.Add(values); return PreySense.Gpu.NvidiaSettingsResult.Ok; };

            vm.ApplyPreferredGpuForMode(6); // Eco while the RTX is off: nothing written, nothing remembered
            Assert.IsEmpty(writes);
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedPreferredGpu);

            result = PreySense.Gpu.NvidiaSettingsResult.Ok; // RTX back on
            vm.ApplyPreferredGpuForMode(6);
            vm.ApplyPreferredGpuForMode(0); // Quiet: same choice, no driver call
            CollectionAssert.AreEqual(new[] { PreySense.Gpu.NvidiaPreferredGpu.Integrated }, writes);
            Assert.IsNull(store.GetCurrent().Tuning.OriginalPreferredGpuMcCompat);
            Assert.AreEqual(0x10L, store.GetCurrent().Tuning.OriginalPreferredGpuRenderingMode);

            vm.ApplyPreferredGpuForMode(4); // Performance: left alone, so NVIDIA's values go back
            Assert.AreEqual(original, restores.Single());
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedPreferredGpu);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void Physx_SetsCpuAndRestoresNvidiaValues()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySensePhysx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Eco.PhysxProcessor = PreySense.Gpu.NvidiaPhysx.Cpu);
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var original = new PreySense.Gpu.NvidiaPhysxValues(1, 0x200); // Auto-select on the RTX
            int cpuWrites = 0;
            var restores = new List<PreySense.Gpu.NvidiaPhysxValues>();
            vm.PhysxReader = () => original;
            vm.PhysxCpuWriter = () => { cpuWrites++; return true; };
            vm.PhysxRestorer = values => { restores.Add(values); return true; };

            vm.ApplyPhysxForMode(4); // Performance: nothing of ours
            Assert.AreEqual(0, cpuWrites);
            vm.ApplyPhysxForMode(6); // Eco: CPU
            vm.PhysxReader = () => new PreySense.Gpu.NvidiaPhysxValues(0, 0); // PreySense's own value; not saved
            vm.ApplyPhysxForMode(6);
            Assert.AreEqual(2, cpuWrites);
            Assert.AreEqual(1, store.GetCurrent().Tuning.OriginalPhysxAuto);
            Assert.AreEqual(0x200L, store.GetCurrent().Tuning.OriginalPhysxGpuId);

            vm.ApplyPhysxForMode(4); // back to NVIDIA's values
            Assert.AreEqual(original, restores.Single());
            Assert.IsNull(store.GetCurrent().Tuning.LastAppliedPhysxProcessor);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void CoreParking_KeepsAllCoresUnparkedAndRestoresWindowsValues()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseParking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Eco.KeepAllCoresUnparked = true);
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var writes = new List<(string Name, int Value)>();
            var restores = new List<(string Name, int? Ac, int? Dc)>();
            vm.PlanSettingReader = (setting, dc) => dc ? 10 : 50; // this laptop's Balanced plan
            vm.PlanSettingWriter = (setting, value) => { writes.Add((setting.Name, value)); return true; };
            vm.PlanSettingRestorer = (setting, ac, dc) => { restores.Add((setting.Name, ac, dc)); return true; };

            Assert.IsTrue(vm.KeepAllCoresUnparkedForModeIndex(0)); // index 0 is Eco
            vm.ApplyProcessorPolicyForMode(6); // Eco: both core classes at 100% minimum unparked
            CollectionAssert.AreEquivalent(
                new[] { PreySense.Mode.ProcessorPolicySettings.UnparkedCoresEfficient.Name, PreySense.Mode.ProcessorPolicySettings.UnparkedCoresPerformance.Name },
                writes.Select(w => w.Name).ToArray());
            Assert.IsTrue(writes.All(w => w.Value == 100));

            vm.ApplyProcessorPolicyForMode(4); // Performance leaves it alone: Windows' values back
            Assert.HasCount(2, restores);
            Assert.IsTrue(restores.All(r => r.Ac == 50 && r.Dc == 10));
            Assert.IsEmpty(store.GetCurrent().Tuning.HeldPlanSettings);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void PowerPlan_SwitchesPerModeAndBackToWindowsPlan()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySensePlan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var balanced = PreySense.Mode.WindowsPowerPlans.Balanced;
            var bitsum = Guid.NewGuid();
            var other = Guid.NewGuid();
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Eco.PowerPlan = bitsum.ToString("D"));
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            Guid? active = balanced;
            vm.PowerPlanLister = () => new[]
            {
                new PreySense.Mode.WindowsPowerPlan(balanced, "Balanced"),
                new PreySense.Mode.WindowsPowerPlan(bitsum, "Bitsum Highest Performance"),
                new PreySense.Mode.WindowsPowerPlan(other, "Power saver"),
            };
            vm.ActivePowerPlanReader = () => active;
            vm.PowerPlanActivator = id => { active = id; return true; };

            Assert.AreEqual(bitsum, vm.PowerPlanForModeIndex(0)); // index 0 is Eco
            vm.ApplyPowerPlanForMode(6); // Eco switches to Bitsum
            Assert.AreEqual(bitsum, active);
            Assert.AreEqual(balanced.ToString("D"), store.GetCurrent().Tuning.OriginalPowerPlan);

            vm.ApplyPowerPlanForMode(4); // Performance sets no plan: back to Windows' plan
            Assert.AreEqual(balanced, active);
            Assert.IsNull(store.GetCurrent().Tuning.OriginalPowerPlan);

            vm.ApplyPowerPlanForMode(6);
            active = other;              // the user picks a plan themselves
            vm.ApplyPowerPlanForMode(4); // ...and it stays
            Assert.AreEqual(other, active);
            Assert.IsNull(store.GetCurrent().Tuning.OriginalPowerPlan);

            Assert.IsTrue(PreySense.Mode.WindowsPowerPlans.IsBitsumPlan("Bitsum Highest Performance"));
            Assert.IsFalse(PreySense.Mode.WindowsPowerPlans.IsBitsumPlan("Balanced"));
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void MaxUnparkedCores_AndEagerParking_AreHeldAndRestored()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseParkMax-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var writes = new List<(string Name, int Value)>();
            var restores = new List<string>();
            vm.PlanSettingReader = (setting, dc) => 3;
            vm.PlanSettingWriter = (setting, value) => { writes.Add((setting.Name, value)); return true; };
            vm.PlanSettingRestorer = (setting, ac, dc) => { restores.Add(setting.Name); return true; };
            store.Update(config =>
            {
                config.Tuning.BatteryMax.MaxUnparkedCoresPercent = 25;
                config.Tuning.BatteryMax.ParkEagerly = true;
            });

            Assert.AreEqual(25, vm.MaxUnparkedCoresForModeIndex(5)); // index 5 is Battery Max
            Assert.IsTrue(vm.ParkEagerlyForModeIndex(5));
            Assert.IsFalse(vm.ParkEagerlyForModeIndex(2));

            vm.ApplyProcessorPolicyForMode(PreySense.Mode.ProfileManager.BatteryMax);
            Assert.AreEqual(2, writes.Count(w => w.Name.StartsWith("Core parking max cores") && w.Value == 25));
            Assert.IsTrue(writes.Contains(("Core parking increase policy", 1)));  // one core at a time
            Assert.IsTrue(writes.Contains(("Core parking decrease policy", 2)));  // park all possible
            Assert.IsTrue(writes.Contains(("Core parking increase time", 3)));
            Assert.IsTrue(writes.Contains(("Core parking decrease time", 1)));

            vm.ApplyProcessorPolicyForMode(4); // Performance leaves them alone: Windows' values back
            Assert.HasCount(6, restores);
            Assert.IsEmpty(store.GetCurrent().Tuning.HeldPlanSettings);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void BatteryWidget_AveragesOverFiveMinutesByDefault()
    {
        Assert.AreEqual(300, new PreySense.Core.Configuration.BatteryConfig().WidgetAverageSeconds);
        Assert.AreEqual(300, PreySense.Frontend.Views.BatteryWidgetWindow.NormalizeAverageSeconds(300));
        Assert.AreEqual(900, PreySense.Frontend.Views.BatteryWidgetWindow.NormalizeAverageSeconds(900));
        Assert.AreEqual(300, PreySense.Frontend.Views.BatteryWidgetWindow.NormalizeAverageSeconds(7)); // not offered: default
        Assert.AreEqual(300, PreySense.Frontend.Views.BatteryWidgetWindow.NormalizeAverageSeconds(0));
    }

    [TestMethod]
    public void DynamicBoost_UsesTheIdlePlanWithoutInputAndComesBackOnInput()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseBoost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var balanced = PreySense.Mode.WindowsPowerPlans.Balanced;
            var fast = Guid.NewGuid();
            var saver = Guid.NewGuid();
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.PowerPlan = fast.ToString("D");
                config.Tuning.Eco.IdlePowerPlan = saver.ToString("D");
                config.Tuning.Eco.IdleMinutes = 2;
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            Guid? active = balanced;
            TimeSpan? idleFor = TimeSpan.Zero;
            vm.PowerPlanLister = () => new[]
            {
                new PreySense.Mode.WindowsPowerPlan(balanced, "Balanced"),
                new PreySense.Mode.WindowsPowerPlan(fast, "PreySense Highest Performance"),
                new PreySense.Mode.WindowsPowerPlan(saver, "Power saver"),
            };
            vm.ActivePowerPlanReader = () => active;
            vm.PowerPlanActivator = id => { active = id; return true; };
            vm.LastInputReader = () => idleFor;
            bool displayKeptOn = false;
            vm.DisplayKeptOnReader = () => displayKeptOn;

            Assert.AreEqual(2, vm.IdleMinutesForModeIndex(0));
            vm.ApplyPowerPlanForMode(6); // Eco, in use: the mode's plan
            Assert.AreEqual(fast, active);

            idleFor = TimeSpan.FromMinutes(1);
            vm.DynamicBoostTick(); // not idle long enough yet
            Assert.AreEqual(fast, active);

            idleFor = TimeSpan.FromMinutes(3);
            displayKeptOn = true;
            vm.DynamicBoostTick(); // a game or video keeps the display on: still in use
            Assert.AreEqual(fast, active);

            displayKeptOn = false;
            vm.DynamicBoostTick(); // idle: the idle plan
            Assert.IsTrue(vm.DynamicBoostIdle);
            Assert.AreEqual(saver, active);

            idleFor = TimeSpan.FromSeconds(0.2);
            vm.DynamicBoostTick(); // input again: the mode's plan
            Assert.IsFalse(vm.DynamicBoostIdle);
            Assert.AreEqual(fast, active);

            vm.ApplyPowerPlanForMode(4); // Performance has neither: Windows' plan back, Dynamic Boost off
            Assert.AreEqual(balanced, active);
            Assert.IsFalse(vm.DynamicBoostIdle);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void CoreParkingPercent_AndMinimumProcessorState_AreHeldAndRestored()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseParkPct-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.KeepAllCoresUnparked = true; // older config: read as 100%
                config.Tuning.Balanced.UnparkedCoresPercent = 25;
                config.Tuning.Balanced.MinProcessorStatePercent = 100;
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var writes = new List<(string Name, int Value)>();
            var restores = new List<string>();
            vm.PlanSettingReader = (setting, dc) => 5;
            vm.PlanSettingWriter = (setting, value) => { writes.Add((setting.Name, value)); return true; };
            vm.PlanSettingRestorer = (setting, ac, dc) => { restores.Add(setting.Name); return true; };

            Assert.AreEqual(100, vm.UnparkedCoresForModeIndex(0)); // Eco, from the old on/off setting
            Assert.AreEqual(25, vm.UnparkedCoresForModeIndex(2));  // index 2 is Balanced
            Assert.AreEqual(100, vm.MinProcessorStateForModeIndex(2));

            vm.ApplyProcessorPolicyForMode(1); // Balanced
            Assert.IsTrue(writes.Count(w => w.Name.StartsWith("Core parking") && w.Value == 25) == 2);
            Assert.IsTrue(writes.Count(w => w.Name.StartsWith("Minimum processor state") && w.Value == 100) == 2);

            vm.ApplyProcessorPolicyForMode(4); // Performance leaves both alone: Windows' values back
            Assert.HasCount(4, restores);
            Assert.IsEmpty(store.GetCurrent().Tuning.HeldPlanSettings);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void ProcessorPolicy_WritesBothCoreTypesAndRestoresWindowsValues()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySensePolicy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config =>
            {
                config.Tuning.Eco.EppPercent = 80;
                config.Tuning.Eco.CoreSchedulingPolicy = PreySense.Mode.ProcessorPolicySettings.SchedulingEfficientOnly;
                config.Tuning.Eco.KeyboardLightingOff = true;
            });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var writes = new List<(string Name, int Value)>();
            var restores = new List<(string Name, int? Ac, int? Dc)>();
            vm.PlanSettingReader = (setting, dc) => dc ? 50 : 33;
            vm.PlanSettingWriter = (setting, value) => { writes.Add((setting.Name, value)); return true; };
            vm.PlanSettingRestorer = (setting, ac, dc) => { restores.Add((setting.Name, ac, dc)); return true; };

            vm.ApplyProcessorPolicyForMode(6); // Eco
            Assert.HasCount(4, writes);
            CollectionAssert.AreEquivalent(new[] { 80, 80, 3, 3 }, writes.Select(w => w.Value).ToArray());
            Assert.HasCount(4, store.GetCurrent().Tuning.HeldPlanSettings);

            vm.ApplyProcessorPolicyForMode(6); // same values: nothing new written
            Assert.HasCount(4, writes);

            vm.ApplyProcessorPolicyForMode(4); // Performance: Windows' values back
            Assert.HasCount(4, restores);
            Assert.IsTrue(restores.All(r => r.Ac == 33 && r.Dc == 50));
            Assert.IsEmpty(store.GetCurrent().Tuning.HeldPlanSettings);

            vm.ApplyKeyboardLightingForMode(6);
            Assert.IsTrue(vm.IsModeLightingOff);
            vm.ApplyKeyboardLightingForMode(4);
            Assert.IsFalse(vm.IsModeLightingOff);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void RtxGuard_StopsServicesInGuardedModeAndStartsThemAfter()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseRtxGuard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.Eco.RtxGuard = true);
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var started = new List<string>();
            vm.RtxGuardServiceStopper = names => new List<string> { "NvContainerLocalSystem" };
            vm.RtxGuardServiceStarter = names => started.AddRange(names);
            var audio = new List<bool>();
            vm.NvidiaAudioSetter = enable => { audio.Add(enable); return true; };

            vm.ApplyRtxGuardForMode(4); // not guarded, nothing stopped: nothing to do
            Assert.IsFalse(vm.IsRtxGuardActive);
            Assert.IsEmpty(started);

            vm.ApplyRtxGuardForMode(6); // Eco: guard on
            Assert.IsTrue(vm.IsRtxGuardActive);
            CollectionAssert.AreEqual(new[] { "NvContainerLocalSystem" }, store.GetCurrent().Tuning.RtxGuardStoppedServices);
            Assert.IsTrue(store.GetCurrent().Tuning.RtxGuardDisabledAudio);

            vm.ApplyRtxGuardForMode(4); // guard off: services back
            Assert.IsFalse(vm.IsRtxGuardActive);
            CollectionAssert.AreEqual(new[] { "NvContainerLocalSystem" }, started);
            Assert.IsEmpty(store.GetCurrent().Tuning.RtxGuardStoppedServices);
            Assert.IsFalse(store.GetCurrent().Tuning.RtxGuardDisabledAudio);
            CollectionAssert.AreEqual(new[] { false, true }, audio); // off with the guard, back on after
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void AutoMoveAppsOffRtx_IsSavedPerMode()
    {
        string folder = Path.Combine(Path.GetTempPath(), "PreySenseAutoMove-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;

            Assert.AreEqual(MainViewModel.AppMoveAsk, vm.AppMoveForModeIndex(5)); // by default PreySense asks first
            vm.SetAppMoveForModeIndex(5, MainViewModel.AppMoveAuto);                // Battery Max
            Assert.AreEqual(MainViewModel.AppMoveAuto, vm.AppMoveForModeIndex(5));
            Assert.IsTrue(store.GetCurrent().Tuning.BatteryMax.AutoMoveAppsOffRtx);
            Assert.AreEqual(MainViewModel.AppMoveAsk, vm.AppMoveForModeIndex(3));  // other modes keep asking
            vm.SetAppMoveForModeIndex(3, MainViewModel.AppMoveNever);               // never move apps in this mode
            Assert.AreEqual(MainViewModel.AppMoveNever, vm.AppMoveForModeIndex(3));
            vm.SetAppMoveForModeIndex(5, MainViewModel.AppMoveAsk);
            Assert.IsNull(store.GetCurrent().Tuning.BatteryMax.AutoMoveAppsOffRtx);
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void RtxGuard_StartsTheServicesItStoppedBeforeAGpuModeSwitch()
    {
        CollectionAssert.AreEqual(new[] { "NvContainerLocalSystem", "NVDisplay.ContainerLocalSystem" },
            MainViewModel.ServicesToStartForSwitch(new[] { "NvContainerLocalSystem" }));
        CollectionAssert.AreEqual(new[] { "NVDisplay.ContainerLocalSystem" }, MainViewModel.ServicesToStartForSwitch(null));

        string folder = Path.Combine(Path.GetTempPath(), "PreySenseRtxGuardSwitch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ConfigurationService(Path.Combine(folder, "preysense.json"));
            store.Update(config => config.Tuning.RtxGuardStoppedServices = new() { "NvContainerLocalSystem" });
            var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            vm.TuningConfigurationStore = store;
            var started = new List<string>();
            // Only the stopped one actually needs starting (the Display Container is already running).
            vm.GuardServiceStartAndWait = (name, _) => { started.Add(name); return name == "NvContainerLocalSystem"; };

            Assert.IsTrue(vm.ResumeNvidiaDisplayServiceForSwitch());
            CollectionAssert.AreEqual(new[] { "NvContainerLocalSystem", "NVDisplay.ContainerLocalSystem" }, started);
            Assert.IsEmpty(store.GetCurrent().Tuning.RtxGuardStoppedServices); // running again: no longer listed
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void RtxGuard_ParsesCountersAndPicksOnlyUserApps()
    {
        Assert.IsTrue(PreySense.Gpu.RtxGuard.TryParseCounterInstance(
            "pid_1234_luid_0x00000000_0x0000D1F2_phys_0_eng_0_engtype_3D", out int pid, out string luid));
        Assert.AreEqual(1234, pid);
        Assert.AreEqual("0x00000000_0x0000D1F2", luid);
        Assert.IsTrue(PreySense.Gpu.RtxGuard.TryParseCounterInstance("pid_8_luid_0x00000001_0x00000002_phys_0", out _, out luid));
        Assert.AreEqual("0x00000001_0x00000002", luid);
        Assert.IsFalse(PreySense.Gpu.RtxGuard.TryParseCounterInstance("luid_0x0_0x1_phys_0", out _, out _));
        Assert.AreEqual("0x00000001_0x0000D1F2", PreySense.Gpu.RtxGuard.FormatLuid((1L << 32) | 0xD1F2));

        const string win = @"C:\Windows\";
        Assert.IsTrue(MainViewModel.IsMovableApp(@"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Windows\System32\dwm.exe", win));
        // Windows' own apps move too; the pieces the desktop runs on don't.
        Assert.IsTrue(MainViewModel.IsMovableApp(@"C:\Windows\System32\Taskmgr.exe", win));
        Assert.IsTrue(MainViewModel.IsMovableApp("windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel", win));
        Assert.IsTrue(MainViewModel.IsMovableApp("Microsoft.Windows.Photos_8wekyb3d8bbwe!App", win));
        Assert.IsTrue(MainViewModel.IsMovableApp("MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy!Widgets", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Windows\explorer.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Windows\System32\svchost.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Windows\System32\ApplicationFrameHost.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Windows\SystemApps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\StartMenuExperienceHost.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Windows\System32\DriverStore\FileRepository\nv.inf_amd64\Display.NvContainer\NVDisplay.Container.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp("Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy!App", win));
        Assert.IsFalse(MainViewModel.IsMovableApp("Microsoft.LockApp_cw5n1h2txyewy!WindowsDefaultLockScreen", win));
        Assert.AreEqual("Settings", MainViewModel.ShortAppName("windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel"));
        Assert.AreEqual(@"C:\Program Files (x86)\Steam\", MainViewModel.InstallFolderFor(@"C:\Program Files (x86)\Steam\steam.exe"));
        Assert.IsTrue(@"C:\Program Files (x86)\Steam\bin\cef\cef.win7x64\steamwebhelper.exe"
            .StartsWith(MainViewModel.InstallFolderFor(@"C:\Program Files (x86)\Steam\steam.exe")!, StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(MainViewModel.InstallFolderFor(@"C:\Program Files\tool.exe"));
        Assert.IsNull(MainViewModel.InstallFolderFor(@"C:\tool.exe"));
        Assert.IsNull(MainViewModel.InstallFolderFor(@"C:\Users\giuli\tool.exe"));
        Assert.IsNull(MainViewModel.InstallFolderFor(@"C:\Users\giuli\Downloads\setup.exe"));
        Assert.IsNull(MainViewModel.InstallFolderFor(@"C:\Users\giuli\AppData\Local\Programs\app.exe"));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Program Files\NVIDIA Corporation\NVIDIA app\CEF\NVIDIA Overlay.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Users\x\Desktop\PreySense\PreySense.exe", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(null, win));
        // Store apps are moved under their app ID (their WindowsApps folder changes with each update).
        Assert.IsTrue(MainViewModel.IsMovableApp("Microsoft.YourPhone_8wekyb3d8bbwe!App", win));
        Assert.IsFalse(MainViewModel.IsMovableApp("NVIDIACorp.NVIDIAControlPanel_56jybvy8sckqj!NVIDIACorp.NVIDIAControlPanel", win));
        Assert.IsFalse(MainViewModel.IsMovableApp("MicrosoftWindows.Client.CBS_cw5n1h2txyewy!App", win));
        Assert.IsFalse(MainViewModel.IsMovableApp(@"C:\Program Files\WindowsApps\Microsoft.YourPhone_1.0_x64__8wekyb3d8bbwe\PhoneExperienceHost.exe", win));
        Assert.IsTrue(PreySense.Gpu.RtxGuard.IsPackagedAppId("Microsoft.YourPhone_8wekyb3d8bbwe!App"));
        Assert.IsFalse(PreySense.Gpu.RtxGuard.IsPackagedAppId(@"C:\Program Files (x86)\Steam\steam.exe"));
        Assert.IsFalse(PreySense.Gpu.RtxGuard.IsPackagedAppId("Global\\name"));
        Assert.AreEqual("YourPhone", MainViewModel.ShortAppName("Microsoft.YourPhone_8wekyb3d8bbwe!App"));
        Assert.AreEqual("steam", MainViewModel.ShortAppName(@"C:\Program Files (x86)\Steam\steam.exe"));
        Assert.IsNull(MainViewModel.InstallFolderFor("Microsoft.YourPhone_8wekyb3d8bbwe!App"));
        Assert.IsTrue(MainViewModel.IsWindowsGpuHolder("dwm"));
        Assert.IsTrue(MainViewModel.IsWindowsGpuHolder("csrss"));
        Assert.IsFalse(MainViewModel.IsWindowsGpuHolder("brave"));

        // Programs on the wrong GPU that can't be restarted from PreySense are named instead.
        Assert.AreEqual("PhoneExperienceHost", MainViewModel.ByHandName(
            @"C:\Program Files\WindowsApps\Microsoft.YourPhone_1.0_x64\PhoneExperienceHost.exe", "PhoneExperienceHost", toRtx: false));
        Assert.IsNotNull(MainViewModel.ByHandName(@"C:\Windows\explorer.exe", "explorer", toRtx: true));
        Assert.IsNull(MainViewModel.ByHandName(@"C:\Windows\explorer.exe", "explorer", toRtx: false));
        Assert.IsNull(MainViewModel.ByHandName(@"C:\Windows\System32\dwm.exe", "dwm", toRtx: true));
        Assert.IsNull(MainViewModel.ByHandName(null, "", toRtx: true));

        // Apps always follow the screen onto the RTX without a prompt; Explorer is restarted like Task Manager does.
        Assert.IsFalse(MainViewModel.AskBeforeMovingApps(toRtx: true, autoMoveOffRtx: false));
        Assert.IsTrue(MainViewModel.AskBeforeMovingApps(toRtx: false, autoMoveOffRtx: false));
        Assert.IsFalse(MainViewModel.AskBeforeMovingApps(toRtx: false, autoMoveOffRtx: true));
        Assert.IsTrue(MainViewModel.IsShellExplorer(@"C:\Windows\explorer.exe", win));
        Assert.IsFalse(MainViewModel.IsShellExplorer(@"C:\Windows\System32\Taskmgr.exe", win));
        Assert.IsFalse(MainViewModel.IsShellExplorer(null, win));

        // An app restarted automatically isn't restarted again for a few minutes; the startup sweep runs at 15 s.
        var at = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        Assert.IsTrue(MainViewModel.WithinRestartCooldown(at, at.AddSeconds(25)));
        Assert.IsFalse(MainViewModel.WithinRestartCooldown(at, at + MainViewModel.RestartCooldown));
        Assert.IsFalse(MainViewModel.WithinRestartCooldown(at, at.AddSeconds(-5)), "Clock went back: not recent.");
        Assert.AreEqual(TimeSpan.FromSeconds(15), MainViewModel.StartupSweepDelay);
        // Checking after a switch goes on until nothing is left to restart, but at least 30 s and at most 3 minutes.
        Assert.IsFalse(MainViewModel.SweepDone(restarted: 0, TimeSpan.FromSeconds(5)), "Too early: apps may still be moving.");
        Assert.IsFalse(MainViewModel.SweepDone(restarted: 1, TimeSpan.FromSeconds(40)), "Something was restarted: check again.");
        Assert.IsTrue(MainViewModel.SweepDone(restarted: 0, MainViewModel.SweepMinWatch));
        Assert.IsTrue(MainViewModel.SweepMinWatch < MainViewModel.SweepTimeLimit);
        Assert.IsTrue(MainViewModel.SweepInterval < MainViewModel.SweepMinWatch);
        Assert.AreEqual(2, MainViewModel.MaxRestartsPerSweep);

        // PreySense's Dynamic Lighting controls: effect list order, which effects take a color or a speed, and colors
        // stored the way Settings stores them (0xAABBGGRR).
        Assert.AreEqual(5, MainViewModel.WindowsLightingEffectIndex((int)PreySense.Rgb.WindowsLightingEffect.Gradient));
        Assert.AreEqual(3, MainViewModel.WindowsLightingEffectIndex((int)PreySense.Rgb.WindowsLightingEffect.Wave));
        Assert.AreEqual(0, MainViewModel.WindowsLightingEffectIndex(3), "Unknown effect: Solid.");
        Assert.IsTrue(MainViewModel.WindowsLightingEffectUsesColor(PreySense.Rgb.WindowsLightingEffect.Breathing));
        Assert.IsFalse(MainViewModel.WindowsLightingEffectUsesColor(PreySense.Rgb.WindowsLightingEffect.Rainbow));
        Assert.IsTrue(MainViewModel.WindowsLightingEffectMoves(PreySense.Rgb.WindowsLightingEffect.Wheel));
        Assert.IsFalse(MainViewModel.WindowsLightingEffectMoves(PreySense.Rgb.WindowsLightingEffect.Gradient));
        var abgrColor = System.Drawing.Color.FromArgb(0x12, 0x34, 0x56);
        Assert.AreEqual(abgrColor.ToArgb(), PreySense.Rgb.WindowsDynamicLightingState.FromAbgr(PreySense.Rgb.WindowsDynamicLightingState.ToAbgr(abgrColor)).ToArgb());
        Assert.AreEqual(unchecked((int)0xFF563412), PreySense.Rgb.WindowsDynamicLightingState.ToAbgr(abgrColor));

        // Content-based brightness is re-sent by passing through Off (or the next option when Off is the choice).
        Assert.AreEqual(0, PreySense.Helpers.ContentBrightness.OtherOptionIndex(3, 2));
        Assert.AreEqual(1, PreySense.Helpers.ContentBrightness.OtherOptionIndex(3, 0));
        Assert.AreEqual(-1, PreySense.Helpers.ContentBrightness.OtherOptionIndex(1, 0));

        // Chromium-based apps get only their graphics process ended, once per round of checks, before a restart.
        Assert.IsTrue(MainViewModel.IsChromiumGpuProcess("\"C:\\Brave\\brave.exe\" --type=gpu-process --field-trial-handle=1"));
        Assert.IsFalse(MainViewModel.IsChromiumGpuProcess("\"C:\\Brave\\brave.exe\" --type=renderer"));
        Assert.IsFalse(MainViewModel.IsChromiumGpuProcess(null));
        Assert.IsTrue(MainViewModel.ShouldResetGpuProcess(true, false));
        Assert.IsFalse(MainViewModel.ShouldResetGpuProcess(true, true), "Tried already: restart as before.");
        Assert.IsFalse(MainViewModel.ShouldResetGpuProcess(false, false), "Not Chromium-based.");

        // After a GPU switch, dwm still on the old GPU is restarted once; not outside a switch, not twice.
        Assert.IsTrue(MainViewModel.ShouldRestartDwmAfterSwitch(true, true, false));
        Assert.IsFalse(MainViewModel.ShouldRestartDwmAfterSwitch(false, true, false), "Not after a switch.");
        Assert.IsFalse(MainViewModel.ShouldRestartDwmAfterSwitch(true, false, false), "dwm already moved.");
        Assert.IsFalse(MainViewModel.ShouldRestartDwmAfterSwitch(true, true, true), "Already restarted.");

        // dwm is restarted only when it and other parts of Windows are all that hold the RTX.
        Assert.IsTrue(MainViewModel.ShouldRestartDwm(new[] { "dwm", "csrss", "explorer", "process 4" }));
        Assert.IsFalse(MainViewModel.ShouldRestartDwm(new[] { "dwm", "brave" }), "An app still holds it.");
        Assert.IsFalse(MainViewModel.ShouldRestartDwm(new[] { "csrss" }), "dwm doesn't hold it.");

        // Clicking Battery Max doesn't make it the mode for unplugging; other modes are remembered.
        Assert.IsFalse(MainViewModel.ShouldRememberAsSourceMode(PreySense.Mode.ProfileManager.BatteryMax));
        Assert.IsTrue(MainViewModel.ShouldRememberAsSourceMode(0x06));

        // Power plan values from before PreySense's are saved one per line and read back the same.
        var setting = PreySense.Mode.CpuMaxProcessorState.PerformanceCores;
        var scheme = Guid.NewGuid();
        string line = PreySense.Mode.PowerPlanGuard.FormatOriginal("plan", scheme, setting, 100, null);
        Assert.IsTrue(PreySense.Mode.PowerPlanGuard.TryParseOriginal(line, out string kind, out Guid readScheme,
            out var readSetting, out uint? readAc, out uint? readDc));
        Assert.AreEqual("plan", kind);
        Assert.AreEqual(scheme, readScheme);
        Assert.AreEqual(setting, readSetting);
        Assert.AreEqual(100u, readAc);
        Assert.IsNull(readDc);
        Assert.IsFalse(PreySense.Mode.PowerPlanGuard.TryParseOriginal("junk|1|2", out _, out _, out _, out _, out _));

        // The startup repair runs once: only with no marker, or one from an older repair.
        Assert.IsTrue(PreySense.Mode.PowerPlanGuard.ShouldRepairLeftovers(null));
        Assert.IsTrue(PreySense.Mode.PowerPlanGuard.ShouldRepairLeftovers("0"));
        Assert.IsTrue(PreySense.Mode.PowerPlanGuard.ShouldRepairLeftovers("junk"));
        Assert.IsFalse(PreySense.Mode.PowerPlanGuard.ShouldRepairLeftovers(PreySense.Mode.PowerPlanGuard.LeftoverRepairVersion + " \r\n"));

        // The startup repair covers the CPU settings battery modes hold (caps, scheduling, parking), not boost mode.
        var managed = PreySense.Mode.PowerPlanGuard.ManagedCpuSettings;
        CollectionAssert.Contains(managed, PreySense.Mode.CpuMaxProcessorState.PerformanceCores);
        CollectionAssert.Contains(managed, PreySense.Mode.ProcessorPolicySettings.LongThreadScheduling);
        CollectionAssert.Contains(managed, PreySense.Mode.ProcessorPolicySettings.MaxUnparkedCoresPerformance);
        CollectionAssert.Contains(managed, PreySense.Mode.CpuFrequencyCap.Settings[0]);
        CollectionAssert.DoesNotContain(managed, PreySense.Mode.ProcessorPolicySettings.BoostMode);

        // Drawing mostly on Intel: Explorer (98 MB Intel, 35 MB RTX) and Claude count; Brave (20 MB Intel for video,
        // 960 MB RTX) and a process with only a few MB on Intel don't.
        const ulong mb = 1024 * 1024;
        var nvidiaLuids = new HashSet<string> { "rtx" };
        CollectionAssert.AreEqual(new[] { 1, 2 }, MainViewModel.DrawingMostlyOnIntel(new[]
        {
            (1, "intel", 98 * mb), (1, "rtx", 35 * mb),
            (2, "intel", 118 * mb),
            (3, "intel", 20 * mb), (3, "rtx", 960 * mb),
            (4, "intel", 5 * mb),
        }, nvidiaLuids));
    }

    [TestMethod]
    public void Updater_ParsesForkTagsAndComparesBuilds()
    {
        Assert.AreEqual((new Version(3, 1, 3), 7), PreySense.Frontend.Services.ForkUpdateService.ParseTag("igpu-3.1.3-7"));
        Assert.IsNull(PreySense.Frontend.Services.ForkUpdateService.ParseTag("v3.1.4"));
        Assert.IsNull(PreySense.Frontend.Services.ForkUpdateService.ParseTag("igpu-3.1.3"));

        var release = new PreySense.Frontend.Services.ForkRelease("igpu-3.1.3-9", new Version(3, 1, 3), 9,
            "https://github.com/x", "https://github.com/x/PreySense.exe", new string('a', 64), 0);
        Assert.IsTrue(PreySense.Frontend.Services.ForkUpdateService.IsNewer(release, new Version(3, 1, 3), 8));
        Assert.IsFalse(PreySense.Frontend.Services.ForkUpdateService.IsNewer(release, new Version(3, 1, 3), 9));
        Assert.IsFalse(PreySense.Frontend.Services.ForkUpdateService.IsNewer(release, new Version(3, 1, 4), 1));
        Assert.IsTrue(PreySense.Frontend.Services.ForkUpdateService.IsNewer(release, new Version(3, 1, 2), 50));
    }

    [TestMethod]
    public void Updater_RequiresGitHubAssetWithSha256Digest()
    {
        string sha = new string('b', 64);
        string good = $$"""
            {"tag_name":"igpu-3.1.4-12","html_url":"https://github.com/HoodNewsSanaa/PreySensePro/releases/tag/igpu-3.1.4-12",
             "assets":[{"name":"PreySense.exe","size":2885124,
               "browser_download_url":"https://github.com/HoodNewsSanaa/PreySensePro/releases/download/igpu-3.1.4-12/PreySense.exe",
               "digest":"sha256:{{sha}}"}]}
            """;
        var release = PreySense.Frontend.Services.ForkUpdateService.ParseRelease(good);
        Assert.IsNotNull(release);
        Assert.AreEqual(12, release.Build);
        Assert.AreEqual(sha, release.Sha256);

        Assert.IsNull(PreySense.Frontend.Services.ForkUpdateService.ParseRelease(good.Replace("sha256:" + sha, "md5:abc")));
        Assert.IsNull(PreySense.Frontend.Services.ForkUpdateService.ParseRelease(good.Replace("https://github.com/HoodNewsSanaa/PreySensePro/releases/download", "http://evil.example")));
        Assert.IsNull(PreySense.Frontend.Services.ForkUpdateService.ParseRelease(good.Replace("igpu-3.1.4-12\",\"html", "v3.1.4\",\"html")));
    }
}
