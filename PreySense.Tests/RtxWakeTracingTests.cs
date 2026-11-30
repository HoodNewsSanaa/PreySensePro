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
        config.General.BatteryMaxIntelOnly = false;
        Assert.IsFalse(MainViewModel.BatteryMaxOnIntel(config, PreySense.Mode.ProfileManager.BatteryMax));
    }
}
