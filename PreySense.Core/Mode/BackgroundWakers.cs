using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PreySense.Gpu;

namespace PreySense.Mode;

/// <summary>
/// Background programs seen waking the RTX on battery, paused by Battery Max and given back when it ends:
/// Office's and NVIDIA's scheduled updaters (each run opens the graphics adapters), Intel Graphics Software (its
/// service and tray app look at every adapter when they start), and Chromium's DirectX 12 info collection in WebView2
/// apps (WhatsApp, Widgets, Phone Link, Office): a separate GPU process that opens every adapter shortly after start.
/// </summary>
public static class BackgroundWakers
{
    // ---- Scheduled tasks ----

    private const string OfficeFolder = @"\Microsoft\Office\";

    /// <summary>NVIDIA's own tasks in the root folder (their names end in a GUID that changes per install).</summary>
    private static readonly string[] NvidiaTaskPrefixes =
    [
        @"\NvDriverUpdateCheckDaily", @"\NVIDIA App SelfUpdate", @"\NvTmRep", @"\NvTmMon", @"\NvProfileUpdater",
        @"\NvNodeLauncher", @"\NvBatteryBoostCheckOnLogon",
    ];

    /// <summary>Whether Battery Max pauses this task (its full path, e.g. \Microsoft\Office\Office Feature Updates).</summary>
    public static bool IsPausedTask(string path) =>
        path.StartsWith(OfficeFolder, StringComparison.OrdinalIgnoreCase)
        || NvidiaTaskPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Disables the enabled tasks Battery Max pauses; returns their paths, to enable again later.</summary>
    public static List<string> PauseTasks()
    {
        var paused = new List<string>();
        ForEachTask((path, task) =>
        {
            if (!IsPausedTask(path) || !(bool)task.Enabled) return;
            task.Enabled = false;
            paused.Add(path);
        });
        if (paused.Count > 0) AppLogger.Log($"[Battery Max] Paused {paused.Count} Office/NVIDIA background tasks.");
        return paused;
    }

    /// <summary>Enables the given tasks again; one enabled or removed since is left as it is.</summary>
    public static void ResumeTasks(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0) return;
        var wanted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        int resumed = 0;
        ForEachTask((path, task) =>
        {
            if (!wanted.Contains(path) || (bool)task.Enabled) return;
            task.Enabled = true;
            resumed++;
        });
        AppLogger.Log($"[Battery Max] Resumed {resumed} Office/NVIDIA background tasks.");
    }

    /// <summary>Visits the root and Office task folders through Windows' Task Scheduler (names, not translated text).</summary>
    private static void ForEachTask(Action<string, dynamic> visit)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("No Task Scheduler.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        foreach (string folderPath in new[] { @"\", OfficeFolder.TrimEnd('\\') })
        {
            dynamic folder;
            try { folder = service.GetFolder(folderPath); }
            catch { continue; } // Office isn't installed
            dynamic tasks = folder.GetTasks(0);
            int count = tasks.Count;
            for (int index = 1; index <= count; index++) // COM collection: 1-based
            {
                dynamic task = tasks.Item(index);
                string path = task.Path;
                try { visit(path, task); }
                catch (Exception ex) { AppLogger.Error($"[Battery Max] Task {path}: {ex.Message}"); }
            }
        }
    }

    // ---- Intel Graphics Software ----

    public const string IntelGraphicsService = "IntelGraphicsSoftwareService";
    private static readonly string[] IntelGraphicsApps = ["IntelGraphicsSoftware", "IntelGraphicsSoftware.Overlay"];

    /// <summary>Stops Intel Graphics Software's service and closes its tray app. True when the service was running.</summary>
    public static bool StopIntelGraphicsSoftware()
    {
        bool stopped = RtxGuard.StopServices([IntelGraphicsService]).Count > 0;
        foreach (string name in IntelGraphicsApps)
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    try { process.Kill(); }
                    catch { } // already gone
                }
        return stopped;
    }

    /// <summary>Starts its service again; the service brings its tray app back at the next sign-in. False: try again later.</summary>
    public static bool StartIntelGraphicsSoftware() => RtxGuard.StartServices([IntelGraphicsService]).Count == 0;

    // ---- WebView2's DirectX 12 info collection ----

    public const string WebView2ArgumentsVariable = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
    public const string SkipDx12InfoFlag = "--disable-gpu-process-for-dx12-info-collection";

    /// <summary>The arguments with the flag added, keeping any the user already set (space-separated).</summary>
    public static string WithSkipDx12Info(string? current)
    {
        if (string.IsNullOrWhiteSpace(current)) return SkipDx12InfoFlag;
        bool present = current.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals(SkipDx12InfoFlag, StringComparison.OrdinalIgnoreCase));
        return present ? current : current.TrimEnd() + " " + SkipDx12InfoFlag;
    }

    /// <summary>Only undo what PreySense wrote: a value the user changed since is left as they set it.</summary>
    public static bool ShouldRestoreWebView2(string? current, string? original) =>
        current != original && current == WithSkipDx12Info(original);

    public static string? ReadWebView2Arguments() =>
        Environment.GetEnvironmentVariable(WebView2ArgumentsVariable, EnvironmentVariableTarget.User);

    public static void WriteWebView2Arguments(string? value) =>
        Environment.SetEnvironmentVariable(WebView2ArgumentsVariable, value, EnvironmentVariableTarget.User);
}
