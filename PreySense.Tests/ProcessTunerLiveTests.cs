using System.Diagnostics;
using System.Runtime.InteropServices;
using PreySense.Mode;

namespace PreySense.Tests;

/// <summary>Checks the tuner against real, windowless processes started here; it is told to touch nothing else.</summary>
[TestClass]
[DoNotParallelize]
public class ProcessTunerLiveTests
{
    private static readonly ProcessTuningSettings Everything = new(true, true, true);
    private readonly List<Process> _started = new();
    private readonly HashSet<int> _pids = new();

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var process in _started)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }
    }

    [TestMethod]
    public void Restore_HandsPowerThrottlingBackToWindows()
    {
        using var tuner = CreateTuner();
        var app = Start("ping -n 30 127.0.0.1 >nul");
        Assert.AreEqual((0u, 0u), Throttling(app));

        Assert.AreEqual(1, tuner.Apply(Everything));
        Assert.AreEqual((1u, 1u), Throttling(app));
        AssertTuned(app);

        tuner.RestoreAll();
        Assert.AreEqual((0u, 0u), Throttling(app), "Control must go back to Windows, not stay pinned to never throttle.");
        AssertUntouched(app);
    }

    [TestMethod]
    public void ProgramStartedByTunedApp_IsFreedInFront_TunedBehind_AndRestoredAtTheEnd()
    {
        using var tuner = CreateTuner();
        var launcher = StartLauncher();
        tuner.Apply(Everything);
        using var game = WaitForSecondChild(launcher);
        AssertTuned(game); // inherited from the launcher

        tuner.OnProcessStarted(game.Id, launcher.Id);
        AssertTuned(game);
        tuner.OnForegroundChanged(game.Id);
        AssertUntouched(game);
        AssertTuned(launcher);

        tuner.OnForegroundChanged(launcher.Id);
        AssertUntouched(launcher);
        AssertTuned(game);

        tuner.RestoreAll();
        AssertUntouched(launcher);
        AssertUntouched(game);
    }

    [TestMethod]
    public void ProgramWhoseStartWasMissed_IsStillRestoredAtTheEnd()
    {
        using var tuner = CreateTuner();
        var launcher = StartLauncher();
        tuner.Apply(Everything);
        using var game = WaitForSecondChild(launcher);
        AssertTuned(game);

        tuner.RestoreAll();
        AssertUntouched(game);
    }

    [TestMethod]
    public void AppThatWasInFrontAndNeverTuned_IsTunedOnceItGoesBehind()
    {
        using var tuner = CreateTuner();
        tuner.Apply(Everything);
        var app = Start("ping -n 30 127.0.0.1 >nul");
        var other = Start("ping -n 30 127.0.0.1 >nul");

        tuner.OnForegroundChanged(app.Id);
        AssertUntouched(app);
        tuner.OnForegroundChanged(other.Id);
        AssertTuned(app);
        AssertUntouched(other);
    }

    private ProcessTuner CreateTuner()
    {
        // The first logical processor plays the E-core, so this works on any PC with two or more.
        int count = Math.Min(Environment.ProcessorCount, 64);
        if (count < 2) Assert.Inconclusive("Needs two logical processors.");
        var classes = Enumerable.Range(0, count).ToDictionary(i => i, i => (byte)(i == 0 ? 0 : 1));
        return new ProcessTuner(() => classes, _pids.Contains, selfPid: -1);
    }

    private Process StartLauncher() => Start("ping -n 3 127.0.0.1 >nul & ping -n 30 127.0.0.1 >nul");

    private Process Start(string command)
    {
        var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{command}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        _started.Add(process);
        _pids.Add(process.Id);
        return process;
    }

    private Process WaitForSecondChild(Process parent)
    {
        var from = DateTime.Now.AddSeconds(1);
        for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(20); Thread.Sleep(100))
            foreach (int pid in ProcessTuner.ReadParentMap().Where(p => p.Value == parent.Id).Select(p => p.Key))
            {
                try
                {
                    var child = Process.GetProcessById(pid);
                    if (child.ProcessName.Equals("PING", StringComparison.OrdinalIgnoreCase) && child.StartTime > from)
                    {
                        _pids.Add(pid);
                        return child;
                    }
                    child.Dispose();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // ended meanwhile
            }
        throw new AssertFailedException("The launcher started no second program.");
    }

    private static void AssertTuned(Process process)
    {
        process.Refresh();
        Assert.AreEqual(1L, process.ProcessorAffinity.ToInt64());
        Assert.AreEqual(ProcessPriorityClass.BelowNormal, process.PriorityClass);
    }

    private static void AssertUntouched(Process process)
    {
        process.Refresh();
        using var self = Process.GetCurrentProcess();
        Assert.AreEqual(self.ProcessorAffinity, process.ProcessorAffinity);
        Assert.AreEqual(ProcessPriorityClass.Normal, process.PriorityClass);
    }

    private static (uint Control, uint State) Throttling(Process process)
    {
        var state = new PowerThrottling { Version = 1 };
        Assert.IsTrue(GetProcessInformation(process.Handle, 4, ref state, (uint)Marshal.SizeOf<PowerThrottling>()));
        return (state.Control, state.State);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling { public uint Version, Control, State; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr process, int kind, ref PowerThrottling information, uint size);
}
