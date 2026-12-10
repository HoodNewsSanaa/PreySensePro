using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Sleep in Background (from the fork): while the Dashboard is hidden or minimized, PreySense runs in Windows'
/// efficiency mode (EcoQoS: low clocks, efficient cores, no raised timer resolution), releases NVML so it can't hold
/// the RTX awake, and RTX Guard looks every 5 s instead of every 2 s. The Dashboard's live readings already stop while
/// it is hidden. Everything comes back when the window is shown. Startup restores run at full speed first.
/// </summary>
public partial class MainViewModel
{
    /// <summary>How long after start PreySense stays at full speed, so the startup restore isn't slowed down.</summary>
    internal static readonly TimeSpan StartupSleepHold = TimeSpan.FromSeconds(30);

    /// <summary>RTX Guard's check interval while PreySense sleeps in the background.</summary>
    private static readonly TimeSpan RtxGuardBackgroundInterval = TimeSpan.FromSeconds(5);

    private bool _backgroundAsleep;
    private bool _windowAway;
    private int _startupSleepScheduled;

    /// <summary>Test seam: applies or removes efficiency mode for this process.</summary>
    internal Action<bool>? EfficiencyModeSetter { get; set; }

    internal bool IsBackgroundAsleep => _backgroundAsleep;

    /// <summary>RTX Guard's interval: slower while asleep in the background.</summary>
    private TimeSpan CurrentRtxGuardInterval => _backgroundAsleep ? RtxGuardBackgroundInterval : RtxGuardInterval;

    /// <summary>Whether PreySense should sleep: window away, startup done, not shutting down.</summary>
    internal static bool ShouldSleepInBackground(bool windowAway, TimeSpan uptime, bool disposed) =>
        windowAway && !disposed && uptime >= StartupSleepHold;

    /// <summary>Called by the main window when it is shown or hidden (minimizing hides it). UI thread.</summary>
    internal void SetBackgroundSleep(bool windowAway)
    {
        _windowAway = windowAway;
        var uptime = DateTime.Now - Process.GetCurrentProcess().StartTime;
        // Hidden at logon: come back once the startup hold is over.
        if (windowAway && uptime < StartupSleepHold && Interlocked.Exchange(ref _startupSleepScheduled, 1) == 0)
        {
            var wait = StartupSleepHold - uptime + TimeSpan.FromSeconds(1);
            _ = Task.Delay(wait).ContinueWith(_ => _dispatcher?.BeginInvoke(() => SetBackgroundSleep(_windowAway)),
                TaskScheduler.Default);
        }

        bool asleep = ShouldSleepInBackground(windowAway, uptime, _disposed);
        if (asleep == _backgroundAsleep) return;
        _backgroundAsleep = asleep;

        try { (EfficiencyModeSetter ?? SetProcessEfficiencyMode)(asleep); }
        catch (Exception ex) { AppLogger.Error("[Background sleep] " + ex.Message); }

        // Telemetry reopens NVML when the window comes back; keeping it open can hold the RTX awake.
        if (asleep)
            _ = Task.Run(() => { try { NvmlHelper.Shutdown(); } catch { } });

        lock (_rtxGuardGate)
            if (_rtxGuardActive) UpdateRtxGuardTimerLocked();
        AppLogger.Log(asleep ? "[Background sleep] Sleeping." : "[Background sleep] Awake.");
    }

    private static void SetProcessEfficiencyMode(bool on)
    {
        var state = new ProcessPowerThrottlingState
        {
            Version = 1,
            // When off, hand both decisions back to Windows instead of forcing high performance.
            ControlMask = on ? ThrottleExecutionSpeed | ThrottleIgnoreTimerResolution : 0,
            StateMask = on ? ThrottleExecutionSpeed | ThrottleIgnoreTimerResolution : 0,
        };
        if (!SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
            AppLogger.Log($"[Background sleep] Windows refused efficiency mode (error {Marshal.GetLastWin32Error()}).");
    }

    private const int ProcessPowerThrottling = 4;
    private const uint ThrottleExecutionSpeed = 0x1;
    private const uint ThrottleIgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass,
        ref ProcessPowerThrottlingState information, uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
