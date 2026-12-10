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

    /// <summary>Shown on laptops with an NVIDIA GPU, in the real app only.</summary>
    public bool ShowMoveOffRtx => _showMoveOffRtx ??=
        RtxGuardEnabledHere && PreySense.Helpers.DeviceHelper.HasSingleNvidiaDisplayAdapter();

    private bool CanMoveOffRtx() => !IsMovingOffRtx;

    [RelayCommand(CanExecute = nameof(CanMoveOffRtx))]
    private async Task MoveOffRtxAsync()
    {
        if (!RtxGuardEnabledHere) return;
        IsMovingOffRtx = true;
        string status;
        try
        {
            status = await Task.Run(MoveOffRtxNow);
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

    private string MoveOffRtxNow()
    {
        if (PreySense.Helpers.DeviceHelper.ReadNvidiaDisplayDisabled() == true)
            return LocalizationService.Get("Move_Off_Rtx_Asleep");

        bool? ecPowered = RtxPowerSensor.ReadPowered();
        bool awake = false;
        if (ecPowered != false)
        {
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            awake = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") == 1;
        }
        if (!awake) return LocalizationService.Get("Move_Off_Rtx_Asleep");
        if (ScreenOnRtx()) return LocalizationService.Get("Move_Off_Rtx_Screen");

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
            var (moved, leftAlone) = MoveAppsToIntegrated(pids, overrideHighPerformance: true);
            var leftOn = leftAlone.Where(entry => !RtxGuard.IsSetToPowerSaving(entry)).ToList();

            // 2. Sort what holds the RTX: Chromium graphics processes, Windows' own programs, and apps to restart.
            var holders = ReadHolders(pids);
            var chromiumGpu = holders.Where(h => h.IsChromiumGpu && !IsWindowsProgram(h)).ToList();
            bool explorer = holders.Any(h => h.IsShellExplorer);
            var shellHosts = holders.Where(h => RestartableWindowsHosts.Contains(h.Name)).ToList();
            var chromiumEntries = chromiumGpu.Select(h => h.Entry).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var restart = holders
                .Where(h => !h.IsChromiumGpu && !RestartableWindowsHosts.Contains(h.Name)
                    && h.Entry is not null && !chromiumEntries.Contains(h.Entry)
                    && IsMovableApp(h.Entry, WindowsDir) && RtxGuard.IsSetToPowerSaving(h.Entry))
                .Select(h => h.Entry!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Chromium apps (Brave, Claude, Steam's web pages, WebView2) draw in a graphics process of their own and
            // start it again by themselves, on the GPU Windows now gives them. Ending only that process moves the app
            // in a second without closing any window.
            foreach (var holder in chromiumGpu)
                EndProcess(holder.Pid, holder.Name + " (graphics process)");
            // Windows' Start menu, Search and similar hosts start again by themselves when ended.
            foreach (var holder in shellHosts)
                EndProcess(holder.Pid, holder.Name);
            // Explorer is restarted the way Task Manager does it, unless it is copying files.
            bool explorerRestarted = false;
            if (explorer)
            {
                if (IsExplorerCopyingFiles())
                    AppLogger.Info("[Move off RTX] Windows Explorer is copying files; not restarted.");
                else
                {
                    RestartExplorer();
                    explorerRestarted = true;
                }
            }
            // Everything else is closed the normal way and opened again.
            var (restarted, stillRunning) = restart.Count == 0 ? new AppRestarter.Result(new(), new()) : AppRestarter.Restart(restart);

            // 3. Give the RTX time to fall asleep. When only Windows' compositor still holds it (memory left from when
            // the RTX drove the screen), restart the compositor once: the screen blinks and Windows starts it again.
            bool asleep = RtxAsleepWithin(RtxSleepWait);
            var remaining = asleep ? new List<string>() : RtxHolderNames();
            if (!asleep && ShouldRestartDwm(remaining) && !ScreenOnRtx())
            {
                AppLogger.Info("[Move off RTX] Only Windows holds the RTX; restarting the desktop compositor.");
                RestartDwm();
                asleep = RtxAsleepWithin(RtxSleepWait);
                remaining = asleep ? new List<string>() : RtxHolderNames();
            }

            var parts = new List<string>
            {
                asleep ? LocalizationService.Get("Move_Off_Rtx_Off")
                    : LocalizationService.Format("Move_Off_Rtx_StillOn_0", remaining.Count == 0 ? "?" : string.Join(", ", remaining))
            };
            var quick = chromiumGpu.Select(h => FriendlyName(h)).Concat(restarted)
                .Concat(explorerRestarted ? ["Explorer"] : Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (quick.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_Restarted_0", string.Join(", ", quick)));
            if (stillRunning.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_StillOpen_0", string.Join(", ", stillRunning.Distinct(StringComparer.OrdinalIgnoreCase))));
            if (leftOn.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_AlreadySet_0", Names(leftOn)));

            AppLogger.Info($"[Move off RTX] moved {moved.Count}, graphics processes {chromiumGpu.Count}, Windows hosts {shellHosts.Count}, "
                + $"Explorer {(explorerRestarted ? "restarted" : "no")}, restarted {restarted.Count}, still open {stillRunning.Count}; "
                + (asleep ? "the RTX is asleep." : "the RTX is still awake, held by: " + string.Join(", ", remaining)));
            return string.Join(" ", parts);
        }
        finally
        {
            Interlocked.Exchange(ref _rtxGuardChecking, 0);
        }

        static string Names(IEnumerable<string> entries) =>
            string.Join(", ", entries.Select(ShortAppName).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    // ---- What holds the RTX ----

    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

    /// <summary>How long the RTX gets to fall asleep before the compositor is restarted (and again after).</summary>
    private static readonly TimeSpan RtxSleepWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Windows' own background hosts that Windows starts again by itself when they end (as with Task Manager's End
    /// task), and that sometimes start on the RTX and keep it awake.
    /// </summary>
    internal static readonly HashSet<string> RestartableWindowsHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost", "TextInputHost",
        "CrossDeviceResume", "Widgets", "WidgetService", "PhoneExperienceHost", "YourPhoneAppProxyHost",
    };

    internal sealed record RtxHolder(int Pid, string Name, string? Path, string? Entry, bool IsChromiumGpu, bool IsShellExplorer);

    private static List<RtxHolder> ReadHolders(IEnumerable<int> pids)
    {
        var ids = pids.Distinct().ToList();
        var commandLines = new Dictionary<int, string>();
        if (ids.Count > 0)
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE " + string.Join(" OR ", ids.Select(id => "ProcessId=" + id)));
                foreach (System.Management.ManagementObject row in searcher.Get())
                    using (row)
                        if (row["CommandLine"] is string commandLine) commandLines[Convert.ToInt32(row["ProcessId"])] = commandLine;
            }
            catch (Exception ex) { AppLogger.Error("[Move off RTX] Could not read command lines: " + ex.Message); }
        }
        var holders = new List<RtxHolder>();
        foreach (int pid in ids)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.Id == Environment.ProcessId || process.SessionId == 0) continue;
                string? path = null;
                try { path = process.MainModule?.FileName; } catch { }
                string? entry = path is null ? null : AppEntryFor(process, path, WindowsDir);
                holders.Add(new RtxHolder(pid, process.ProcessName, path, entry,
                    IsChromiumGpuProcess(commandLines.GetValueOrDefault(pid)),
                    path is not null && string.Equals(path, WindowsDir + "explorer.exe", StringComparison.OrdinalIgnoreCase)));
            }
            catch { } // gone
        }
        return holders;
    }

    /// <summary>Chromium's graphics process (browsers, Electron apps, Steam's web helper, WebView2).</summary>
    internal static bool IsChromiumGpuProcess(string? commandLine) =>
        commandLine is not null && commandLine.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase);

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
            if (RtxPowerSensor.ReadPowered() == false) return true;
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            if (PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") is int state && state != 1) return true;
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

    /// <summary>Restarts Windows' desktop compositor in this session; Windows starts it again by itself.</summary>
    private static void RestartDwm()
    {
        int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("dwm"))
            using (process)
                try { if (process.SessionId == session) process.Kill(); }
                catch (Exception ex) { AppLogger.Error("[Move off RTX] dwm: " + ex.Message); }
        for (int waited = 0; waited < 40; waited++)
        {
            Thread.Sleep(250);
            if (System.Diagnostics.Process.GetProcessesByName("dwm").Any(p => { using (p) try { return p.SessionId == session; } catch { return false; } }))
                return;
        }
        AppLogger.Error("[Move off RTX] dwm hasn't come back after 10 s.");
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
