using PreySense.Frontend.ViewModels;
using PreySense.Gpu;

namespace PreySense.Tests;

[TestClass]
public class RtxWakeTracingTests
{
    private static byte[] Device(ulong pid, ulong adapter)
    {
        var data = new List<byte>();
        data.AddRange(BitConverter.GetBytes(pid));
        data.AddRange(BitConverter.GetBytes(adapter));
        data.AddRange(BitConverter.GetBytes(1u)); // ClientType
        data.AddRange(BitConverter.GetBytes(0x1234UL)); // hDevice
        return data.ToArray();
    }

    /// <summary>The Adapter event layout from DxgKrnl's manifest (64-bit pointers, packed).</summary>
    private static byte[] Adapter(ulong adapter, uint vidPnSources, uint nodes, uint type)
    {
        var data = new List<byte>();
        data.AddRange(BitConverter.GetBytes(0xAAAAUL));   // pDeviceObject
        data.AddRange(BitConverter.GetBytes(adapter));    // pDxgAdapter
        data.AddRange(BitConverter.GetBytes(vidPnSources));
        data.AddRange(BitConverter.GetBytes(0UL));        // HighestAcceptableAddress
        data.AddRange(BitConverter.GetBytes(0u));         // MaxSlotId
        data.AddRange(BitConverter.GetBytes(0UL));        // ApertureSegmentCommitLimit
        for (int i = 0; i < 9; i++) data.AddRange(BitConverter.GetBytes(7u)); // MaxPointerWidth … PresentationCaps
        data.AddRange(new byte[] { 1, 2, 3, 0 });         // AlignmentShift … Reserved
        for (int i = 0; i < 4; i++) data.AddRange(BitConverter.GetBytes(9u)); // FlipCaps … PagingNode
        data.AddRange(BitConverter.GetBytes(nodes));      // NbAsymetricProcessingNodes
        for (int i = 0; i < nodes; i++) data.AddRange(BitConverter.GetBytes(5u)); // ReservedTopology
        data.AddRange(BitConverter.GetBytes(3u));         // NumPowerComponents
        data.AddRange(BitConverter.GetBytes(type));       // AdapterType
        data.AddRange(BitConverter.GetBytes(0UL));        // pMiniportContext
        data.AddRange(BitConverter.GetBytes(0UL));        // VirtualGpuLuid
        return data.ToArray();
    }

    [TestMethod]
    public void DeviceAndAdapterEvents_AreParsedFromDxgKrnlsLayout()
    {
        Assert.IsTrue(RtxWakeTracer.TryParseDevice(Device(4242, 0xFFFF8001UL), false, out int pid, out ulong adapter));
        Assert.AreEqual(4242, pid);
        Assert.AreEqual(0xFFFF8001UL, adapter);
        Assert.IsFalse(RtxWakeTracer.TryParseDevice(new byte[10], false, out _, out _));

        Assert.IsTrue(RtxWakeTracer.TryParseAdapter(Adapter(0xBEEFUL, 4, 3, 0x13), false, out adapter, out uint sources, out uint type));
        Assert.AreEqual(0xBEEFUL, adapter);
        Assert.AreEqual(4u, sources);
        Assert.AreEqual(0x13u, type);
        Assert.IsFalse(RtxWakeTracer.TryParseAdapter(new byte[40], false, out _, out _, out _));
    }

    [TestMethod]
    public void RtxAdapter_IsTheHybridDiscreteOne_OrTheOtherDisplayAdapter()
    {
        const int dwm = 100;
        var devices = new Dictionary<ulong, HashSet<int>> { [1] = new() { dwm, 200 }, [2] = new() { 300 } };
        var flagged = new Dictionary<ulong, (uint, uint)>
        {
            [1] = (4, 0x1), // Intel: not flagged discrete
            [2] = (2, 0x1 | RtxWakeTracer.AdapterHybridDiscrete),
            [3] = (0, 0x1 | RtxWakeTracer.AdapterSoftwareDevice),
        };
        Assert.AreEqual(2UL, RtxWakeTracer.ResolveFromAdapters(flagged, devices, dwm));

        // No hybrid flag: the display adapter that isn't hosting the compositor.
        var plain = new Dictionary<ulong, (uint, uint)> { [1] = (4, 0x3), [2] = (2, 0x3), [3] = (0, 0x5) };
        Assert.AreEqual(2UL, RtxWakeTracer.ResolveFromAdapters(plain, devices, dwm));

        // Can't tell which one hosts the screen: no guess.
        Assert.AreEqual(0UL, RtxWakeTracer.ResolveFromAdapters(plain, new Dictionary<ulong, HashSet<int>>(), dwm));
    }

    [TestMethod]
    public void RtxAdapter_IsConfirmedByProcessesTheCountersShowOnTheRtx()
    {
        const int dwm = 100;
        var devices = new Dictionary<ulong, HashSet<int>> { [1] = new() { dwm, 200, 300 }, [2] = new() { 300 } };
        Assert.AreEqual(2UL, RtxWakeTracer.ResolveFromProcesses(devices, new HashSet<int> { 300 }, dwm));
        Assert.IsNull(RtxWakeTracer.ResolveFromProcesses(devices, new HashSet<int> { 999 }, dwm));
    }

    [TestMethod]
    public void TracedPrograms_CountOnlyNearAnObservedWake()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var near = new RtxWakeTracer.Culprit(1, @"C:\a.exe", "opened the RTX", now.AddSeconds(-3));
        var far = new RtxWakeTracer.Culprit(2, @"C:\b.exe", "opened the RTX", now.AddSeconds(-40));
        var recent = new RtxWakeTracer.Culprit(3, @"C:\c.exe", "opened the RTX", now.AddSeconds(-2));

        var confirmed = MainViewModel.ConfirmedWakes(new[] { near, far }, now, now, out var expired);
        CollectionAssert.AreEqual(new[] { near }, confirmed);
        CollectionAssert.AreEqual(new[] { far }, expired);

        // Never seen awake: nothing is moved, and a recent one waits for the next check.
        confirmed = MainViewModel.ConfirmedWakes(new[] { recent }, DateTime.MinValue, now, out expired);
        Assert.IsEmpty(confirmed);
        Assert.IsEmpty(expired);
    }

    [TestMethod]
    public void AppKeepingTheRtxAwake_IsOfferedOnceAfterAMinute()
    {
        var holders = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var offered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var t0 = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        string[] brave = { @"C:\Brave\brave.exe" };

        Assert.IsNull(MainViewModel.UpdateRtxHolders(holders, offered, brave, t0));
        Assert.IsNull(MainViewModel.UpdateRtxHolders(holders, offered, brave, t0.AddSeconds(30)));
        Assert.AreEqual(brave[0], MainViewModel.UpdateRtxHolders(holders, offered, brave, t0.AddSeconds(60)));
        Assert.IsNull(MainViewModel.UpdateRtxHolders(holders, offered, brave, t0.AddSeconds(90)), "Offered once per session.");

        // Gone from the RTX in between: the minute starts again.
        var other = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fresh = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        Assert.IsNull(MainViewModel.UpdateRtxHolders(fresh, other, brave, t0));
        Assert.IsNull(MainViewModel.UpdateRtxHolders(fresh, other, Array.Empty<string>(), t0.AddSeconds(30)));
        Assert.IsNull(MainViewModel.UpdateRtxHolders(fresh, other, brave, t0.AddSeconds(60)));
    }

    [TestMethod]
    public void BlackScreenKeepAwake_SavedMinutesMapToTheOfferedChoices()
    {
        Assert.AreEqual(0, MainViewModel.ChoiceIndex(0));
        Assert.AreEqual(1, MainViewModel.ChoiceIndex(5));
        Assert.AreEqual(6, MainViewModel.ChoiceIndex(60));
        Assert.AreEqual(4, MainViewModel.ChoiceIndex(25), "25 is nearer 30 than 15.");
        Assert.AreEqual(0, MainViewModel.ChoiceIndex(2));
        Assert.AreEqual(60, MainViewModel.BlackScreenKeepAwakeChoices[^1]);
    }

    [TestMethod]
    public void AppsStillOnTheRtx_CountEvenWhenTheyAlsoShowOnIntel()
    {
        var nvidia = new HashSet<string> { "rtx" };
        // Brave draws on the RTX and presents through Intel; Notepad is only on Intel.
        var pairs = new List<(int, string)> { (10, "rtx"), (10, "intel"), (20, "intel") };

        CollectionAssert.AreEquivalent(new[] { 10 },
            MainViewModel.StragglerPids(pairs, nvidia, toRtx: false, onRtx: new HashSet<int> { 10 }).ToList());
        Assert.IsEmpty(MainViewModel.StragglerPids(pairs, nvidia, toRtx: false, onRtx: null).ToList());
        CollectionAssert.AreEquivalent(new[] { 20 },
            MainViewModel.StragglerPids(pairs, nvidia, toRtx: true, onRtx: null).ToList());
    }

    [TestMethod]
    public void FansTheCurveHasOff_AreSentAgainOnlyWhenTheyreSpinning()
    {
        Assert.IsTrue(MainViewModel.FanIgnoredOffRequest(0, 0, 1800, 0), "1800 rpm at 0%: the firmware took over.");
        Assert.IsTrue(MainViewModel.FanIgnoredOffRequest(0, 0, 0, 1900));
        Assert.IsFalse(MainViewModel.FanIgnoredOffRequest(0, 0, 0, 0));
        Assert.IsFalse(MainViewModel.FanIgnoredOffRequest(0, 0, 500, 0), "a stray reading while spinning down");
        Assert.IsFalse(MainViewModel.FanIgnoredOffRequest(30, 0, 2400, 0), "the CPU fan is meant to run");
    }

    [TestMethod]
    public void LightingFrames_AreComparedByColorNotName()
    {
        var a = new[] { System.Drawing.Color.Red, System.Drawing.Color.FromArgb(0, 0, 255), System.Drawing.Color.Black, System.Drawing.Color.White };
        var b = new[] { System.Drawing.Color.FromArgb(255, 0, 0), System.Drawing.Color.Blue, System.Drawing.Color.FromArgb(0, 0, 0), System.Drawing.Color.FromArgb(255, 255, 255) };
        Assert.IsTrue(PreySense.Rgb.CustomLightingEffectsEngine.SameFrame(a, b));
        b[2] = System.Drawing.Color.FromArgb(1, 0, 0);
        Assert.IsFalse(PreySense.Rgb.CustomLightingEffectsEngine.SameFrame(a, b));
    }

    [TestMethod]
    public void Nvml_ClosesSoonAfterItsLastUse()
    {
        // An open NVML session holds the RTX awake: it must close between telemetry ticks (1 s apart).
        Assert.IsTrue(NvmlHelper.IdleCloseMs < 1000);
        Assert.IsFalse(NvmlHelper.IdleLongEnough(lastUseTicks: 10_000, nowTicks: 10_000 + NvmlHelper.IdleCloseMs - 1));
        Assert.IsTrue(NvmlHelper.IdleLongEnough(lastUseTicks: 10_000, nowTicks: 10_000 + NvmlHelper.IdleCloseMs));
    }

    [TestMethod]
    public void ScreenGpu_ComesFromWindowsBeforeTheSavedMode()
    {
        // Switched to NVIDIA GPU only with NVIDIA's widget while PreySense last saved Auto (1): the screen decides.
        Assert.IsTrue(MainViewModel.ScreenOnRtx(desktopOnNvidia: true, gpuModePreference: 1));
        Assert.IsFalse(MainViewModel.ScreenOnRtx(desktopOnNvidia: false, gpuModePreference: 2));
        // Windows can't tell: the saved mode.
        Assert.IsTrue(MainViewModel.ScreenOnRtx(desktopOnNvidia: null, gpuModePreference: 2));
        Assert.IsFalse(MainViewModel.ScreenOnRtx(desktopOnNvidia: null, gpuModePreference: 0));

        // A move outside PreySense is followed; the first look, no change, or PreySense's own switch are not.
        Assert.IsTrue(MainViewModel.ScreenMovedWithoutPreySense(before: false, now: true, preySenseSwitching: false));
        Assert.IsTrue(MainViewModel.ScreenMovedWithoutPreySense(before: true, now: false, preySenseSwitching: false));
        Assert.IsFalse(MainViewModel.ScreenMovedWithoutPreySense(before: null, now: true, preySenseSwitching: false));
        Assert.IsFalse(MainViewModel.ScreenMovedWithoutPreySense(before: true, now: true, preySenseSwitching: false));
        Assert.IsFalse(MainViewModel.ScreenMovedWithoutPreySense(before: false, now: true, preySenseSwitching: true));
    }

    [TestMethod]
    public void BatteryDriverReadings_BecomeWatts()
    {
        var discharging = PreySense.Core.Hardware.BatteryDriver.FromStatus(powerState: 0x2, capacity: 56_500, rate: -12_813);
        Assert.AreEqual(false, discharging.OnAcPower);
        var (drain, charge, online, remaining) = PreySense.Core.Hardware.PowerDiagnosticsSampler.Watts(discharging);
        Assert.AreEqual(12.813, drain!.Value, 1e-9);
        Assert.AreEqual(0.0, charge);
        Assert.AreEqual(false, online);
        Assert.AreEqual(56.5, remaining!.Value, 1e-9);

        var charging = PreySense.Core.Hardware.BatteryDriver.FromStatus(powerState: 0x1 | 0x4, capacity: 30_000, rate: 45_000);
        (drain, charge, online, _) = PreySense.Core.Hardware.PowerDiagnosticsSampler.Watts(charging);
        Assert.AreEqual(0.0, drain);
        Assert.AreEqual(45.0, charge!.Value, 1e-9);
        Assert.AreEqual(true, online);

        // The driver's "unknown" markers aren't readings.
        var unknown = PreySense.Core.Hardware.BatteryDriver.FromStatus(0x1, 0xFFFFFFFF, unchecked((int)0x80000000));
        Assert.IsNull(unknown.RateMilliwatts);
        Assert.IsNull(unknown.CapacityMilliwattHours);
        (drain, charge, _, remaining) = PreySense.Core.Hardware.PowerDiagnosticsSampler.Watts(unknown);
        Assert.IsNull(drain);
        Assert.IsNull(charge);
        Assert.IsNull(remaining);
    }

    [TestMethod]
    public void BatteryMax_SwitchesToOptimusOnlyWhenTheScreenCouldBeOnTheRtx()
    {
        Assert.AreEqual(MainViewModel.BatteryMaxGpuStep.None, MainViewModel.BatteryMaxGpuStepFor(false, 0));
        Assert.AreEqual(MainViewModel.BatteryMaxGpuStep.SwitchToOptimus, MainViewModel.BatteryMaxGpuStepFor(false, 1));
        Assert.AreEqual(MainViewModel.BatteryMaxGpuStep.SwitchToOptimus, MainViewModel.BatteryMaxGpuStepFor(false, 2));
        Assert.AreEqual(MainViewModel.BatteryMaxGpuStep.NeedsRestart, MainViewModel.BatteryMaxGpuStepFor(true, 0));

        var config = new PreySense.Core.Configuration.PreySenseConfig();
        Assert.IsTrue(config.General.BatteryMaxIntelOnly, "On by default.");
        Assert.IsTrue(MainViewModel.BatteryMaxOnIntel(config, PreySense.Mode.ProfileManager.BatteryMax));
        Assert.IsFalse(MainViewModel.BatteryMaxOnIntel(config, 0x06), "Eco keeps its own settings.");
        Assert.AreEqual(60, MainViewModel.LowestRefreshRate(new[] { 240, 60, 0, 120 }));
        Assert.IsNull(MainViewModel.LowestRefreshRate(null));
        Assert.IsNull(MainViewModel.LowestRefreshRate(new[] { 0 }));

        config.General.BatteryMaxIntelOnly = false;
        Assert.IsFalse(MainViewModel.BatteryMaxOnIntel(config, PreySense.Mode.ProfileManager.BatteryMax));

        // Leaving Battery Max puts Auto or dGPU Only back, only while the GPU mode is still Battery Max's Optimus.
        Assert.IsTrue(MainViewModel.ShouldRestoreGpuModeAfterBatteryMax(2, 0));
        Assert.IsTrue(MainViewModel.ShouldRestoreGpuModeAfterBatteryMax(1, 0));
        Assert.IsFalse(MainViewModel.ShouldRestoreGpuModeAfterBatteryMax(2, 1), "Picked by hand meanwhile.");
        Assert.IsFalse(MainViewModel.ShouldRestoreGpuModeAfterBatteryMax(0, 0));
        // On battery the GPU mode waits for the charger; picked by hand meanwhile, it's forgotten.
        Assert.AreEqual(MainViewModel.GpuRestoreStep.None, MainViewModel.GpuRestoreFor(null, 0, onBattery: false));
        Assert.AreEqual(MainViewModel.GpuRestoreStep.WaitForCharger, MainViewModel.GpuRestoreFor(2, 0, onBattery: true));
        Assert.AreEqual(MainViewModel.GpuRestoreStep.Restore, MainViewModel.GpuRestoreFor(2, 0, onBattery: false));
        Assert.AreEqual(MainViewModel.GpuRestoreStep.Forget, MainViewModel.GpuRestoreFor(2, 1, onBattery: true));
        Assert.AreEqual(1024 * 1024, PreySense.AppLogger.MaxLogBytes);
        Assert.IsNull(config.General.GpuModeBeforeBatteryMax);
        Assert.IsTrue(config.General.SwitchModeWithPowerSource, "Switching with the power source is on by default.");
    }
}
