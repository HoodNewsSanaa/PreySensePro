using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PreySense.Core.Configuration;
using PreySense.Frontend.Services;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Fork: one GPU at a time. Running an app on one GPU while the other drives the screen means copying every
/// frame across, which feels slower. So when the GPU tile changes:
/// <list type="bullet">
/// <item>NVIDIA's preferred GPU follows the screen: NVIDIA while the RTX drives it (Advanced Optimus, dGPU Only),
/// otherwise the mode's own Preferred GPU setting;</item>
/// <item>Power saving choices PreySense made are taken back while the RTX drives the screen, and put back after;</item>
/// <item>apps still running on the other GPU are listed, and PreySense offers to restart them so they move.</item>
/// </list>
/// </summary>
public partial class MainViewModel
{
    /// <summary>True when the GPU tile puts the screen on the RTX (Advanced Optimus or BIOS dGPU Only).</summary>
    private bool ScreenOnRtxSelected()
    {
        try
        {
            if (IsBiosDiscreteGpuActive) return true;
            // Fork: the screen itself first. The saved GPU mode goes stale when the mode is switched with NVIDIA's
            // own tools (or by Auto); PreySense then kept apps on Intel while the RTX drove the screen, and every
            // frame those apps drew had to be copied across (laggy scrolling in NVIDIA GPU only mode).
            return ScreenOnRtx(PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA"),
                ConfigurationService.Instance.GetCurrent().Session.GpuModePreference);
        }
        catch { return false; }
    }

    /// <summary>Where the screen is: what Windows reports when it can tell, else the GPU mode PreySense last set.</summary>
    internal static bool ScreenOnRtx(bool? desktopOnNvidia, int gpuModePreference) =>
        desktopOnNvidia ?? gpuModePreference == 2;

    /// <summary>Which GPU drove the screen at the last display change (null before the first look).</summary>
    private bool? _lastScreenOnRtx;

    /// <summary>
    /// Fork: called on every display change. When the screen has moved to the other GPU without PreySense switching
    /// it (NVIDIA's widget or app, Auto), does what a switch made in PreySense does: re-applies what follows the
    /// screen and offers to restart the apps left drawing on the other GPU.
    /// </summary>
    private void NoticeScreenGpuChange()
    {
        bool? now = PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA");
        if (now is null) return;
        bool? before = _lastScreenOnRtx;
        _lastScreenOnRtx = now;
        if (!ScreenMovedWithoutPreySense(before, now.Value, Volatile.Read(ref _gpuSwitchInProgress) != 0)) return;
        AppLogger.Error($"[GPU follow] The screen moved to {(now.Value ? "the RTX" : "Intel")} outside PreySense; following it.");
        OnGpuModeSwitched();
    }

    internal static bool ScreenMovedWithoutPreySense(bool? before, bool now, bool preySenseSwitching) =>
        before is bool was && was != now && !preySenseSwitching;

    /// <summary>
    /// Set while a switch that puts the screen on the RTX is under way, so everything that follows the screen is
    /// already handed back to the RTX when it takes over (instead of a few seconds after).
    /// </summary>
    private volatile bool _screenMovingToRtx;

    /// <summary>Screen on the RTX right now (never in tests that run without a dispatcher or with a config seam).</summary>
    private bool ScreenOnRtxNow() => TuningConfigurationReader is null && _dispatcher is not null
        && (_screenMovingToRtx || ScreenOnRtxSelected());

    /// <summary>Re-applies everything that follows which GPU drives the screen.</summary>
    private void ApplyScreenFollowingSettings(byte mode)
    {
        // The GPU clock cap and PCIe link saving are for an idle RTX: off while it drives the screen.
        ApplyPcieLinkPowerSavingForMode(mode);
        ApplyGpuClockLockForMode(mode);
        ApplyPreferredGpuForMode(mode);
        ApplyRtxGuardForMode(mode);
    }

    /// <summary>
    /// How long the display is left alone after a GPU switch before NVIDIA's driver is touched again (clock cap,
    /// preferred GPU, PCIe link saving, NVIDIA's services). Doing that while the driver was still moving the screen
    /// over was followed by full system lockups.
    /// </summary>
    internal static readonly TimeSpan GpuSwitchSettleTime = TimeSpan.FromSeconds(6);

    /// <summary>When the last GPU switch ended (Environment.TickCount64), or 0.</summary>
    private long _gpuSwitchEndedAt;

    private void MarkGpuSwitchEnded() => Interlocked.Exchange(ref _gpuSwitchEndedAt, Environment.TickCount64);

    /// <summary>True while a GPU switch is queued or runs, or has ended less than <see cref="GpuSwitchSettleTime"/> ago.</summary>
    private bool GpuSwitchUnsettled()
    {
        if (Volatile.Read(ref _gpuSwitchInProgress) != 0 || _gpuSwitchQueued) return true;
        long ended = Interlocked.Read(ref _gpuSwitchEndedAt);
        return ended != 0 && Environment.TickCount64 - ended < (long)GpuSwitchSettleTime.TotalMilliseconds;
    }

    /// <summary>Waits (at most a minute) until no GPU switch is running and the display has had time to settle.</summary>
    private async Task WaitForGpuSwitchToSettleAsync()
    {
        await Task.Delay(250); // the switch marks its end after this is called
        for (int waited = 0; GpuSwitchUnsettled() && waited < 240 && !_disposed; waited++)
            await Task.Delay(250);
    }

    /// <summary>Blocking version for background threads (mode extras).</summary>
    private void WaitForGpuSwitchToSettle()
    {
        for (int waited = 0; GpuSwitchUnsettled() && waited < 240 && !_disposed; waited++)
            Thread.Sleep(250);
    }

    /// <summary>The preferred GPU to use now: NVIDIA while the RTX drives the screen, else the mode's own setting.</summary>
    internal int? EffectivePreferredGpu(TuningConfig tuning, byte mode)
    {
        if (ScreenOnRtxNow())
            return (int)NvidiaPreferredGpu.Nvidia;
        if (BatteryMaxOnIntel(mode)) return (int)NvidiaPreferredGpu.Integrated;
        return ProfileForMode(tuning, mode).PreferredGpu;
    }

    private int _gpuFollowGeneration;

    /// <summary>Called after a GPU tile switch: re-applies what follows the GPU, then offers to move stragglers.</summary>
    private void OnGpuModeSwitched()
    {
        byte mode = ActivePowerMode;
        int generation = Interlocked.Increment(ref _gpuFollowGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                // Called while the switch still holds the display: nothing touches NVIDIA's driver until it's done.
                await WaitForGpuSwitchToSettleAsync();
                if (_disposed) return;
                ApplyScreenFollowingSettings(mode);
                await Task.Delay(TimeSpan.FromSeconds(2)); // let apps redraw
                if (generation != Volatile.Read(ref _gpuFollowGeneration) || _disposed) return;
                bool toRtx = ScreenOnRtxSelected();
                int preference = ConfigurationService.Instance.GetCurrent().Session.GpuModePreference;
                if (!toRtx && preference == 1)
                {
                    // Auto: offer only when it has put the screen on the RTX; on Intel the RTX guard moves apps.
                    if (PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA") != true) return;
                    toRtx = true;
                }
                await OfferToMoveStragglersAsync(toRtx, ask: toRtx || !AutoMoveAppsOffRtxFor(mode));
            }
            catch (Exception ex) { AppLogger.Error("[GPU follow] " + ex.Message); }
        });
    }

    /// <summary>How a mode moves apps between the GPUs: <see cref="AppMoveAsk"/>, <see cref="AppMoveAuto"/> or <see cref="AppMoveNever"/>.</summary>
    internal const int AppMoveAsk = 0, AppMoveAuto = 1, AppMoveNever = 2;

    internal int AppMoveForModeIndex(int modeIndex) => AppMoveFrom(SavedTuningMode(modeIndex).AutoMoveAppsOffRtx);

    private static int AppMoveFrom(bool? setting) => setting switch { true => AppMoveAuto, false => AppMoveNever, _ => AppMoveAsk };

    internal void SetAppMoveForModeIndex(int modeIndex, int choice)
    {
        byte mode = ModeIndexToByte(modeIndex);
        bool? value = choice switch { AppMoveAuto => true, AppMoveNever => false, _ => null };
        TuningStore.Update(cfg => ProfileForMode(cfg.Tuning, mode).AutoMoveAppsOffRtx = value);
    }

    /// <summary>Fork: true when the mode is set to never move apps between the GPUs (no prompt, no restarts).</summary>
    private bool NeverMoveAppsFor(byte mode)
    {
        try { return ProfileForMode((TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning, mode).AutoMoveAppsOffRtx == false; }
        catch { return false; }
    }

    /// <summary>Fork: true when the mode restarts the apps still on the RTX without asking when it's switched to.</summary>
    private bool AutoMoveAppsOffRtxFor(byte mode)
    {
        try { return ProfileForMode((TuningConfigurationReader?.Invoke() ?? TuningStore.GetCurrent()).Tuning, mode).AutoMoveAppsOffRtx == true; }
        catch { return false; }
    }

    /// <summary>Called once a mode switch is confirmed: a mode set to move apps automatically does so a few seconds later.</summary>
    private void MoveAppsOffRtxIfModeWantsIt(byte mode)
    {
        if (AutoMoveAppsOffRtxFor(mode)) OfferToMoveOffRtxSoon();
    }

    /// <summary>
    /// Called when a mode starts keeping apps on Intel (RTX guard or Integrated graphics preferred, screen on Intel):
    /// a few seconds later, apps still holding the RTX are listed and PreySense offers to restart them on Intel.
    /// </summary>
    private void OfferToMoveOffRtxSoon()
    {
        if (TuningConfigurationReader is not null || _dispatcher is null) return; // tests
        int generation = Interlocked.Increment(ref _gpuFollowGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3)); // let the mode switch finish first
                if (generation != Volatile.Read(ref _gpuFollowGeneration) || _disposed) return;
                if (ScreenOnRtxNow() || PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA") != false) return;
                await OfferToMoveStragglersAsync(toRtx: false, ask: !AutoMoveAppsOffRtxFor(ActivePowerMode));
            }
            catch (Exception ex) { AppLogger.Error("[GPU follow] " + ex.Message); }
        });
    }

    /// <param name="ask">False for a mode set to move apps off the RTX automatically: they are restarted without a
    /// prompt (each is closed as with its own close button, so an app with unsaved work can still keep itself open).</param>
    private async Task OfferToMoveStragglersAsync(bool toRtx, bool ask = true)
    {
        if (NeverMoveAppsFor(ActivePowerMode))
        {
            AppLogger.Log($"[GPU follow] {GetModeTitle(ActivePowerMode)} is set not to move apps between the GPUs.");
            return;
        }
        var nvidia = RtxGuard.NvidiaAdapterLuids();
        if (nvidia.Count == 0) return;
        var pairs = RtxGuard.ProcessesByAdapter();
        if (pairs is null) return;

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        var stragglers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // exe path → name
        var byHand = new SortedSet<string>(StringComparer.OrdinalIgnoreCase); // can't be restarted from here
        foreach (int pid in StragglerPids(pairs, nvidia, toRtx, toRtx ? null : RtxGuard.ProcessesOnAdapters(nvidia)))
        {
            string? path = null;
            string? entry = null;
            string processName = "";
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId || process.SessionId == 0) continue;
                processName = process.ProcessName;
                path = process.MainModule?.FileName;
                if (path is not null) entry = AppEntryFor(process, path, windowsDir);
            }
            catch { }
            // Fork: Store apps and Windows' own apps (Settings, …) come as app IDs and restart from the Start menu.
            if (IsMovableApp(entry, windowsDir))
                stragglers[entry!] = RtxGuard.IsPackagedAppId(entry) && processName.Length > 0
                    ? processName : Path.GetFileNameWithoutExtension(entry!);
            else if (ByHandName(path, processName, toRtx) is { } name)
                byHand.Add(name);
        }
        string gpuName = LocalizationService.Translate(toRtx ? "the RTX" : "the integrated GPU");
        string byHandText = byHand.Count == 0 ? "" :
            LocalizationService.Format("Close and reopen these to move them: {0}.", string.Join(", ", byHand));
        if (stragglers.Count == 0)
        {
            if (byHandText.Length > 0) SetDiagnosticFromAnyThread(byHandText);
            return;
        }

        string otherName = LocalizationService.Translate(toRtx ? "the integrated GPU" : "the RTX");
        string message = LocalizationService.Format(
            "These apps are still running on {0}: {1}. Restart them so they move to {2}? They will close and open again, so save your work first.",
            otherName, string.Join(", ", stragglers.Values.Distinct(StringComparer.OrdinalIgnoreCase)), gpuName);
        if (byHandText.Length > 0) message += "\n\n" + byHandText;
        if (ask && !await AskOnUiAsync(message, "Restart apps")) return;
        if (!ask)
            AppLogger.Error("[Move off RTX] Restarting automatically on the integrated GPU: "
                + string.Join(", ", stragglers.Values.Distinct(StringComparer.OrdinalIgnoreCase)));

        // Moving off the RTX while apps are kept on Intel: set them to Power saving first, so they start on Intel.
        // Moving automatically, always: otherwise an app could pick the RTX again as it restarts.
        if (!toRtx && (_movedAppsApplied == true || !ask))
            await Task.Run(() => SetPowerSavingBeforeRestart(stragglers.Keys.ToList()));
        var notRestarted = new List<string>();
        foreach (var (path, name) in stragglers)
            if (!await Task.Run(() => RestartApp(path))) notRestarted.Add(name);
        string result = notRestarted.Count == 0
            ? LocalizationService.Format("Apps restarted on {0}.", gpuName)
            : LocalizationService.Format("Close these from their tray icon to move them: {0}.", string.Join(", ", notRestarted));
        SetDiagnosticFromAnyThread(byHandText.Length > 0 ? result + " " + byHandText : result);
    }

    /// <summary>
    /// Processes on the wrong GPU. Moving to the RTX: those only on Intel. Moving off it: every process with work
    /// or video memory on the RTX (<paramref name="onRtx"/>, the RTX guard's own test), also when it's on Intel
    /// too: with Intel driving the screen, an app drawing on the RTX always has its frames copied to Intel as well.
    /// </summary>
    internal static IEnumerable<int> StragglerPids(IEnumerable<(int Pid, string Luid)> pairs, ISet<string> nvidia,
        bool toRtx, ISet<int>? onRtx)
    {
        if (!toRtx) return onRtx ?? (IEnumerable<int>)Array.Empty<int>();
        var list = pairs.ToList();
        var onTarget = new HashSet<int>(list.Where(p => nvidia.Contains(p.Luid)).Select(p => p.Pid));
        return list.Where(p => !onTarget.Contains(p.Pid)).Select(p => p.Pid).Distinct();
    }

    /// <summary>
    /// The name to show for a program on the wrong GPU that PreySense can't restart (Store apps, Windows Explorer),
    /// or null when it shouldn't be mentioned (the compositor and the rest of Windows, NVIDIA's own programs).
    /// </summary>
    internal static string? ByHandName(string? path, string processName, bool toRtx)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrEmpty(processName) ? Path.GetFileNameWithoutExtension(path) : processName;
        // Explorer drawing the taskbar and folders on Intel while the RTX drives the screen copies every frame across.
        if (toRtx && string.Equals(Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.Translate("Windows Explorer (Task Manager → Restart)");
        return null;
    }

    private void SetPowerSavingBeforeRestart(List<string> paths)
    {
        var moved = new List<string>();
        foreach (string path in paths)
        {
            if (RtxGuard.SetPowerSaving(path)) moved.Add(path);
            else TryOverrideCaughtApp(path); // a choice of its own: switched only if it was High performance
        }
        if (moved.Count == 0) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardMovedApps ??= new();
            foreach (string path in moved)
                if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
        });
    }

    /// <summary>
    /// Closes every window of the app, waits for it to exit, then starts it again as the signed-in user. Takes a
    /// program path, or (fork) the app ID of a Store app or one of Windows' own apps.
    /// </summary>
    private static bool RestartApp(string exePath)
    {
        if (RtxGuard.IsPackagedAppId(exePath)) return RestartPackagedApp(exePath);
        string name = Path.GetFileNameWithoutExtension(exePath);
        List<Process> processes = Process.GetProcessesByName(name).Where(p =>
        {
            try { return string.Equals(p.MainModule?.FileName, exePath, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }).ToList();
        if (processes.Count == 0) return RtxGuard.LaunchAsUser(exePath);
        if (!CloseAndWait(processes, endWindowless: false)) return false; // still running (tray)
        Thread.Sleep(500);
        return RtxGuard.LaunchAsUser(exePath);
    }

    /// <summary>
    /// Fork: restarts a Store app or one of Windows' own apps (Settings, …) by its app ID. Classic Windows Store
    /// apps draw inside Windows' frame host and have no window of their own to close; they are built to be ended at
    /// any time (Windows does so to suspended apps), so those are ended. Started again from their Start menu entry.
    /// </summary>
    private static bool RestartPackagedApp(string appId)
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        var processes = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            bool match = false;
            try
            {
                match = process.SessionId == sessionId && process.Id != Environment.ProcessId
                    && string.Equals(RtxGuard.PackagedAppId(process), appId, StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            if (match) processes.Add(process);
            else process.Dispose();
        }
        if (processes.Count > 0 && !CloseAndWait(processes, endWindowless: true)) return false;
        Thread.Sleep(500);
        return RtxGuard.LaunchAsUser("shell:AppsFolder\\" + appId);
    }

    /// <summary>Posts Close to the processes' visible windows (ending those without one if asked) and waits up to 15 s.</summary>
    private static bool CloseAndWait(List<Process> processes, bool endWindowless)
    {
        var pids = new HashSet<uint>(processes.Select(p => (uint)p.Id));
        var withWindow = new HashSet<uint>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pids.Contains(pid) && IsWindowVisible(hwnd))
            {
                withWindow.Add(pid);
                PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
            return true;
        }, IntPtr.Zero);
        if (endWindowless)
            foreach (var p in processes.Where(p => !withWindow.Contains((uint)p.Id)))
                try { p.Kill(); } catch { }
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        foreach (var p in processes)
        {
            try
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !p.WaitForExit((int)left.TotalMilliseconds))
                {
                    foreach (var rest in processes) rest.Dispose();
                    return false;
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return true;
    }

    private Task<bool> AskOnUiAsync(string message, string confirm)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null) return Task.FromResult(false);
        return app.Dispatcher.InvokeAsync(() =>
        {
            bool previousSuppression = App.SuppressAutoHide;
            App.SuppressAutoHide = true;
            try
            {
                var owner = app.MainWindow is { IsVisible: true } main && main.WindowState != WindowState.Minimized ? main : null;
                var dialog = new Views.CustomModalDialog
                {
                    Owner = owner,
                    Topmost = owner is null,
                    WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                    Title = "PreySense Pro — " + LocalizationService.Translate("Move apps"),
                    HeaderSubtitle = " — " + LocalizationService.Translate("Move apps"),
                    Message = message,
                    ConfirmText = LocalizationService.Translate(confirm),
                    CancelText = LocalizationService.Translate("Not now"),
                    ShowCancelButton = true
                };
                return dialog.ShowDialog() == true;
            }
            finally { App.SuppressAutoHide = previousSuppression; }
        }).Task;
    }

    private void SetDiagnosticFromAnyThread(string message)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess()) DiagnosticMessage = message;
        else _dispatcher.BeginInvoke(() => DiagnosticMessage = message);
    }

    private const uint WmClose = 0x0010;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
