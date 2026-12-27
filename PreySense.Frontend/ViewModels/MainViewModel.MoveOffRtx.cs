using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PreySense.Frontend.Services;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// "Move off RTX" on the dashboard: one press sets every app on the RTX right now to Power saving (Intel), the same
/// way RTX Guard does, whether or not the guard is on. It only looks at the RTX when Windows and the EC say it is
/// awake, so pressing it while the RTX sleeps doesn't wake it. Apps set to High performance in Windows are switched
/// too, since the button is pressed on purpose. Windows applies the change only when an app starts, so the moved apps
/// are then closed the normal way and started again.
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan MoveOffRtxStatusTime = TimeSpan.FromSeconds(10);
    private int _moveOffRtxStatusId;

    [ObservableProperty]
    private string _moveOffRtxStatus = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveOffRtxCommand))]
    private bool _isMovingOffRtx;

    private bool? _showMoveOffRtx;

    // ---- Who woke the RTX ----

    /// <summary>The latest RTX wake while RTX Guard watches, shown next to the button when it has nothing to say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MoveOffRtxLine))]
    private string _rtxLastWake = string.Empty;

    /// <summary>The last <see cref="RtxWakesKept"/> wakes, newest first (the line's tooltip); null when there are none.</summary>
    [ObservableProperty]
    private string? _rtxWakeHistory;

    /// <summary>What the line next to the button shows: the button's result while there is one, else the last wake.</summary>
    public string MoveOffRtxLine => string.IsNullOrEmpty(MoveOffRtxStatus) ? RtxLastWake : MoveOffRtxStatus;

    partial void OnMoveOffRtxStatusChanged(string value) => OnPropertyChanged(nameof(MoveOffRtxLine));

    internal const int RtxWakesKept = 10;
    private readonly LinkedList<(DateTime At, List<string> Programs)> _rtxWakes = new();

    private void RecordRtxWake(DateTime at, List<string> programs)
    {
        string last, history;
        lock (_rtxWakes)
        {
            _rtxWakes.AddFirst((at, programs));
            while (_rtxWakes.Count > RtxWakesKept) _rtxWakes.RemoveLast();
            last = LocalizationService.Format("Rtx_Last_Woke_1", at.ToString("t"), WakeWhat(programs, shortList: true));
            history = LocalizationService.Get("Rtx_Wake_History") + Environment.NewLine
                + string.Join(Environment.NewLine, _rtxWakes.Select(w => $"{w.At:t}  {WakeWhat(w.Programs, shortList: false)}"));
        }
        if (_dispatcher is null) return;
        _dispatcher.BeginInvoke(() =>
        {
            RtxLastWake = last;
            RtxWakeHistory = history;
        });
    }

    /// <summary>The programs on the RTX at a wake: three at most for the line, all of them for the tooltip.</summary>
    internal static string WakeWhat(IReadOnlyList<string> programs, bool shortList)
    {
        if (programs.Count == 0) return LocalizationService.Get("Rtx_Woke_NoApp");
        if (!shortList || programs.Count <= 3) return string.Join(", ", programs);
        return string.Join(", ", programs.Take(3)) + " +" + (programs.Count - 3);
    }

    /// <summary>Shown on laptops with an NVIDIA GPU, in the real app only.</summary>
    public bool ShowMoveOffRtx => _showMoveOffRtx ??=
        RtxGuardEnabledHere && PreySense.Helpers.DeviceHelper.HasSingleNvidiaDisplayAdapter();

    private bool CanMoveOffRtx() => !IsMovingOffRtx;

    /// <summary>
    /// True while the RTX drives the screen: the button then reads "Move to RTX" and moves what still runs on Intel
    /// onto the RTX (every frame those apps draw would otherwise be copied across).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MoveGpuButtonText), nameof(MoveGpuButtonTooltip))]
    private bool _moveTargetIsRtx;

    public string MoveGpuButtonText => LocalizationService.Get(MoveTargetIsRtx ? "Move_To_Rtx" : "Move_Off_Rtx");
    public string MoveGpuButtonTooltip => LocalizationService.Get(MoveTargetIsRtx ? "Move_To_Rtx_Tooltip" : "Move_Off_Rtx_Tooltip");

    /// <summary>Points the button at the GPU the screen isn't on. Called at start and after each display change.</summary>
    internal void RefreshMoveDirection()
    {
        if (!ShowMoveOffRtx || _disposed) return;
        _ = Task.Run(() =>
        {
            try
            {
                bool onRtx = ScreenOnRtx();
                _dispatcher?.BeginInvoke(() => MoveTargetIsRtx = onRtx);
            }
            catch (Exception ex) { AppLogger.Error("[Move to RTX] " + ex.Message); }
        });
    }

    [RelayCommand(CanExecute = nameof(CanMoveOffRtx))]
    private async Task MoveOffRtxAsync()
    {
        if (!RtxGuardEnabledHere) return;
        IsMovingOffRtx = true;
        string status;
        try
        {
            int request = Interlocked.Increment(ref _moveOffRtxFollowUp);
            status = await Task.Run(() => MoveOffRtxNow(request));
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Move off RTX] " + ex.Message);
            status = LocalizationService.Get("Move_Off_Rtx_Failed");
        }
        finally
        {
            IsMovingOffRtx = false;
        }

        int id = Interlocked.Increment(ref _moveOffRtxStatusId);
        MoveOffRtxStatus = status;
        await Task.Delay(MoveOffRtxStatusTime);
        if (id == Volatile.Read(ref _moveOffRtxStatusId)) MoveOffRtxStatus = string.Empty;
    }

    private bool MoveRequestCurrent(int request) =>
        !_guardExiting && !_disposed && request == Volatile.Read(ref _moveOffRtxFollowUp) &&
        Volatile.Read(ref _gpuSwitchInProgress) == 0;

    private string MoveOffRtxNow(int request)
    {
        if (!WaitForGpuSwitchToSettle() || !MoveRequestCurrent(request))
            return LocalizationService.Get("Move_Off_Rtx_Failed");
        if (PreySense.Helpers.DeviceHelper.ReadNvidiaDisplayDisabled() == true)
            return LocalizationService.Get("Move_Off_Rtx_Asleep");

        if (RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") is not bool onRtx)
            return LocalizationService.Get("Move_Off_Rtx_Failed");
        if (onRtx) return MoveToRtxNow(request);
        if (RtxFullyOff()) return LocalizationService.Get("Move_Off_Rtx_Asleep");

        // Don't run at the same time as the guard's own check.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0)
        {
            if (DateTime.UtcNow > deadline) return LocalizationService.Get("Move_Off_Rtx_Failed");
            Thread.Sleep(100);
        }
        try
        {
            var luids = RtxGuard.NvidiaAdapterLuids();
            var pids = luids.Count == 0 ? null : RtxGuard.ProcessesOnAdapters(luids);
            if (pids is null || pids.Count == 0) return LocalizationService.Get("Move_Off_Rtx_Nothing");

            // 1. Every app on the RTX gets Power saving (High performance ones too), so it comes back on Intel.
            List<string> moved, leftAlone;
            bool nvidiaSetToIntel;
            lock (_rtxGuardGate)
            {
                if (!MoveRequestCurrent(request) || ScreenOnRtx()) return LocalizationService.Get("Move_Off_Rtx_Failed");
                (moved, leftAlone) = MoveAppsToIntegrated(pids, overrideHighPerformance: true);
                nvidiaSetToIntel = SetNvidiaPreferredGpuToIntegrated();
            }
            var leftOn = leftAlone.Where(entry => !RtxGuard.IsSetToPowerSaving(entry)).ToList();
            if (!MoveRequestCurrent(request)) return LocalizationService.Get("Move_Off_Rtx_Failed");

            // 2. End or restart what holds the RTX (each at most twice, counting the checks that follow).
            var tries = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pass = FreeRtxHolders(pids, tries, request, allowExplorer: true);
            var restarted = pass.Restarted;
            var stillRunning = pass.StillRunning;
            bool explorerRestarted = pass.ExplorerRestarted;

            // 3. Give the RTX time to fall asleep. When only Windows' compositor still holds it (memory left from when
            // the RTX drove the screen), restart the compositor once: the screen blinks and Windows starts it again.
            bool asleep = RtxAsleepWithin(FirstRtxSleepWait);
            bool dwmRestarted = false;
            var remaining = asleep ? new List<string>() : RtxHolderNames();
            if (!asleep && MoveRequestCurrent(request) && ShouldRestartDwm(remaining) && !ScreenOnRtx())
            {
                AppLogger.Info("[Move off RTX] Only Windows holds the RTX; restarting the desktop compositor.");
                dwmRestarted = RestartDwm();
                asleep = RtxAsleepWithin(RtxSleepWait);
                remaining = asleep ? new List<string>() : RtxHolderNames();
            }

            var parts = new List<string>
            {
                asleep ? LocalizationService.Get("Move_Off_Rtx_Off")
                    : LocalizationService.Format("Move_Off_Rtx_StillOn_0", remaining.Count == 0 ? "?" : string.Join(", ", remaining))
            };
            if (nvidiaSetToIntel)
                parts.Add(LocalizationService.Get("Move_Off_Rtx_Nvidia_Integrated"));
            var quick = pass.GraphicsReset.Concat(restarted)
                .Concat(explorerRestarted ? ["Explorer"] : Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (quick.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_Restarted_0", string.Join(", ", quick)));
            if (stillRunning.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_StillOpen_0", string.Join(", ", stillRunning.Distinct(StringComparer.OrdinalIgnoreCase))));
            if (leftOn.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_AlreadySet_0", Names(leftOn)));

            AppLogger.Info($"[Move off RTX] moved {moved.Count}, graphics processes {pass.GraphicsReset.Count}, Windows hosts {pass.HostsEnded}, "
                + $"Explorer {(explorerRestarted ? "restarted" : "no")}, restarted {restarted.Count}, still open {stillRunning.Count}; "
                + (asleep ? "the RTX is asleep." : "the RTX is still awake, held by: " + string.Join(", ", remaining)));
            // Apps can go back to the RTX by themselves, or be slow to let go: keep checking for a while.
            if (!asleep && MoveRequestCurrent(request)) KeepFreeingRtx(tries, dwmRestarted, request);
            return string.Join(" ", parts);
        }
        finally
        {
            Interlocked.Exchange(ref _rtxGuardChecking, 0);
        }

        static string Names(IEnumerable<string> entries) =>
            string.Join(", ", entries.Select(ShortAppName).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    // ---- Freeing the RTX ----

    /// <summary>What one pass over the RTX's holders did.</summary>
    private sealed record FreeRtxPass(List<string> GraphicsReset, int HostsEnded, bool ExplorerRestarted,
        List<string> Restarted, List<string> StillRunning)
    {
        public bool DidSomething => GraphicsReset.Count > 0 || HostsEnded > 0 || ExplorerRestarted || Restarted.Count > 0;
    }

    /// <summary>How often one app is ended or restarted for one press of the button, follow-up checks included.</summary>
    internal const int MaxTriesPerApp = 2;

    /// <summary>True when this app may be tried again, and counts the try.</summary>
    internal static bool TryOnceMore(Dictionary<string, int> tries, string key)
    {
        int count = tries.GetValueOrDefault(key);
        if (count >= MaxTriesPerApp) return false;
        tries[key] = count + 1;
        return true;
    }

    /// <summary>
    /// One pass: ends Chromium graphics processes and Windows hosts that start again by themselves, restarts Explorer
    /// (first pass only) and closes and reopens the other apps set to Power saving. Each app at most
    /// <see cref="MaxTriesPerApp"/> times per press. With <paramref name="closeApps"/> off, no app is closed.
    /// </summary>
    private FreeRtxPass FreeRtxHolders(IEnumerable<int> pids, Dictionary<string, int> tries, int request, bool allowExplorer, bool toRtx = false, bool closeApps = true)
    {
        bool CanContinue() => MoveRequestCurrent(request) &&
            RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") == toRtx;
        var holders = ReadHolders(pids);
        var chromiumGpu = holders.Where(h => h.IsChromiumGpu && !IsWindowsProgram(h)
            && !(toRtx && h.Entry is not null && RtxGuard.IsSetToPowerSaving(h.Entry))).ToList();
        bool explorer = allowExplorer && holders.Any(h => h.IsShellExplorer);
        var shellHosts = holders.Where(h => RestartableWindowsHosts.Contains(h.Name)).ToList();
        var chromiumEntries = chromiumGpu.Select(h => h.Entry).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var restart = holders
            .Where(h => closeApps && !h.IsChromiumGpu && !RestartableWindowsHosts.Contains(h.Name)
                && h.Entry is not null && (!chromiumEntries.Contains(h.Entry)
                    || (!toRtx && tries.GetValueOrDefault((h.Path ?? h.Name) + "|graphics") >= MaxTriesPerApp))
                && IsMovableApp(h.Entry, WindowsDir) && ShouldRestartFor(h, toRtx))
            .Select(h => h.Entry!).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(entry => TryOnceMore(tries, entry)).ToList();

        // Chromium apps (Brave, Claude, Steam's web pages, WebView2) draw in a graphics process of their own and start
        // it again by themselves, on the GPU Windows now gives them. Ending only that process moves the app in a
        // second without closing any window.
        var graphicsReset = ResetGraphicsWorkers(chromiumGpu, tries, automatic: false, CanContinue);
        // Windows' Start menu, Search and similar hosts start again by themselves when ended.
        int hostsEnded = 0;
        foreach (var holder in shellHosts)
        {
            if (!CanContinue()) break;
            if (!TryOnceMore(tries, holder.Name)) continue;
            EndProcess(holder.Pid, holder.Name);
            hostsEnded++;
        }
        // Explorer is restarted the way Task Manager does it, unless it is copying files.
        bool explorerRestarted = false;
        if (explorer && CanContinue())
        {
            if (IsExplorerCopyingFiles())
                AppLogger.Info("[Move off RTX] Windows Explorer is copying files; not restarted.");
            else
            {
                RestartExplorer();
                explorerRestarted = true;
            }
        }
        // Everything else is closed the normal way (or with its own quit command) and opened again.
        var (restarted, stillRunning) = restart.Count == 0 ? new AppRestarter.Result(new(), new()) : AppRestarter.Restart(restart, CanContinue);
        // Ending it closes the windows it frames, those on other virtual desktops too.
        if (closeApps && CanContinue() && holders.FirstOrDefault(h => h.Name.Equals(StoreAppFrameHost, StringComparison.OrdinalIgnoreCase)) is { } frames)
        {
            if (IsStoreAppWindowOpen())
                AppLogger.Info("[Move off RTX] A Store app window is open; its frame host was left running.");
            else if (TryOnceMore(tries, frames.Name))
            {
                EndProcess(frames.Pid, frames.Name);
                hostsEnded++;
            }
        }
        return new FreeRtxPass(graphicsReset, hostsEnded, explorerRestarted, restarted, stillRunning);
    }

    /// <summary>
    /// Off the RTX: apps set to Power saving (they come back on Intel). Onto the RTX: apps not set to Power saving by
    /// the user, and not Intel's own graphics software.
    /// </summary>
    private static bool ShouldRestartFor(RtxHolder holder, bool toRtx) =>
        toRtx ? !RtxGuard.IsSetToPowerSaving(holder.Entry!) && !IsIntelSoftware(holder.Path)
              : RtxGuard.IsSetToPowerSaving(holder.Entry!);

    internal static bool IsIntelSoftware(string? path) =>
        path is not null && (path.Contains("\\Intel\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\Intel Corporation\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\AppUp.Intel", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// "Move to RTX", while the RTX drives the screen: what started on Intel (before a switch, or early at sign-in)
    /// keeps drawing there and every frame is copied across. Ends or restarts it the same way Move off RTX does,
    /// in the other direction, then restarts the desktop compositor if it is still on Intel (the screen blinks).
    /// </summary>
    private string MoveToRtxNow(int request)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0)
        {
            if (DateTime.UtcNow > deadline) return LocalizationService.Get("Move_Off_Rtx_Failed");
            Thread.Sleep(100);
        }
        try
        {
            var intel = RtxGuard.IntelAdapterLuids();
            var memory = intel.Count == 0 ? null : RtxGuard.GraphicsMemoryByAdapter();
            if (memory is null) return LocalizationService.Get("Move_Off_Rtx_Failed");
            // Only what really draws on Intel: a browser keeps a few MB there for video while it draws on the RTX.
            // Explorer, the compositor and Windows' hosts move as soon as a real part of them is on Intel.
            var pids = DrawingMostlyOnIntel(memory, intel, WindowsPartPids());
            if (pids.Count == 0) return LocalizationService.Get("Move_To_Rtx_Nothing");

            if (!MoveRequestCurrent(request) || RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != true)
                return LocalizationService.Get("Move_Off_Rtx_Failed");
            if (!HandAppsBackToRtx(request)) return LocalizationService.Get("Move_Off_Rtx_Failed");
            var tries = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pass = FreeRtxHolders(pids, tries, request, allowExplorer: true, toRtx: true);

            // Windows' compositor last: it keeps drawing on the GPU it started on until it restarts.
            bool dwmRestarted = false;
            if (NamesOf(pids).Contains("dwm", StringComparer.OrdinalIgnoreCase) && ScreenOnRtx())
            {
                Thread.Sleep(1500); // let the restarted apps settle first
                if (!MoveRequestCurrent(request) || RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != true)
                    return LocalizationService.Get("Move_Off_Rtx_Failed");
                AppLogger.Info("[Move to RTX] The desktop compositor is on Intel; restarting it.");
                dwmRestarted = RestartDwm();
            }

            Thread.Sleep(3000); // apps and hosts start again
            var left = NamesOf(RtxGuard.GraphicsMemoryByAdapter() is { } after ? DrawingMostlyOnIntel(after, intel) : new List<int>()).Where(n => n is not ("csrss" or "System")).ToList();

            var moved = pass.GraphicsReset.Concat(pass.Restarted)
                .Concat(pass.ExplorerRestarted ? ["Explorer"] : Array.Empty<string>())
                .Concat(pass.HostsEnded > 0 ? [LocalizationService.Get("Move_To_Rtx_WindowsParts")] : Array.Empty<string>())
                .Concat(dwmRestarted ? [LocalizationService.Get("Move_To_Rtx_Compositor")] : Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var parts = new List<string>
            {
                moved.Count > 0 ? LocalizationService.Format("Move_To_Rtx_Done_0", string.Join(", ", moved))
                    : LocalizationService.Get("Move_To_Rtx_Nothing")
            };
            if (pass.StillRunning.Count > 0)
                parts.Add(LocalizationService.Format("Move_To_Rtx_StillOpen_0", string.Join(", ", pass.StillRunning.Distinct(StringComparer.OrdinalIgnoreCase))));
            if (left.Count > 0)
                parts.Add(LocalizationService.Format("Move_To_Rtx_Left_0", string.Join(", ", left)));
            AppLogger.Info($"[Move to RTX] graphics processes {pass.GraphicsReset.Count}, Windows hosts {pass.HostsEnded}, "
                + $"Explorer {(pass.ExplorerRestarted ? "restarted" : "no")}, restarted {pass.Restarted.Count}, still open {pass.StillRunning.Count}, "
                + $"compositor {(dwmRestarted ? "restarted" : "no")}; still on Intel: {(left.Count == 0 ? "nothing" : string.Join(", ", left))}.");
            return string.Join(" ", parts);
        }
        finally { Interlocked.Exchange(ref _rtxGuardChecking, 0); }
    }

    /// <summary>Graphics memory (bytes) a process must have on Intel before it counts as drawing there.</summary>
    internal const ulong IntelDrawingMinBytes = 16UL * 1024 * 1024;

    /// <summary>
    /// Processes drawing mostly on Intel: at least <see cref="IntelDrawingMinBytes"/> of graphics memory there, and
    /// more than on the RTX (as in the fork). For <paramref name="anyPart"/> the first is enough.
    /// </summary>
    internal static List<int> DrawingMostlyOnIntel(IEnumerable<(int Pid, string Luid, ulong Bytes)> memory, ISet<string> intel,
        ISet<int>? anyPart = null)
    {
        var byPid = new Dictionary<int, (ulong Intel, ulong Other)>();
        foreach (var (pid, luid, bytes) in memory)
        {
            byPid.TryGetValue(pid, out var sum);
            byPid[pid] = intel.Contains(luid) ? (sum.Intel + bytes, sum.Other) : (sum.Intel, sum.Other + bytes);
        }
        return byPid.Where(p => p.Value.Intel >= IntelDrawingMinBytes
                && (p.Value.Intel > p.Value.Other || anyPart?.Contains(p.Key) == true))
            .Select(p => p.Key).OrderBy(p => p).ToList();
    }

    /// <summary>Process IDs of the desktop compositor, Explorer and Windows' restartable hosts in this session.</summary>
    private static HashSet<int> WindowsPartPids()
    {
        var pids = new HashSet<int>();
        int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        foreach (var process in System.Diagnostics.Process.GetProcesses())
            using (process)
                try
                {
                    if (process.SessionId == session && (process.ProcessName.ToLowerInvariant() is "dwm" or "explorer"
                        || RestartableWindowsHosts.Contains(process.ProcessName)
                        || process.ProcessName.Equals(StoreAppFrameHost, StringComparison.OrdinalIgnoreCase)))
                        pids.Add(process.Id);
                }
                catch { }
        return pids;
    }

    /// <summary>
    /// Before anything restarts to land on the RTX: takes back what Move off RTX set (Power saving, NVIDIA's preferred
    /// GPU), or the restarted parts would start on Intel again.
    /// </summary>
    private bool HandAppsBackToRtx(int request)
    {
        lock (_rtxGuardGate)
        {
            if (!MoveRequestCurrent(request) || RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != true) return false;
            // Move off RTX also changes these with the guard off, so apply again whatever was last recorded.
            _movedAppsApplied = null;
            _highPerformanceOverridden = null;
            SyncAppsOnIntelLocked(false);
            RestoreNvidiaPreferredGpu();
            return true;
        }
    }

    // ---- Following a switch to the RTX ----

    private static readonly TimeSpan SignInWatch = TimeSpan.FromSeconds(60);
    private int _signInWatchStarted;

    /// <summary>
    /// After a full boot the laptop screen starts on Intel, and NVIDIA's driver moves it to the RTX some seconds after
    /// sign-in: Explorer has started on Intel by then and stays there. Waits for that move, once, then has Windows'
    /// parts follow. Only right after sign-in, never when PreySense is started later.
    /// </summary>
    internal void FollowScreenAfterSignIn()
    {
        if (!ShowMoveOffRtx || Interlocked.Exchange(ref _signInWatchStarted, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await StartedAtSignInAsync()) return;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != true)
                {
                    if (_disposed || watch.Elapsed > SignInWatch) return;
                    await Task.Delay(1000);
                }
                await FollowScreenToRtxAsync("sign-in");
            }
            catch (Exception ex) { AppLogger.Error("[Follow screen] " + ex.Message); }
        });
    }

    /// <summary>
    /// With the screen just moved to the RTX: restarts what still draws mostly on Intel, but only what comes back by
    /// itself (Windows' hosts, browsers' graphics part, Explorer without open folders, the compositor). Closes no app;
    /// the Move to RTX button does the rest. Leaves everything alone while a full-screen app runs.
    /// </summary>
    private async Task FollowScreenToRtxAsync(string reason)
    {
        int request = Volatile.Read(ref _moveOffRtxFollowUp);
        int switches = Volatile.Read(ref _gpuModeSwitches);
        await Task.Delay(2500); // let the switch settle
        // Putting NVIDIA's preferred GPU back talks to its driver, which is left alone for longer after a switch.
        if (TuningStore.GetCurrent().Tuning.RtxGuardNvidiaPreferredGpu is not null && !WaitForGpuSwitchToSettle()) return;
        // A newer switch does its own follow-up.
        if (!MoveRequestCurrent(request) || switches != Volatile.Read(ref _gpuModeSwitches)) return;
        if (_disposed || RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != true || IsFullScreenAppRunning()) return;
        if (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0) return;
        try
        {
            var intel = RtxGuard.IntelAdapterLuids();
            if (intel.Count == 0 || RtxGuard.GraphicsMemoryByAdapter() is not { } memory) return;
            var pids = DrawingMostlyOnIntel(memory, intel);
            if (pids.Count == 0) return;
            bool dwm = NamesOf(pids).Contains("dwm", StringComparer.OrdinalIgnoreCase);
            if (!HandAppsBackToRtx(request)) return;
            bool foldersOpen = FindWindow("CabinetWClass", null) != IntPtr.Zero;
            var pass = FreeRtxHolders(pids, new(StringComparer.OrdinalIgnoreCase), request, allowExplorer: !foldersOpen, toRtx: true, closeApps: false);
            if (dwm)
            {
                await Task.Delay(1000);
                if (!MoveRequestCurrent(request) || switches != Volatile.Read(ref _gpuModeSwitches) ||
                    RtxGuard.IsDesktopScreenOnAdapter("NVIDIA") != true) return;
                dwm = RestartDwm();
            }
            AppLogger.Info($"[Follow screen] After {reason}: graphics processes {pass.GraphicsReset.Count}, Windows hosts {pass.HostsEnded}, "
                + $"Explorer {(pass.ExplorerRestarted ? "restarted" : foldersOpen ? "left (folders open)" : "no")}, compositor {(dwm ? "restarted" : "no")}.");
        }
        finally { Interlocked.Exchange(ref _rtxGuardChecking, 0); }
    }

    /// <summary>After a GPU mode switch, has what still draws on Intel follow the screen, in the background.</summary>
    private void FollowScreenAfterSwitch()
    {
        if (!ShowMoveOffRtx) return;
        _ = Task.Run(async () =>
        {
            try { await FollowScreenToRtxAsync("a GPU switch"); }
            catch (Exception ex) { AppLogger.Error("[Follow screen] " + ex.Message); }
        });
    }

    /// <summary>Waits until no GPU mode switch is running or settling; false when that takes too long.</summary>
    private bool WaitForGpuSwitchToSettle()
    {
        var deadline = DateTime.UtcNow + RtxGuardSwitchSettle + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref _gpuSwitchInProgress) != 0 || GpuSwitchUnsettled())
        {
            if (_disposed || DateTime.UtcNow > deadline) return false;
            Thread.Sleep(250);
        }
        return true;
    }

    /// <summary>
    /// True when PreySense was started by signing in to Windows, once Explorer is there. Explorer's own age says
    /// little: it can start after PreySense, and PreySense restarts it.
    /// </summary>
    private async Task<bool> StartedAtSignInAsync()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        if (!IsSignInStart(SignInTime(), self.StartTime)) return false;
        for (int i = 0; i < 120 && !_disposed; i++)
        {
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("explorer"))
                using (process)
                    try { if (process.SessionId == self.SessionId) return true; } catch { }
            await Task.Delay(500);
        }
        return false;
    }

    internal static bool IsSignInStart(DateTime? signedIn, DateTime started) =>
        signedIn is { } at && started - at < TimeSpan.FromMinutes(2);

    /// <summary>When this Windows session was signed in to; null when Windows doesn't say.</summary>
    internal static DateTime? SignInTime()
    {
        const int currentSession = -1, sessionInfo = 24, logonTimeOffset = 200, size = 216; // WTSINFOW
        if (!WTSQuerySessionInformationW(IntPtr.Zero, currentSession, sessionInfo, out IntPtr info, out int bytes)) return null;
        try
        {
            long time = bytes < size ? 0 : System.Runtime.InteropServices.Marshal.ReadInt64(info, logonTimeOffset);
            return time > 0 ? DateTime.FromFileTime(time) : null;
        }
        finally { WTSFreeMemory(info); }
    }

    /// <summary>True while a game, video or presentation fills the screen (Windows' own notification state).</summary>
    private static bool IsFullScreenAppRunning() =>
        SHQueryUserNotificationState(out int state) == 0 && state is (2 or 3 or 4);

    private static bool IsStoreAppWindowOpen()
    {
        for (IntPtr window = IntPtr.Zero; (window = FindWindowEx(IntPtr.Zero, window, "ApplicationFrameWindow", null)) != IntPtr.Zero;)
            // Windows keeps suspended apps' windows "cloaked": there, but not on screen.
            if (IsWindowVisible(window) && (DwmGetWindowAttribute(window, DwmwaCloaked, out int cloaked, sizeof(int)) != 0 || cloaked == 0))
                return true;
        return false;
    }

    private const int DwmwaCloaked = 14;

    [System.Runtime.InteropServices.DllImport("wtsapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int infoClass, out IntPtr info, out int bytes);
    [System.Runtime.InteropServices.DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? windowName);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    private static List<string> NamesOf(IEnumerable<int> pids)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int pid in pids)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                if (p.Id != Environment.ProcessId && p.SessionId != 0) names.Add(p.ProcessName);
            }
            catch { }
        }
        return names.ToList();
    }

    /// <summary>How often the follow-up checks look, and for how long at most.</summary>
    internal static readonly TimeSpan FollowUpInterval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan FollowUpLimit = TimeSpan.FromMinutes(3);

    private int _moveOffRtxFollowUp;

    /// <summary>
    /// After a press that left the RTX awake: looks again every <see cref="FollowUpInterval"/> for up to
    /// <see cref="FollowUpLimit"/>, freeing apps that went back to it (each still at most twice). Stops when the RTX
    /// is asleep, when the power profile or display mode changes, or on the next press.
    /// </summary>
    private void KeepFreeingRtx(Dictionary<string, int> tries, bool dwmRestarted, int id)
    {
        _ = Task.Run(async () =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int checks = 0;
            try
            {
                while (watch.Elapsed + FollowUpInterval <= FollowUpLimit)
                {
                    await Task.Delay(FollowUpInterval);
                    if (_disposed || id != Volatile.Read(ref _moveOffRtxFollowUp)) return;
                    if (ScreenOnRtx())
                    {
                        AppLogger.Info("[Move off RTX] The screen is on the RTX now; stopped checking.");
                        return;
                    }
                    if (Volatile.Read(ref _gpuSwitchInProgress) != 0 || GpuSwitchUnsettled()) continue;
                    checks++;
                    if (RtxFullyOff())
                    {
                        AppLogger.Info($"[Move off RTX] The RTX is asleep (follow-up check {checks}).");
                        ShowMoveOffRtxStatusFromAnyThread(LocalizationService.Get("Move_Off_Rtx_Off"));
                        return;
                    }
                    if (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0)
                    {
                        AppLogger.Debug(() => $"[Move off RTX] Follow-up check {checks}: RTX Guard is looking; next time.");
                        continue;
                    }
                    FreeRtxPass pass;
                    List<string> holders;
                    try
                    {
                        var luids = RtxGuard.NvidiaAdapterLuids();
                        var pids = luids.Count == 0 ? null : RtxGuard.ProcessesOnAdapters(luids);
                        if (pids is null || pids.Count == 0)
                        {
                            AppLogger.Info($"[Move off RTX] Follow-up check {checks}: nothing is on the RTX; waiting for it to power off.");
                            continue;
                        }
                        lock (_rtxGuardGate)
                        {
                            if (!MoveRequestCurrent(id) || ScreenOnRtx()) return;
                            MoveAppsToIntegrated(pids, overrideHighPerformance: true);
                        }
                        if (!MoveRequestCurrent(id)) return;
                        pass = FreeRtxHolders(pids, tries, id, allowExplorer: false);
                        holders = pass.DidSomething ? new List<string>() : RtxHolderNames();
                        // Restarting it again only helps once something else has let go of the RTX.
                        if (pass.DidSomething) dwmRestarted = false;
                        // Only Windows left (the compositor's memory from when apps used the RTX): restart it once,
                        // as the first pass does, then keep checking until Windows powers the RTX off.
                        if (!pass.DidSomething && !dwmRestarted && MoveRequestCurrent(id) && ShouldRestartDwm(holders) && !ScreenOnRtx())
                        {
                            AppLogger.Info($"[Move off RTX] Follow-up check {checks}: only Windows holds the RTX; restarting the desktop compositor.");
                            dwmRestarted = RestartDwm();
                            continue;
                        }
                    }
                    finally { Interlocked.Exchange(ref _rtxGuardChecking, 0); }
                    if (pass.DidSomething)
                        AppLogger.Info($"[Move off RTX] Follow-up check {checks}: "
                            + string.Join(", ", pass.GraphicsReset.Select(n => n + " (graphics)").Concat(pass.Restarted)
                                .Concat(pass.HostsEnded > 0 ? [$"{pass.HostsEnded} Windows host(s)"] : Array.Empty<string>())) + ".");
                    else
                    {
                        AppLogger.Info($"[Move off RTX] Follow-up check {checks}: no safe restart this pass; remaining: {string.Join(", ", holders)}.");
                    }
                }
                AppLogger.Info("[Move off RTX] Stopped checking after 3 minutes; held by: " + string.Join(", ", RtxHolderNames()));
            }
            catch (Exception ex) { AppLogger.Error("[Move off RTX] follow-up: " + ex.Message); }
        });
    }

    // Passive evidence only. A disabled adapter or D3 on the GPU alone cannot establish power removal.
    internal static bool RtxFullyOff()
    {
        PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
        int? rtx = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE");
        if (rtx != 4) return false;
        int? port = PreySense.Helpers.DeviceHelper.GetDisplayDeviceSlotPowerState("VEN_10DE");
        return RtxPowerSensor.IsPowerDownObserved(rtx, port, RtxPowerSensor.ReadPowered());
    }

    private void ShowMoveOffRtxStatusFromAnyThread(string status)
    {
        if (_dispatcher is null) return;
        _dispatcher.BeginInvoke(async () =>
        {
            int id = Interlocked.Increment(ref _moveOffRtxStatusId);
            MoveOffRtxStatus = status;
            await Task.Delay(MoveOffRtxStatusTime);
            if (id == Volatile.Read(ref _moveOffRtxStatusId)) MoveOffRtxStatus = string.Empty;
        });
    }

    // ---- NVIDIA's global preferred GPU ----

    /// <summary>
    /// Sets NVIDIA's global "Preferred graphics processor" to Integrated, saving what it was. Returns true when it was
    /// changed now (false when it already was Integrated, or the driver couldn't be reached).
    /// </summary>
    private bool SetNvidiaPreferredGpuToIntegrated()
    {
        if (!NvidiaPreferredGpu.TryRead(out var current) || current.IsIntegrated) return false;
        if (!NvidiaPreferredGpu.TrySetIntegrated())
        {
            AppLogger.Error("[Move off RTX] Could not set NVIDIA's preferred graphics processor to Integrated.");
            return false;
        }
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardNvidiaPreferredGpu ??= new()
        {
            McCompat = current.McCompat.Current,
            McCompatWasDefault = current.McCompat.IsDefault,
            RenderingMode = current.RenderingMode.Current,
            RenderingModeWasDefault = current.RenderingMode.IsDefault,
        });
        AppLogger.Info($"[Move off RTX] NVIDIA's preferred graphics processor set to Integrated (was 0x{current.McCompat.Current:X}).");
        return true;
    }

    /// <summary>Puts NVIDIA's global preferred GPU back the way it was before Move off RTX changed it.</summary>
    internal void RestoreNvidiaPreferredGpu()
    {
        var saved = TuningStore.GetCurrent().Tuning.RtxGuardNvidiaPreferredGpu;
        if (saved is null) return;
        var previous = new NvidiaPreferredGpu.Choice(
            new(saved.McCompat, saved.McCompatWasDefault), new(saved.RenderingMode, saved.RenderingModeWasDefault));
        // Only undo our own change: if it was changed again since, leave that choice alone.
        if (!NvidiaPreferredGpu.TryRead(out var now))
        {
            AppLogger.Error("[RTX Guard] NVIDIA preference unavailable. Keeping the saved choice for retry.");
            return;
        }
        bool stillOurs = now.IsIntegrated;
        if (stillOurs && !NvidiaPreferredGpu.TryRestore(previous))
        {
            AppLogger.Error("[RTX Guard] Could not put NVIDIA's preferred graphics processor back.");
            return;
        }
        TuningStore.Update(cfg => cfg.Tuning.RtxGuardNvidiaPreferredGpu = null);
        if (stillOurs) AppLogger.Info($"[RTX Guard] NVIDIA's preferred graphics processor put back (0x{saved.McCompat:X}).");
    }

    // ---- What holds the RTX ----

    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

    /// <summary>How long the RTX gets to fall asleep after the compositor is restarted, and (shorter) before.</summary>
    private static readonly TimeSpan RtxSleepWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FirstRtxSleepWait = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Windows' own background hosts that Windows starts again by itself when they end (as with Task Manager's End
    /// task), and that sometimes start on the RTX and keep it awake.
    /// </summary>
    internal static readonly HashSet<string> RestartableWindowsHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost", "TextInputHost",
        "CrossDeviceResume", "Widgets", "WidgetService", "PhoneExperienceHost", "YourPhoneAppProxyHost",
        // Xbox Game Bar starts again with Win+G; the lock screen app when the PC is locked.
        "GameBar", "GameBarFTServer", "XboxGameBarWidgets", "LockApp",
        // Quick settings and notifications.
        "ShellHost",
    };

    /// <summary>
    /// Draws the window frames of Store apps; Windows starts it again when one opens. Ending it closes those windows,
    /// so it is ended last and only while none is on screen.
    /// </summary>
    internal const string StoreAppFrameHost = "ApplicationFrameHost";

    internal sealed record RtxHolder(int Pid, string Name, string? Path, string? Entry, bool IsChromiumGpu, bool IsShellExplorer, int ParentPid, DateTime Started);

    private static readonly int EnvironmentSessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;

    private static List<RtxHolder> ReadHolders(IEnumerable<int> pids)
    {
        var ids = pids.Distinct().ToList();
        var sampledAt = DateTime.UtcNow;
        var parents = new Dictionary<int, int>();
        var commandLines = new Dictionary<int, string>();
        if (ids.Count > 0)
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process WHERE " + string.Join(" OR ", ids.Select(id => "ProcessId=" + id)));
                foreach (System.Management.ManagementObject row in searcher.Get())
                    using (row)
                    {
                        int id = Convert.ToInt32(row["ProcessId"]);
                        parents[id] = Convert.ToInt32(row["ParentProcessId"]);
                        if (row["CommandLine"] is string commandLine) commandLines[id] = commandLine;
                    }
            }
            catch (Exception ex) { AppLogger.Error("[Move off RTX] Could not read command lines: " + ex.Message); }
        }
        var holders = new List<RtxHolder>();
        foreach (int pid in ids)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId || process.SessionId != EnvironmentSessionId) continue;
                var started = process.StartTime.ToUniversalTime();
                if (started > sampledAt) continue;
                string? path = ImagePath(pid);
                string? entry = path is null ? null : AppEntryFor(process, path, WindowsDir);
                holders.Add(new RtxHolder(pid, process.ProcessName, path, entry,
                    IsChromiumGpuProcess(commandLines.GetValueOrDefault(pid)),
                    path is not null && string.Equals(path, WindowsDir + "explorer.exe", StringComparison.OrdinalIgnoreCase),
                    parents.GetValueOrDefault(pid), started));
            }
            catch { } // gone
        }
        return holders;
    }

    /// <summary>Chromium's graphics process (browsers, Electron apps, Steam's web helper, WebView2).</summary>
    internal static bool IsChromiumGpuProcess(string? commandLine) =>
        commandLine is not null && AppRestarter.StripProgram(commandLine).TrimStart()
            .Split([' ', '\t'], 2)[0].Equals("--type=gpu-process", StringComparison.OrdinalIgnoreCase);

    private static bool IsWindowsProgram(RtxHolder holder) =>
        holder.Path is null || holder.Path.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase)
            && !holder.Path.Contains("\\SystemApps\\", StringComparison.OrdinalIgnoreCase);

    private static string FriendlyName(RtxHolder holder) =>
        holder.Entry is not null ? ShortAppName(holder.Entry) : holder.Name;

    /// <summary>
    /// The compositor (dwm) is restarted only when it holds the RTX and every other holder is part of Windows too:
    /// an app still on the RTX would keep it awake anyway.
    /// </summary>
    internal static bool ShouldRestartDwm(IReadOnlyCollection<string> holders) =>
        holders.Contains("dwm", StringComparer.OrdinalIgnoreCase)
        && holders.All(h => ProtectedWindowsPrograms.Contains(h) || h.StartsWith("process ", StringComparison.Ordinal));

    private List<string> ResetGraphicsWorkers(IEnumerable<RtxHolder> workers, Dictionary<string, int> tries, bool automatic, Func<bool>? canContinue = null)
    {
        var reset = new List<string>();
        foreach (var holder in workers)
        {
            try
            {
                using var worker = System.Diagnostics.Process.GetProcessById(holder.Pid);
                if (worker.StartTime.ToUniversalTime() != holder.Started || worker.SessionId != EnvironmentSessionId
                    || worker.MainWindowHandle != IntPtr.Zero || worker.HasExited) continue;
                if (automatic)
                {
                    if (!_rtxGuardActive || _disposed || GpuSwitchUnsettled() || DeferBackgroundNvidiaAccess() || ScreenOnRtx() || RtxFullyOff()) break;
                    using var parent = System.Diagnostics.Process.GetProcessById(holder.ParentPid);
                    if (parent.SessionId != worker.SessionId || parent.StartTime.ToUniversalTime() > holder.Started
                        || !string.Equals(parent.MainModule?.FileName, holder.Path, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (canContinue?.Invoke() == false) break;
                if (!TryOnceMore(tries, (holder.Path ?? holder.Name) + "|graphics")) continue;
                worker.Kill();
                reset.Add(FriendlyName(holder));
                AppLogger.Info($"[RTX] Ended {holder.Name} graphics worker ({holder.Pid}).");
            }
            catch (Exception ex) { AppLogger.Debug(() => $"[RTX] Skipped graphics worker {holder.Pid}: {ex.Message}"); }
        }
        return reset.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void EndProcess(int pid, string what)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            process.Kill();
            AppLogger.Info($"[Move off RTX] Ended {what}; it starts again by itself.");
        }
        catch (Exception ex) { AppLogger.Error($"[Move off RTX] Could not end {what}: {ex.Message}"); }
    }

    private static bool RtxAsleepWithin(TimeSpan wait)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < wait)
        {
            Thread.Sleep(TimeSpan.FromSeconds(2));
            if (RtxFullyOff()) return true;
        }
        return false;
    }

    /// <summary>Names of the processes on the RTX now ("process 123" when unreadable).</summary>
    private static List<string> RtxHolderNames()
    {
        var luids = RtxGuard.NvidiaAdapterLuids();
        var pids = luids.Count == 0 ? null : RtxGuard.ProcessesOnAdapters(luids);
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int pid in pids ?? new HashSet<int>())
        {
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); names.Add(p.ProcessName); }
            catch { names.Add("process " + pid); }
        }
        return names.ToList();
    }

    /// <summary>
    /// Restarts Windows' desktop compositor in this session; Windows starts it again by itself. Never during a GPU mode
    /// switch: returns false then.
    /// </summary>
    private bool RestartDwm()
    {
        if (Volatile.Read(ref _gpuSwitchInProgress) != 0)
        {
            AppLogger.Info("[Move off RTX] A GPU mode switch is running; the desktop compositor was not restarted.");
            return false;
        }
        WatchBatteryRefreshRate();
        int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("dwm"))
            using (process)
                try { if (process.SessionId == session) process.Kill(); }
                catch (Exception ex) { AppLogger.Error("[Move off RTX] dwm: " + ex.Message); }
        for (int waited = 0; waited < 40; waited++)
        {
            Thread.Sleep(250);
            if (System.Diagnostics.Process.GetProcessesByName("dwm").Any(p => { using (p) try { return p.SessionId == session; } catch { return false; } }))
            {
                // The new compositor starts at the rate saved in Windows.
                if (IsAutoRefreshRateEnabled && !IsAcConnected) TriggerDisplayStateRefresh(2000);
                return true;
            }
        }
        AppLogger.Error("[Move off RTX] dwm hasn't come back after 10 s.");
        return true;
    }

    /// <summary>
    /// Restarts Windows Explorer as Task Manager's Restart does: ends it, and Windows starts the shell again by itself,
    /// as the user (started here if it hasn't come back after 5 s). Open folder windows close.
    /// </summary>
    private static void RestartExplorer()
    {
        int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("explorer"))
            using (process)
                try { if (process.SessionId == session) process.Kill(); } catch { }
        for (int waited = 0; waited < 20; waited++)
        {
            Thread.Sleep(250);
            if (System.Diagnostics.Process.GetProcessesByName("explorer").Any(p => { using (p) try { return p.SessionId == session; } catch { return false; } }))
            {
                AppLogger.Info("[Move off RTX] Restarted Windows Explorer.");
                return;
            }
        }
        AppLogger.Error("[Move off RTX] Windows Explorer hasn't come back after 5 s; starting it.");
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true }); }
        catch (Exception ex) { AppLogger.Error("[Move off RTX] Could not start Windows Explorer: " + ex.Message); }
    }

    /// <summary>True while Explorer shows a file operation (copy, move, delete): its progress window.</summary>
    private static bool IsExplorerCopyingFiles() => FindWindow("OperationStatusWindow", null) != IntPtr.Zero;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);
}
