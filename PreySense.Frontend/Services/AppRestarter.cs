using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using PreySense.Gpu;

namespace PreySense.Frontend.Services;

/// <summary>
/// Restarts apps so a new graphics preference takes effect (Windows reads it only when an app starts). Each app is
/// asked to close the normal way, as if its windows' X was clicked, so it can save its work or ask to; nothing is
/// killed. An app still running after the wait is left as it is. Apps are started again through the desktop's
/// Explorer, so they run as the user, not with PreySense's administrator rights. Chromium browsers (Brave, Chrome,
/// Edge…) are started with their last session, so their tabs come back.
/// </summary>
internal static class AppRestarter
{
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(15);
    /// <summary>Steam takes longer to quit: it closes its web helpers and saves first.</summary>
    private static readonly TimeSpan OwnQuitWait = TimeSpan.FromSeconds(30);

    internal readonly record struct Result(List<string> Restarted, List<string> StillRunning);

    /// <summary>Restarts the apps behind these entries (program paths or Store app IDs).</summary>
    public static Result Restart(IEnumerable<string> entries, Func<bool>? canContinue = null)
    {
        var restarted = new List<string>();
        var stillRunning = new List<string>();
        int session = Process.GetCurrentProcess().SessionId;

        foreach (var app in Group(entries))
        {
            // Finish reopening any app already closed, then stop before touching the next one.
            if (canContinue?.Invoke() == false) break;
            try
            {
                var processes = app.FindProcesses(session);
                try
                {
                if (processes.Count == 0) continue;
                var pids = processes.Select(p => p.Id).ToHashSet();
                var launches = app.LaunchCommands(processes);
                // An app that only hides to the tray when its window closes, but has a quit command of its own.
                if (app.OwnQuit is { } own)
                {
                    bool quit = ShellLauncher.Start(own.File, own.QuitArgs) && WaitForExit(processes, OwnQuitWait);
                    if (!quit)
                    {
                        stillRunning.Add(app.Name);
                        AppLogger.Info($"[Move off RTX] {app.Name} didn't quit when asked.");
                        continue;
                    }
                    if (ShellLauncher.Start(own.File, own.StartArgs)) restarted.Add(app.Name);
                    AppLogger.Info($"[Move off RTX] {app.Name}: quit with its own command and started again.");
                    continue;
                }
                int closed = CloseWindows(pids);
                if (app.EndsSafely && (closed == 0 || !WaitForExit(processes, CloseWait)))
                {
                    // Hides to the tray instead of quitting, and keeps nothing that ending it would lose.
                    foreach (var process in processes)
                        try { if (!process.HasExited) process.Kill(); } catch { }
                    if (!WaitForExit(processes, TimeSpan.FromSeconds(5)))
                    {
                        stillRunning.Add(app.Name);
                        continue;
                    }
                    bool reopened = false;
                    foreach (var (file, args) in launches)
                        reopened |= ShellLauncher.Start(file, args);
                    if (reopened) restarted.Add(app.Name);
                    AppLogger.Info($"[Move off RTX] {app.Name}: ended from the tray and started again.");
                    continue;
                }
                if (closed == 0)
                {
                    stillRunning.Add(app.Name); // nothing to click "close" on (a tray-only app): leave it
                    continue;
                }
                bool exited = WaitForExit(processes, CloseWait);
                if (!exited)
                {
                    // Still open, e.g. asking to save. Its windows may be gone (a browser left running in the
                    // background), so start it again to give them back; it keeps its old GPU until it fully quits.
                    stillRunning.Add(app.Name);
                    if (processes.Any(p => { try { return !p.HasExited && p.MainWindowHandle != IntPtr.Zero; } catch { return false; } }))
                        continue;
                }
                bool started = false;
                foreach (var (file, args) in launches)
                    started |= ShellLauncher.Start(file, args);
                if (started && exited) restarted.Add(app.Name);
                AppLogger.Log($"[Move off RTX] {app.Name}: {(exited ? "restarted" : "still running; reopened its windows")}.");
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"[Move off RTX] Could not restart {app.Name}: {ex.Message}");
                stillRunning.Add(app.Name);
            }
        }
        return new(restarted, stillRunning);
    }

    // ---- Which processes make up an app ----

    private abstract class App
    {
        public abstract string Name { get; }
        public abstract List<Process> FindProcesses(int session);
        public abstract List<(string File, string? Args)> LaunchCommands(List<Process> processes);
        /// <summary>The app's own quit and start commands, for an app that hides to the tray instead of closing.</summary>
        public virtual OwnQuitCommand? OwnQuit => null;
        /// <summary>A tray app that may simply be ended when closing its window only hides it.</summary>
        public virtual bool EndsSafely => false;
    }

    /// <summary>
    /// Store apps that hide to the tray and keep nothing locally that ending them would lose (WhatsApp keeps its
    /// messages on its servers and its drafts on disk as you type).
    /// </summary>
    internal static bool EndsSafelyFromTray(string appId) =>
        appId.StartsWith("5319275A.WhatsAppDesktop_", StringComparison.OrdinalIgnoreCase);

    internal sealed record OwnQuitCommand(string File, string QuitArgs, string StartArgs);

    /// <summary>
    /// Apps with a quit command of their own. Steam hides to the tray when its window closes; "-shutdown" asks the
    /// running Steam to quit, and "-silent" starts it again in the tray, as at sign-in.
    /// </summary>
    internal static OwnQuitCommand? OwnQuitFor(IEnumerable<string> programs)
    {
        string? steam = programs.FirstOrDefault(p => string.Equals(Path.GetFileName(p), "steam.exe", StringComparison.OrdinalIgnoreCase));
        return steam is null ? null : new OwnQuitCommand(steam, "-shutdown", "-silent");
    }

    /// <summary>A desktop app: every running program from its install folder (a browser and its helpers).</summary>
    private sealed class DesktopApp(string folder, HashSet<string> programs) : App
    {
        public override string Name => Path.GetFileNameWithoutExtension(programs.First());

        public override OwnQuitCommand? OwnQuit => OwnQuitFor(programs);

        public override List<Process> FindProcesses(int session)
        {
            var found = new List<Process>();
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.SessionId != session || process.Id == Environment.ProcessId) { process.Dispose(); continue; }
                    string? path = process.MainModule?.FileName;
                    if (path is not null && string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(process);
                        continue;
                    }
                }
                catch { } // protected or gone
                process.Dispose();
            }
            return found;
        }

        public override List<(string File, string? Args)> LaunchCommands(List<Process> processes)
        {
            var commandLines = CommandLines(processes.Select(p => p.Id));
            bool chromium = commandLines.Values.Any(c => c.Contains("--type=", StringComparison.OrdinalIgnoreCase));
            var pids = commandLines.Keys.ToHashSet();
            var launches = new List<(string, string?)>();
            foreach (var process in processes)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (path is null || !programs.Contains(path)) continue;
                    if (!commandLines.TryGetValue(process.Id, out string? commandLine)) continue;
                    if (commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase)) continue; // a helper
                    if (ParentId(process.Id) is int parent && pids.Contains(parent)) continue; // started by the app itself
                    var launch = (path, RelaunchArguments(commandLine, chromium));
                    if (!launches.Contains(launch)) launches.Add(launch);
                }
                catch { }
            }
            return launches;
        }
    }

    /// <summary>A Store app: its processes carry its app ID, and it starts again from the Start menu's entry.</summary>
    private sealed class PackagedApp(string appId) : App
    {
        public override string Name => appId.Split('!')[0].Split('_')[0];

        public override List<Process> FindProcesses(int session)
        {
            var found = new List<Process>();
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.SessionId == session && RtxGuard.PackagedAppId(process) == appId)
                    {
                        found.Add(process);
                        continue;
                    }
                }
                catch { }
                process.Dispose();
            }
            return found;
        }

        public override List<(string File, string? Args)> LaunchCommands(List<Process> processes) =>
            [("shell:AppsFolder\\" + appId, null)];

        public override bool EndsSafely => EndsSafelyFromTray(appId);
    }

    private static IEnumerable<App> Group(IEnumerable<string> entries)
    {
        var folders = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var packaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in entries)
        {
            if (RtxGuard.IsPackagedAppId(entry)) { packaged.Add(entry); continue; }
            string? folder = Path.GetDirectoryName(entry);
            if (folder is null) continue;
            if (!folders.TryGetValue(folder, out var programs))
                folders[folder] = programs = new(StringComparer.OrdinalIgnoreCase);
            programs.Add(entry);
        }
        foreach (var (folder, programs) in folders) yield return new DesktopApp(folder, programs);
        foreach (string id in packaged) yield return new PackagedApp(id);
    }

    /// <summary>
    /// The arguments to start an app with again: its own, minus the program path. Chromium browsers also get
    /// --restore-last-session, so the tabs that were open come back.
    /// </summary>
    internal static string? RelaunchArguments(string commandLine, bool chromium)
    {
        string args = StripProgram(commandLine).Trim();
        if (chromium && !args.Contains("--restore-last-session", StringComparison.OrdinalIgnoreCase))
            args = args.Length == 0 ? "--restore-last-session" : "--restore-last-session " + args;
        return args.Length == 0 ? null : args;
    }

    internal static string StripProgram(string commandLine)
    {
        string s = commandLine.TrimStart();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end < 0 ? string.Empty : s[(end + 1)..];
        }
        int space = s.IndexOf(' ');
        return space < 0 ? string.Empty : s[(space + 1)..];
    }

    private static Dictionary<int, string> CommandLines(IEnumerable<int> pids)
    {
        var wanted = pids.ToHashSet();
        var result = new Dictionary<int, string>();
        if (wanted.Count == 0) return result;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE " + string.Join(" OR ", wanted.Select(p => $"ProcessId = {p}")));
            foreach (ManagementObject row in searcher.Get())
            {
                using (row)
                {
                    int pid = Convert.ToInt32(row["ProcessId"]);
                    if (row["CommandLine"] is string commandLine) result[pid] = commandLine;
                }
            }
        }
        catch (Exception ex) { AppLogger.Error("[Move off RTX] Could not read command lines: " + ex.Message); }
        return result;
    }

    private static int? ParentId(int pid)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (ManagementObject row in searcher.Get())
                using (row) return Convert.ToInt32(row["ParentProcessId"]);
        }
        catch { }
        return null;
    }

    // ---- Closing ----

    private const uint WmClose = 0x0010;

    /// <summary>Sends "close" to every visible top-level window of these processes. Returns how many.</summary>
    private static int CloseWindows(HashSet<int> pids)
    {
        var windows = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pids.Contains((int)pid) && IsWindowVisible(hwnd) && GetWindow(hwnd, GwOwner) == IntPtr.Zero)
                windows.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        foreach (var hwnd in windows) PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        return windows.Count;
    }

    private static bool WaitForExit(List<Process> processes, TimeSpan wait)
    {
        var deadline = DateTime.UtcNow + wait;
        foreach (var process in processes)
        {
            try
            {
                int left = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (!process.WaitForExit(left)) return false;
            }
            catch { } // gone already
        }
        return true;
    }

    private const uint GwOwner = 4;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}

/// <summary>
/// Starts a program as the signed-in user, without PreySense's administrator rights: the desktop's own Explorer
/// window runs it (the shell's ShellExecute), the way Windows itself starts apps.
/// </summary>
internal static class ShellLauncher
{
    /// <summary>How long to keep trying while the desktop shell isn't there (Explorer just restarted).</summary>
    private static readonly TimeSpan ShellWait = TimeSpan.FromSeconds(10);

    public static bool Start(string file, string? args)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        while (true)
        {
            bool ok = false;
            var thread = new Thread(() => ok = StartOnSta(file, args, out error)) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(10));
            if (ok) return true;
            if (watch.Elapsed >= ShellWait) break;
            Thread.Sleep(500);
        }
        AppLogger.Error($"[Move off RTX] Could not start {Path.GetFileName(file)}: {error}");
        return false;
    }

    private static bool StartOnSta(string file, string? args, out string? error)
    {
        error = null;
        try
        {
            var shellWindows = (IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidShellWindows)!)!;
            object location = CsidlDesktop; object root = null!;
            object desktop = shellWindows.FindWindowSW(ref location, ref root, SwcDesktop, out _, SwfoNeedDispatch);
            var serviceProvider = (IServiceProvider)desktop;
            Guid service = SidTopLevelBrowser, browserId = typeof(IShellBrowser).GUID;
            if (serviceProvider.QueryService(ref service, ref browserId, out object browserObject) != 0) return false;
            ((IShellBrowser)browserObject).QueryActiveShellView(out IShellView view);
            Guid dispatchId = IidDispatch;
            view.GetItemObject(SvgioBackground, ref dispatchId, out object folderView);
            dynamic shell = ((dynamic)folderView).Application;
            shell.ShellExecute(file, args ?? string.Empty, string.Empty, "open", 1);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message; // the desktop shell may not be back yet: the caller tries again
            return false;
        }
    }

    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SidTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IidDispatch = new("00020400-0000-0000-C000-000000000046");
    private const int CsidlDesktop = 0;
    private const int SwcDesktop = 8;
    private const int SwfoNeedDispatch = 1;
    private const uint SvgioBackground = 0;

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        [PreserveSig] int GetCount();
        [PreserveSig] int Item();
        [PreserveSig] int NewEnum();
        [PreserveSig] int Register();
        [PreserveSig] int RegisterPending();
        [PreserveSig] int Revoke();
        [PreserveSig] int OnNavigate();
        [PreserveSig] int OnActivated();
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In] ref object location, [In] ref object root, int windowClass, out int hwnd, int options);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int InsertMenusSB(IntPtr menu, IntPtr widths);
        [PreserveSig] int SetMenuSB(IntPtr menu, IntPtr shared, IntPtr window);
        [PreserveSig] int RemoveMenusSB(IntPtr menu);
        [PreserveSig] int SetStatusTextSB(IntPtr text);
        [PreserveSig] int EnableModelessSB(int enable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr message, ushort id);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr hwnd);
        [PreserveSig] int SendControlMsg(uint id, uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
        void QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int TranslateAccelerator(IntPtr message);
        [PreserveSig] int EnableModeless(int enable);
        [PreserveSig] int UIActivate(uint state);
        [PreserveSig] int Refresh();
        [PreserveSig] int CreateViewWindow(IntPtr previous, IntPtr settings, IntPtr browser, IntPtr rect, out IntPtr hwnd);
        [PreserveSig] int DestroyViewWindow();
        [PreserveSig] int GetCurrentInfo(IntPtr settings);
        [PreserveSig] int AddPropertySheetPages(uint reserved, IntPtr callback, IntPtr lParam);
        [PreserveSig] int SaveViewState();
        [PreserveSig] int SelectItem(IntPtr pidl, uint flags);
        void GetItemObject(uint item, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object result);
    }
}
