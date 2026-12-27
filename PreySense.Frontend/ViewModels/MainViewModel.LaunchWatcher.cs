using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using PreySense.Frontend.Services;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// Every app on Intel, without picking which: while RTX Guard keeps apps on Intel (guarded, screen on Intel), every
/// program that starts, and every one already running, is set to "Power saving" in Windows' graphics settings the moment
/// it is seen, before it opens a GPU. They join the guard's moved apps, so they come back to their own choice with them
/// (a mode that uses the RTX, or the screen moving to the RTX). Apps with a choice of their own are left to the guard's
/// High performance override; Windows' and NVIDIA's own programs are never touched.
/// </summary>
public partial class MainViewModel
{
    private ManagementEventWatcher? _launchWatcher;
    private volatile bool _launchWatcherOn;
    /// <summary>Entries already looked at while the watcher is on: each app is checked once, not at every start.</summary>
    private readonly HashSet<string> _launchSeen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Process starts, as Windows reports them (needs admin). All properties: System.Management's query parser rejects
    /// a property list here ("Invalid parameter"), which kept the watcher from ever starting.
    /// </summary>
    internal const string ProcessStartQuery = "SELECT * FROM Win32_ProcessStartTrace";

    /// <summary>Starts the watcher when the guard moves apps to Intel. Called under the guard lock.</summary>
    private void StartLaunchWatcherLocked()
    {
        if (_launchWatcherOn) return;
        _launchWatcherOn = true;
        lock (_launchSeen) _launchSeen.Clear();
        try
        {
            var watcher = new ManagementEventWatcher(new WqlEventQuery(ProcessStartQuery));
            watcher.EventArrived += OnProcessStarted;
            _launchWatcher = watcher;
            watcher.Start();
            AppLogger.Log("[RTX Guard] Watching app starts: each one is set to Power saving.");
        }
        catch (Exception ex)
        {
            StopLaunchWatcher();
            AppLogger.Error("[RTX Guard] Can't watch app starts: " + ex.Message);
        }
        // Apps already running start on Intel next time too.
        _ = Task.Run(SetRunningAppsToPowerSaving);
    }

    private void StopLaunchWatcher()
    {
        lock (_launchSeen) _launchWatcherOn = false;
        var watcher = _launchWatcher;
        _launchWatcher = null;
        if (watcher is null) return;
        try
        {
            watcher.EventArrived -= OnProcessStarted;
            watcher.Stop();
            watcher.Dispose();
            AppLogger.Log("[RTX Guard] Stopped watching app starts.");
        }
        catch (Exception ex) { AppLogger.Error("[RTX Guard] Stopping the app-start watch: " + ex.Message); }
    }

    private void OnProcessStarted(object sender, EventArrivedEventArgs e)
    {
        if (!_launchWatcherOn) return;
        try
        {
            int pid = Convert.ToInt32(e.NewEvent["ProcessID"]);
            int session = Convert.ToInt32(e.NewEvent["SessionID"]);
            if (session != EnvironmentSessionId || !ReferenceEquals(sender, _launchWatcher)) return;
            SetLaunchedAppToPowerSaving(pid, started: true);
        }
        catch { } // already gone
    }

    private void SetRunningAppsToPowerSaving()
    {
        int session = Process.GetCurrentProcess().SessionId;
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                if (!_launchWatcherOn) return;
                try { if (process.SessionId == session) SetLaunchedAppToPowerSaving(process.Id, started: false); }
                catch { }
            }
    }

    /// <summary>Sets the program behind this process to Power saving when it has no graphics choice yet.</summary>
    private void SetLaunchedAppToPowerSaving(int pid, bool started)
    {
        if (pid == Environment.ProcessId) return;
        using var process = Process.GetProcessById(pid);
        if (ImagePath(pid) is not string path) return;
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        string entry = AppEntryFor(process, path, windowsDir);
        lock (_launchSeen)
        {
            if (!_launchWatcherOn || !_launchSeen.Add(entry)) return;
            RecordLaunchedAppPreference(entry, windowsDir, started);
        }
    }

    private void RecordLaunchedAppPreference(string entry, string windowsDir, bool started)
    {
        if (!IsMovableApp(entry, windowsDir) || !RtxGuard.SetPowerSaving(entry)) return;
        TuningStore.Update(cfg =>
        {
            var list = cfg.Tuning.RtxGuardMovedApps ??= new();
            if (!list.Contains(entry, StringComparer.OrdinalIgnoreCase)) list.Add(entry);
        });
        AppLogger.Log($"[RTX Guard] {ShortAppName(entry)} {(started ? "started" : "is running")}; set to Power saving.");
    }

    /// <summary>
    /// The program file of a process. Works right after it starts, before its modules are listed (which
    /// Process.MainModule needs).
    /// </summary>
    internal static string? ImagePath(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally { CloseHandle(handle); }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
