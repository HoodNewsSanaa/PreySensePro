using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using PreySense.Core.Configuration;
using PreySense.Frontend.ViewModels;
using PreySense.Mode;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
public class BatteryMaxPowerTuningTests
{
    [TestMethod]
    public void NewConfig_HasBatteryMaxRecommendedDefaults()
    {
        var config = new PreySenseConfig { SchemaVersion = PreySenseConfig.CurrentSchemaVersion };
        var batteryMax = config.Tuning.BatteryMax;

        Assert.IsTrue(batteryMax.ApplyCpuProcessorPolicy);
        Assert.AreEqual(80, batteryMax.CpuEnergyPerformancePreferencePercent);
        Assert.AreEqual(0, batteryMax.CpuMinProcessorStatePercent);
        Assert.IsTrue(batteryMax.ApplyCoreParking);
        Assert.AreEqual(0, batteryMax.CpuMinUnparkedCoresPercent);
        Assert.AreEqual(100, batteryMax.CpuMaxUnparkedCoresPercent);
        Assert.AreEqual(true, batteryMax.CpuParkEagerly);
        Assert.AreEqual(WindowsProcessorPolicy.SchedulingPreferECores, batteryMax.CpuCoreScheduling);
        Assert.AreEqual(true, batteryMax.CpuHeteroParking);
        Assert.IsTrue(batteryMax.ApplyProcessTuning);
        Assert.IsTrue(batteryMax.ProcessEfficiencyMode);
        Assert.IsTrue(batteryMax.ProcessLowerPriority);
        Assert.IsTrue(batteryMax.ProcessPreferECores);
        Assert.IsTrue(batteryMax.ProcessClosePhoneLink);
        Assert.IsTrue(batteryMax.ProcessCloseAcerAico);
        Assert.IsTrue(batteryMax.ProcessStopAcerServices);
        CollectionAssert.AreEquivalent(BackgroundProcessCloser.WidgetProcesses.ToList(), batteryMax.ProcessClosedApps!.ToList());
        CollectionAssert.AreEquivalent(BackgroundProcessCloser.BatteryMaxUnusedServices.ToList(), batteryMax.ProcessClosedServices!.ToList());
        Assert.IsTrue(batteryMax.ApplyWindowsExtras);
        Assert.IsTrue(batteryMax.WindowsExtraEdgeBackgroundOff);
        Assert.IsTrue(batteryMax.WindowsExtraGameDvrOff);
        Assert.IsTrue(batteryMax.WindowsExtraDynamicLightingOff);
        Assert.IsTrue(batteryMax.WindowsExtraMmcReserveLow);

        // Other modes stay untouched.
        Assert.IsFalse(config.Tuning.Eco.ApplyProcessTuning);
        Assert.IsFalse(config.Tuning.Balanced.ApplyWindowsExtras);
        Assert.IsFalse(config.Tuning.Balanced.ProcessClosePhoneLink);
        Assert.IsFalse(config.Tuning.Balanced.ProcessCloseAcerAico);
        Assert.IsFalse(config.Tuning.Balanced.ProcessStopAcerServices);
        Assert.IsNull(config.Tuning.Balanced.CpuEnergyPerformancePreferencePercent);
    }

    [TestMethod]
    public void ExistingConfig_MigratesBatteryMaxDefaultsOnce_KeepingUserPolicyChoices()
    {
        string dir = Path.Combine(Path.GetTempPath(), "PreySenseTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "preysense.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "SchemaVersion": 4,
                  "Tuning": {
                    "BatteryMax": {
                      "ApplyCpuProcessorPolicy": true,
                      "CpuPCoreMaxFrequencyMhz": 4200,
                      "ProcessEfficiencyMode": false
                    }
                  }
                }
                """);

            using (var service = new ConfigurationService(path))
            {
                var batteryMax = service.GetCurrent().Tuning.BatteryMax;
                Assert.AreEqual(4200, batteryMax.CpuPCoreMaxFrequencyMhz, "Existing frequency cap kept.");
                Assert.AreEqual(80, batteryMax.CpuEnergyPerformancePreferencePercent, "EPP default added.");
                Assert.AreEqual(0, batteryMax.CpuMinProcessorStatePercent);
                Assert.AreEqual(true, batteryMax.CpuHeteroParking);
                Assert.IsTrue(batteryMax.ApplyCoreParking);
                Assert.IsTrue(batteryMax.ApplyProcessTuning);
                Assert.IsTrue(batteryMax.ProcessClosePhoneLink);
                Assert.IsTrue(batteryMax.ProcessCloseAcerAico);
                Assert.IsTrue(batteryMax.ProcessStopAcerServices);
                Assert.IsTrue(batteryMax.WindowsExtraEdgeBackgroundOff);
                CollectionAssert.Contains(batteryMax.ProcessClosedApps!.ToList(), "WidgetBoard");
                CollectionAssert.Contains(batteryMax.ProcessClosedApps!.ToList(), "WidgetService");
                CollectionAssert.Contains(batteryMax.ProcessClosedApps!.ToList(), "MicrosoftStartFeedProvider");
                CollectionAssert.Contains(batteryMax.ProcessClosedServices!.ToList(), "DSAService");
                CollectionAssert.Contains(batteryMax.ProcessClosedServices!.ToList(), "XtuService");
                CollectionAssert.Contains(batteryMax.ProcessClosedServices!.ToList(), "Killer Analytics Service");
                CollectionAssert.Contains(batteryMax.ProcessClosedServices!.ToList(), "Futuremark SystemInfo Service");
                Assert.AreEqual(7, service.GetCurrent().Tuning.BatteryMaxDefaultsVersion);

                // The user turns the process tuning, the keep-closed rules and one extra off; the next start must keep that.
                service.Update(cfg =>
                {
                    cfg.Tuning.BatteryMax.ApplyProcessTuning = false;
                    cfg.Tuning.BatteryMax.ProcessClosePhoneLink = false;
                    cfg.Tuning.BatteryMax.ProcessCloseAcerAico = false;
                    cfg.Tuning.BatteryMax.ProcessStopAcerServices = false;
                    cfg.Tuning.BatteryMax.WindowsExtraMmcReserveLow = false;
                    cfg.Tuning.BatteryMax.CpuEnergyPerformancePreferencePercent = 60;
                });
            }

            using (var reloaded = new ConfigurationService(path))
            {
                var batteryMax = reloaded.GetCurrent().Tuning.BatteryMax;
                Assert.IsFalse(batteryMax.ApplyProcessTuning, "Migration must run only once.");
                Assert.IsFalse(batteryMax.ProcessClosePhoneLink);
                Assert.IsFalse(batteryMax.ProcessCloseAcerAico);
                Assert.IsFalse(batteryMax.ProcessStopAcerServices);
                Assert.IsFalse(batteryMax.WindowsExtraMmcReserveLow);
                Assert.AreEqual(60, batteryMax.CpuEnergyPerformancePreferencePercent);
                Assert.AreEqual(7, reloaded.GetCurrent().Tuning.BatteryMaxDefaultsVersion);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Version1Config_MigratesOnlyTheNewKeepClosedDefaults()
    {
        string dir = Path.Combine(Path.GetTempPath(), "PreySenseTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "preysense.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "SchemaVersion": 4,
                  "Tuning": {
                    "BatteryMaxDefaultsVersion": 1,
                    "BatteryMax": {
                      "ApplyProcessTuning": false,
                      "ProcessEfficiencyMode": false,
                      "ProcessLowerPriority": false,
                      "ProcessPreferECores": false,
                      "CpuEnergyPerformancePreferencePercent": 60
                    }
                  }
                }
                """);

            using (var service = new ConfigurationService(path))
            {
                var batteryMax = service.GetCurrent().Tuning.BatteryMax;
                Assert.IsFalse(batteryMax.ApplyProcessTuning, "The user's v1 choice is kept.");
                Assert.AreEqual(60, batteryMax.CpuEnergyPerformancePreferencePercent);
                Assert.IsTrue(batteryMax.ProcessClosePhoneLink);
                Assert.IsTrue(batteryMax.ProcessCloseAcerAico);
                Assert.IsTrue(batteryMax.ProcessStopAcerServices);
                CollectionAssert.Contains(batteryMax.ProcessClosedApps!.ToList(), "WidgetBoard");
                CollectionAssert.Contains(batteryMax.ProcessClosedServices!.ToList(), "XtuService");
                Assert.AreEqual(7, service.GetCurrent().Tuning.BatteryMaxDefaultsVersion);
            }

            using (var reloaded = new ConfigurationService(path))
            {
                var batteryMax = reloaded.GetCurrent().Tuning.BatteryMax;
                Assert.IsFalse(batteryMax.ApplyProcessTuning);
                Assert.AreEqual(60, batteryMax.CpuEnergyPerformancePreferencePercent);
                Assert.IsTrue(batteryMax.ProcessClosePhoneLink);
                Assert.IsTrue(batteryMax.ProcessCloseAcerAico);
                Assert.IsTrue(batteryMax.ProcessStopAcerServices);
                CollectionAssert.Contains(batteryMax.ProcessClosedApps!.ToList(), "WidgetBoard");
                CollectionAssert.Contains(batteryMax.ProcessClosedServices!.ToList(), "XtuService");
                Assert.AreEqual(7, reloaded.GetCurrent().Tuning.BatteryMaxDefaultsVersion);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void ProcessTuner_Rules_ThrottleEverythingExceptWhatIsDrawnOnTop()
    {
        // pid -> parent: 100 is the process owning the foreground window, 101 its helper/background tab,
        // 200 PreySense, 201 its helper, 300 a regular windowless background app,
        // 400 a background app that has a visible (minimized/behind) window,
        // 500 a Store app process hosted by the foreground ApplicationFrameHost, 600 a background service (session 0).
        var parents = new Dictionary<int, int>
        {
            [100] = 1, [101] = 100, [200] = 1, [201] = 200, [300] = 1, [400] = 1, [500] = 1, [600] = 1,
        };
        const int session = 1;
        const int self = 200;
        var active = ProcessTuner.BuildActivePids(100, new[] { 500 });

        Assert.IsTrue(active.Contains(100), "Foreground window process is drawn on top.");
        Assert.IsTrue(active.Contains(500), "Store app hosted by the foreground frame is drawn on top.");
        Assert.IsFalse(active.Contains(101), "A helper or background tab process is not drawn on top itself.");
        Assert.IsFalse(active.Contains(400), "A visible window behind the foreground app is not drawn on top.");

        Assert.IsTrue(ProcessTuner.ShouldTune(300, "updater", session, session, active, parents, self), "Windowless background app.");
        Assert.IsTrue(ProcessTuner.ShouldTune(400, "browser", session, session, active, parents, self), "Background app with a visible window.");
        Assert.IsTrue(ProcessTuner.ShouldTune(101, "browser-renderer", session, session, active, parents, self), "Background tab/helper of the foreground app.");
        Assert.IsTrue(ProcessTuner.ShouldTune(600, "AcerCCAgent", 0, session, active, parents, self), "Background service in session 0.");
        Assert.IsFalse(ProcessTuner.ShouldTune(100, "browser", session, session, active, parents, self), "Foreground window process.");
        Assert.IsFalse(ProcessTuner.ShouldTune(500, "photos", session, session, active, parents, self), "Store app hosted by foreground.");
        Assert.IsFalse(ProcessTuner.ShouldTune(201, "helper", session, session, active, parents, self), "Child of PreySense.");
        Assert.IsFalse(ProcessTuner.ShouldTune(300, "updater", 2, session, active, parents, self), "Another interactive session.");
        Assert.IsFalse(ProcessTuner.ShouldTune(300, "dwm", session, session, active, parents, self), "Protected Windows process.");
        Assert.IsFalse(ProcessTuner.ShouldTune(600, "NVDisplay.Container", 0, session, active, parents, self), "Protected display service.");
        Assert.IsFalse(ProcessTuner.ShouldTune(300, "PreySense", session, session, active, parents, self), "PreySense itself.");
        Assert.IsFalse(ProcessTuner.ShouldTune(self, "PreySense", session, session, active, parents, self));
    }

    [TestMethod]
    public void Validation_RejectsOutOfRangeNewValues()
    {
        static PreySenseConfig Config() => new() { SchemaVersion = PreySenseConfig.CurrentSchemaVersion };

        var epp = Config();
        epp.Tuning.Eco.CpuEnergyPerformancePreferencePercent = 101;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ConfigurationService.Validate(epp));

        var minState = Config();
        minState.Tuning.Eco.CpuMinProcessorStatePercent = -1;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ConfigurationService.Validate(minState));

        var ok = Config();
        ok.Tuning.Eco.CpuEnergyPerformancePreferencePercent = 100;
        ok.Tuning.Eco.CpuMinProcessorStatePercent = 0;
        ConfigurationService.Validate(ok);
    }

    [TestMethod]
    public void BuildProcessorPolicyRequest_MapsNewFieldsAndRespectsSwitches()
    {
        var profile = new ModeTuningConfig
        {
            ApplyCpuProcessorPolicy = true,
            CpuEnergyPerformancePreferencePercent = 80,
            CpuMinProcessorStatePercent = 0,
            ApplyCoreParking = true,
            CpuHeteroParking = true,
            CpuMinUnparkedCoresPercent = 0,
            CpuMaxUnparkedCoresPercent = 100,
            CpuParkEagerly = true,
            CpuCoreScheduling = WindowsProcessorPolicy.SchedulingPreferECores,
        };
        var request = MainViewModel.BuildProcessorPolicyRequest(profile);
        Assert.IsTrue(request.ApplyEnabled);
        Assert.AreEqual(80, request.EnergyPerformancePreferencePercent);
        Assert.AreEqual(0, request.MinProcessorStatePercent);
        Assert.IsTrue(request.UseHeteroParking);
        Assert.AreEqual(WindowsProcessorPolicy.SchedulingPreferECores, request.CoreScheduling);

        var disabled = new ModeTuningConfig
        {
            ApplyCpuProcessorPolicy = false,
            CpuEnergyPerformancePreferencePercent = 80,
            CpuMinProcessorStatePercent = 0,
            ApplyCoreParking = false,
            CpuHeteroParking = true,
        };
        var off = MainViewModel.BuildProcessorPolicyRequest(disabled);
        Assert.IsNull(off.EnergyPerformancePreferencePercent);
        Assert.IsNull(off.MinProcessorStatePercent);
        Assert.IsFalse(off.UseHeteroParking);
    }

    [TestMethod]
    public void ProcessTuningSettingsFor_MapsSwitches()
    {
        var on = MainViewModel.ProcessTuningSettingsFor(new ModeTuningConfig
        {
            ApplyProcessTuning = true,
            ProcessEfficiencyMode = true,
            ProcessLowerPriority = true,
            ProcessPreferECores = true,
        });
        Assert.AreEqual(new ProcessTuningSettings(true, true, true), on);
        Assert.AreEqual(default, MainViewModel.ProcessTuningSettingsFor(new ModeTuningConfig
        {
            ApplyProcessTuning = false,
            ProcessEfficiencyMode = true,
        }));
    }

    [TestMethod]
    public void ProcessTuner_ECoreMask_UsesEfficiencyClass0()
    {
        // 275HX layout: 8 P-cores (class 1, logical 0-7) and 16 E-cores (class 0, logical 8-23).
        var classes = new Dictionary<int, byte>();
        for (int i = 0; i < 8; i++) classes[i] = 1;
        for (int i = 8; i < 24; i++) classes[i] = 0;

        ulong? mask = ProcessTuner.BuildECoreMask(classes);
        Assert.AreEqual(0x00FFFF00UL, mask);

        Assert.IsNull(ProcessTuner.BuildECoreMask(null));
        Assert.IsNull(ProcessTuner.BuildECoreMask(new Dictionary<int, byte> { [0] = 1, [1] = 1 }), "No E-cores.");
        Assert.IsNull(ProcessTuner.BuildECoreMask(new Dictionary<int, byte> { [0] = 0, [1] = 0 }), "All cores are the same class.");
        Assert.IsNull(ProcessTuner.BuildECoreMask(new Dictionary<int, byte> { [64] = 0, [0] = 1 }), "Beyond processor group 0.");
    }

    [TestMethod]
    public void BackgroundProcessCloser_BuildProcessesAndServices_RespectSwitchesAndNormalizeCustomLists()
    {
        var batteryMax = TuningConfig.CreateDefaultBatteryMax();
        var processes = BackgroundProcessCloser.BuildProcesses(batteryMax);
        foreach (string expected in BackgroundProcessCloser.PhoneLinkProcesses)
            CollectionAssert.Contains(processes.ToList(), expected);
        foreach (string expected in BackgroundProcessCloser.AcerAicoProcesses)
            CollectionAssert.Contains(processes.ToList(), expected);
        foreach (string expected in BackgroundProcessCloser.WidgetProcesses)
            CollectionAssert.Contains(processes.ToList(), expected);
        var expectedServices = BackgroundProcessCloser.AcerAicoServices
            .Concat(BackgroundProcessCloser.BatteryMaxUnusedServices).ToList();
        CollectionAssert.AreEquivalent(expectedServices, BackgroundProcessCloser.BuildServices(batteryMax).ToList());

        var off = new ModeTuningConfig
        {
            ApplyProcessTuning = false,
            ProcessClosePhoneLink = true,
            ProcessCloseAcerAico = true,
            ProcessClosedApps = new List<string> { "steam.exe" },
            ProcessClosedServices = new List<string> { "AICO_svc" },
        };
        Assert.AreEqual(0, BackgroundProcessCloser.BuildProcesses(off).Count);
        Assert.AreEqual(0, BackgroundProcessCloser.BuildServices(off).Count);

        var custom = new ModeTuningConfig
        {
            ApplyProcessTuning = true,
            ProcessClosePhoneLink = true,
            ProcessClosedApps = new List<string> { " Steam.EXE ", "explorer.exe", "svchost", "", "steam" },
            ProcessClosedServices = new List<string> { " AICO_svc ", "RpcSs", "bad/name", "AICO_svc" },
        };
        var customProcesses = BackgroundProcessCloser.BuildProcesses(custom);
        CollectionAssert.AreEquivalent(
            new[] { "PhoneExperienceHost", "CrossDeviceService", "CrossDeviceResume", "YourPhoneAppProxyHost", "Steam" },
            customProcesses.ToList());
        CollectionAssert.AreEquivalent(new[] { "AICO_svc" }, BackgroundProcessCloser.BuildServices(custom).ToList());

        var acerOnly = new ModeTuningConfig { ApplyProcessTuning = true, ProcessCloseAcerAico = true };
        CollectionAssert.AreEquivalent(BackgroundProcessCloser.AcerAicoProcesses.ToList(),
            BackgroundProcessCloser.BuildProcesses(acerOnly).ToList());
        CollectionAssert.AreEquivalent(BackgroundProcessCloser.AcerAicoServices.ToList(),
            BackgroundProcessCloser.BuildServices(acerOnly).ToList());
    }

    [TestMethod]
    public void Configuration_Validation_NormalizesKeepClosedLists()
    {
        var config = new PreySenseConfig { SchemaVersion = PreySenseConfig.CurrentSchemaVersion };
        config.Tuning.Eco.ProcessClosedApps = new List<string> { " steam.EXE ", "explorer", "svchost", "", "steam" };
        config.Tuning.Eco.ProcessClosedServices = new List<string> { " AICO_svc ", "RpcSs", "bad/name", "AICO_svc" };

        ConfigurationService.Validate(config);

        CollectionAssert.AreEquivalent(new[] { "steam" }, config.Tuning.Eco.ProcessClosedApps!);
        CollectionAssert.AreEquivalent(new[] { "AICO_svc" }, config.Tuning.Eco.ProcessClosedServices!);
    }

    [TestMethod]
    public void ModeTuningConfig_Clone_CopiesKeepClosedListsIndependently()
    {
        var original = new ModeTuningConfig
        {
            ProcessClosedApps = new List<string> { "steam" },
            ProcessClosedServices = new List<string> { "AICO_svc" },
        };
        var clone = original.Clone();
        clone.ProcessClosedApps!.Add("brave");
        clone.ProcessClosedServices!.Add("AICO2_svc");

        Assert.AreEqual(1, original.ProcessClosedApps!.Count);
        Assert.AreEqual(1, original.ProcessClosedServices!.Count);
    }

    [TestMethod]
    public void BackgroundProcessCloser_MatchesAcerOemServices_AndExcludesDriversAudioAndOtherApps()
    {
        Assert.IsTrue(BackgroundProcessCloser.MatchesAcerOemService("AcerCCAgentSvis", "Acer Care Center"));
        Assert.IsTrue(BackgroundProcessCloser.MatchesAcerOemService("AcerEZSvc", "Acer Experience Zone Component Service"));
        Assert.IsTrue(BackgroundProcessCloser.MatchesAcerOemService("ASMSvc", "Acer System Monitor Service"));
        Assert.IsTrue(BackgroundProcessCloser.MatchesAcerOemService("PredatorSenseService", "PredatorSense"));
        Assert.IsTrue(BackgroundProcessCloser.MatchesAcerOemService("AICO_svc", "AICO Driver Service"));
        Assert.IsFalse(BackgroundProcessCloser.MatchesAcerOemService("DtsApo4Service", "DtsApo4Service"));
        Assert.IsFalse(BackgroundProcessCloser.MatchesAcerOemService("IntcAzAudAddService", "Intel Audio"));
        Assert.IsFalse(BackgroundProcessCloser.MatchesAcerOemService("Psched", "QoS Packet Scheduler"));
        Assert.IsFalse(BackgroundProcessCloser.MatchesAcerOemService("PreySense", "PreySense"));
        Assert.IsFalse(BackgroundProcessCloser.MatchesAcerOemService("AcerApplicationBaseDriver_Device", "Acer Application Base Driver"));
        Assert.IsFalse(BackgroundProcessCloser.MatchesAcerOemService("wlansvc", "WLAN AutoConfig"));
        Assert.IsFalse(BackgroundProcessCloser.AcerOemProcessNames.Contains("PreySense", StringComparer.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void BackgroundProcessCloser_ClosesStartedAndRunningTargets_ButNotProtectedOrOtherNames()
    {
        var closer = new BackgroundProcessCloser();
        closer.SetTargets(new[] { "explorer", "svchost" }, new[] { "RpcSs" });
        Assert.IsFalse(closer.IsActive, "Protected names are ignored.");
        Assert.IsFalse(closer.IsTargetProcess("explorer"));

        string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        using var victim = Process.Start(new ProcessStartInfo(ping, "-n 30 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        try
        {
            closer.SetTargets(new[] { "ping.exe" }, null);
            Assert.IsTrue(closer.IsTargetProcess("PING"));
            Assert.IsTrue(closer.TryCloseStartedProcess(victim!.Id, "ping.exe"), "Newly started target is closed.");
            Assert.IsTrue(victim.WaitForExit(5000), "Target process should have been closed.");

            using var second = Process.Start(new ProcessStartInfo(ping, "-n 30 127.0.0.1")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!;
            closer.SetTargets(new[] { "ping" }, null);
            Assert.IsTrue(closer.CloseRunningProcesses() >= 1, "Running target is closed by the sweep.");
            Assert.IsTrue(second.WaitForExit(5000), "Second target process should have been closed.");

            Assert.IsFalse(closer.TryCloseStartedProcess(Environment.ProcessId, "PreySense"), "PreySense is never closed.");
        }
        finally
        {
            closer.SetTargets(null, null);
            try { if (!victim!.HasExited) victim.Kill(); } catch { }
        }
    }

    [TestMethod]
    public void WindowsExtraSavers_AppliesAndRestoresOnlyOwnedValues()
    {
        var store = new FakeRegistryStore();
        store.Seed("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled", 1);
        // StartupBoostEnabled does not exist; Game DVR values are 1; Dynamic Lighting and MMCSS unset.
        store.Seed("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 1);
        store.Seed("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 1);
        var profile = new ModeTuningConfig
        {
            ApplyWindowsExtras = true,
            WindowsExtraEdgeBackgroundOff = true,
            WindowsExtraGameDvrOff = true,
            WindowsExtraDynamicLightingOff = true,
            WindowsExtraMmcReserveLow = true,
        };
        var tweaks = WindowsExtraSavers.BuildTweaks(profile);
        var backups = new List<OwnedRegistryBackup>();

        int applied = WindowsExtraSavers.Apply(tweaks, store, backups);

        Assert.AreEqual(6, applied);
        Assert.AreEqual(6, backups.Count);
        Assert.AreEqual(0u, store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled")!.Dword);
        Assert.AreEqual(0u, store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "StartupBoostEnabled")!.Dword);
        Assert.AreEqual(0u, store.Read("HKCU", @"System\GameConfigStore", "GameDVR_Enabled")!.Dword);
        Assert.AreEqual(0u, store.Read("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled")!.Dword);
        Assert.AreEqual(0u, store.Read("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled")!.Dword);
        Assert.AreEqual(10u, store.Read("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness")!.Dword);
        Assert.IsTrue(backups.Single(b => b.Name == "BackgroundModeEnabled").ExistedBefore);
        Assert.IsFalse(backups.Single(b => b.Name == "StartupBoostEnabled").ExistedBefore);

        // Applying again changes nothing and adds no backups.
        Assert.AreEqual(0, WindowsExtraSavers.Apply(tweaks, store, backups));
        Assert.AreEqual(6, backups.Count);

        // User changes one value meanwhile: it must be left alone on restore.
        store.WriteDWord("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled", 1);

        int restored = WindowsExtraSavers.Restore(store, backups);

        Assert.AreEqual(5, restored);
        Assert.AreEqual(0, backups.Count);
        Assert.AreEqual(1u, store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled")!.Dword, "User's change kept.");
        Assert.IsNull(store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "StartupBoostEnabled"), "Value that did not exist removed.");
        Assert.AreEqual(1u, store.Read("HKCU", @"System\GameConfigStore", "GameDVR_Enabled")!.Dword);
        Assert.AreEqual(1u, store.Read("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled")!.Dword);
        Assert.IsNull(store.Read("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled"));
        Assert.IsNull(store.Read("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness"));
    }

    [TestMethod]
    public void WindowsExtraSavers_FailedRestore_KeepsTheOriginalForTheNextTry()
    {
        var store = new FakeRegistryStore();
        store.Seed("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 1);
        var tweaks = new List<ExtraRegistryTweak>
        {
            new("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0, "existed"),
            new("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled", 0, "did not exist"),
        };
        var backups = new List<OwnedRegistryBackup>();
        Assert.AreEqual(2, WindowsExtraSavers.Apply(tweaks, store, backups));

        store.ReadOnly = true;
        Assert.AreEqual(0, WindowsExtraSavers.Restore(store, backups));
        Assert.AreEqual(2, backups.Count, "Both originals must still be known.");

        store.ReadOnly = false;
        Assert.AreEqual(2, WindowsExtraSavers.Restore(store, backups));
        Assert.AreEqual(0, backups.Count);
        Assert.AreEqual(1u, store.Read("HKCU", @"System\GameConfigStore", "GameDVR_Enabled")!.Dword);
        Assert.IsNull(store.Read("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled"));
    }

    [TestMethod]
    public void WindowsExtraSavers_BuildTweaks_RespectsSwitches()
    {
        Assert.AreEqual(0, WindowsExtraSavers.BuildTweaks(new ModeTuningConfig { ApplyWindowsExtras = false, WindowsExtraEdgeBackgroundOff = true }).Count);
        var onlyEdge = WindowsExtraSavers.BuildTweaks(new ModeTuningConfig
        {
            ApplyWindowsExtras = true,
            WindowsExtraEdgeBackgroundOff = true,
        });
        Assert.AreEqual(2, onlyEdge.Count);
        Assert.IsTrue(onlyEdge.All(t => t.Path.Contains("Edge", StringComparison.Ordinal)));
        var onlyMmc = WindowsExtraSavers.BuildTweaks(new ModeTuningConfig
        {
            ApplyWindowsExtras = true,
            WindowsExtraMmcReserveLow = true,
        });
        Assert.AreEqual("SystemResponsiveness", onlyMmc.Single().Name);
        Assert.AreEqual(10u, onlyMmc.Single().Value);
    }

    [TestMethod]
    public void WindowsExtraSavers_RestoresStringAndLeavesOtherTypesAlone()
    {
        var store = new FakeRegistryStore();
        store.SeedString("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled", "on");
        var tweaks = new List<ExtraRegistryTweak>
        {
            new("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, "Edge background mode off"),
        };
        var backups = new List<OwnedRegistryBackup>();

        Assert.AreEqual(1, WindowsExtraSavers.Apply(tweaks, store, backups));
        Assert.AreEqual(0u, store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled")!.Dword);
        Assert.AreEqual(1, WindowsExtraSavers.Restore(store, backups.ToList()));
        var restored = store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "BackgroundModeEnabled");
        Assert.AreEqual("String", restored!.Kind);
        Assert.AreEqual("on", restored.String);
        backups.Clear();

        // A value of another kind (e.g. binary) must be neither overwritten nor deleted.
        store.SeedOther("HKCU", @"Software\Policies\Microsoft\Edge", "StartupBoostEnabled");
        var otherTweak = new ExtraRegistryTweak("HKCU", @"Software\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, "Edge startup boost off");
        Assert.AreEqual(0, WindowsExtraSavers.Apply([otherTweak], store, backups));
        Assert.AreEqual(0, backups.Count);
        Assert.AreEqual("Other", store.Read("HKCU", @"Software\Policies\Microsoft\Edge", "StartupBoostEnabled")!.Kind);
    }

    [TestMethod]
    public void WindowsExtraSavers_ValueAlreadyAtTarget_IsNotRecordedAsOurs()
    {
        var store = new FakeRegistryStore();
        store.Seed("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled", 0);
        var tweak = new ExtraRegistryTweak("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled", 0, "Dynamic Lighting off");
        var backups = new List<OwnedRegistryBackup>();

        Assert.AreEqual(0, WindowsExtraSavers.Apply([tweak], store, backups));
        Assert.AreEqual(0, backups.Count);
        Assert.AreEqual(0u, store.Read("HKCU", @"Software\Microsoft\Lighting", "AmbientLightingEnabled")!.Dword);
    }

    private sealed class FakeRegistryStore : IRegistryBackupStore
    {
        private readonly Dictionary<(string Hive, string Path, string Name), RegistryBackupValue> _values = new();
        public bool ReadOnly;

        public void Seed(string hive, string path, string name, uint dword) =>
            _values[(hive, path, name)] = new RegistryBackupValue("DWord", dword, null);

        public void SeedString(string hive, string path, string name, string value) =>
            _values[(hive, path, name)] = new RegistryBackupValue("String", null, value);

        public void SeedOther(string hive, string path, string name) =>
            _values[(hive, path, name)] = new RegistryBackupValue("Other", null, null);

        public RegistryBackupValue? Read(string hive, string path, string name) =>
            _values.TryGetValue((hive, path, name), out var value) ? value : null;

        public bool WriteDWord(string hive, string path, string name, uint value)
        {
            if (ReadOnly) return false;
            _values[(hive, path, name)] = new RegistryBackupValue("DWord", value, null);
            return true;
        }

        public bool WriteString(string hive, string path, string name, string value)
        {
            _values[(hive, path, name)] = new RegistryBackupValue("String", null, value);
            return true;
        }

        public void DeleteValue(string hive, string path, string name)
        {
            if (!ReadOnly) _values.Remove((hive, path, name));
        }
    }
}
