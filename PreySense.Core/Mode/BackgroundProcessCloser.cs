using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ServiceProcess;
using PreySense.Core.Configuration;

namespace PreySense.Mode;

/// <summary>
/// Process Lasso-style "keep closed" rules for a power mode: while the mode is active, the listed background programs
/// are closed and kept closed (including each time they start again), and the listed Windows services are stopped and
/// kept stopped until the mode ends (also after a crash, from the persisted list of stopped services). Battery Max uses
/// it for Phone Link and Acer's AICO/Parallax wallpaper stack. Only the current user session is touched, and Windows'
/// shell/security/network services and PreySense itself are never closed even if configured by hand.
/// </summary>
public sealed class BackgroundProcessCloser
{
    public static readonly IReadOnlyList<string> PhoneLinkProcesses =
    [
        "PhoneExperienceHost",
        "CrossDeviceService",
        "CrossDeviceResume",
        "YourPhoneAppProxyHost",
    ];

    public static readonly IReadOnlyList<string> AcerAicoProcesses =
    [
        "AICO Parallax Wallpaper",
        "AICO AC2S",
        "AICO 2 AC2S",
        "AICO Out Painting",
    ];

    /// <summary>Windows 11 Widgets board, Widgets platform runtime and Microsoft Start feed provider.</summary>
    public static readonly IReadOnlyList<string> WidgetProcesses =
    [
        "WidgetBoard",
        "WidgetService",
        "MicrosoftStartFeedProvider",
    ];

    /// <summary>Unused vendor background services Battery Max keeps stopped (DSA, XTU, Killer Analytics, Futuremark).</summary>
    public static readonly IReadOnlyList<string> BatteryMaxUnusedServices =
    [
        "DSAService",
        "DSAUpdateService",
        "XtuService",
        "Killer Analytics Service",
        "Futuremark SystemInfo Service",
    ];

    public static readonly IReadOnlyList<string> AcerAicoServices =
    [
        "AICO_svc",
        "AICO2_svc",
    ];

    /// <summary>
    /// Processes of Acer's OEM background stack that are killed after their services are stopped (leftover children
    /// such as Acer Agent/Hardware/Monitor helpers, PredatorSense, and the AICO service hosts).
    /// </summary>
    public static readonly IReadOnlyList<string> AcerOemProcessNames =
    [
        "PredatorSense", "AcerService", "AcerQuickAccess", "AcerAgentService", "AcerCentralService",
        "AcerHardwareService", "AcerQAAgent", "AcerCCAgent", "AcerDIAgent", "ADESv2Svc", "ADESv2BW",
        "AcerServiceWrapper", "AcerSystemCentralService", "AcerSysMonitorService", "AcerSysHardwareService",
        "AcerEZService", "AcerLightingService", "AICO_svc", "AICO2_svc",
    ];

    private static readonly HashSet<string> ExcludedAcerServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PreySense", "Psched", "IntcAzAudAddService", "DtsApo4Service", "AcerApplicationBaseDriver_Device",
    };

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "Secure System", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "LsaIso", "dwm", "audiodg", "fontdrvhost", "svchost", "conhost", "WUDFHost", "dasHost",
        "WmiPrvSE", "SearchIndexer", "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
        "SecurityHealthHost", "smartscreen", "spoolsv", "ctfmon", "sihost", "explorer", "StartMenuExperienceHost",
        "SearchHost", "SearchApp", "ShellExperienceHost", "TextInputHost", "ApplicationFrameHost", "ShellHost",
        "RuntimeBroker", "dllhost", "taskhostw", "LockApp", "LogonUI", "PreySense", "PreySense.Frontend",
    };

    private static readonly HashSet<string> ProtectedServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "RpcEptMapper", "DcomLaunch", "Power", "PlugPlay", "EventLog", "Schedule", "WinDefend", "wscsvc",
        "gpsvc", "BrokerInfrastructure", "SystemEventsBroker", "CoreMessagingRegistrar", "UserManager", "ProfSvc",
        "SamSs", "KeyIso", "VaultSvc", "Winmgmt", "CryptSvc", "AudioSrv", "Audiosrv", "AudioEndpointBuilder",
        "bthserv", "BFE", "Dhcp", "Dnscache", "nsi", "Themes", "UxSms", "DispBrokerDesktopSvc", "WSearch",
    };

    private readonly object _gate = new();
    private readonly HashSet<string> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _services = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loggedClosed = new(StringComparer.OrdinalIgnoreCase);
    private bool _active;

    public bool IsActive
    {
        get { lock (_gate) return _active; }
    }

    public bool HasProcessTargets
    {
        get { lock (_gate) return _active && _processes.Count > 0; }
    }

    /// <summary>The services this closer should keep stopped, as a snapshot.</summary>
    public IReadOnlyList<string> TargetServices
    {
        get { lock (_gate) return _services.ToList(); }
    }

    /// <summary>The processes this closer should keep closed, as a snapshot.</summary>
    public IReadOnlyList<string> TargetProcesses
    {
        get { lock (_gate) return _processes.ToList(); }
    }

    // ---- Pure rules (unit tested) ----

    /// <summary>A process image name without folder or ".exe", or empty when the input can't be one.</summary>
    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string trimmed = name.Trim();
        try { trimmed = System.IO.Path.GetFileName(trimmed); }
        catch { return string.Empty; }
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^4];
        trimmed = trimmed.Trim();
        if (trimmed.Length is 0 or > 128 || trimmed.IndexOfAny(['\\', '/', ':']) >= 0) return string.Empty;
        return trimmed;
    }

    public static bool IsProtectedProcessName(string? name)
    {
        string normalized = NormalizeProcessName(name);
        return normalized.Length == 0 || ProtectedProcessNames.Contains(normalized);
    }

    public static string NormalizeServiceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string trimmed = name.Trim();
        if (trimmed.Length is 0 or > 256) return string.Empty;
        foreach (char c in trimmed)
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '-' or ' ')) return string.Empty;
        return trimmed;
    }

    public static bool IsProtectedServiceName(string? name)
    {
        string normalized = NormalizeServiceName(name);
        return normalized.Length == 0 || ProtectedServiceNames.Contains(normalized);
    }

    /// <summary>The processes the mode keeps closed (only when its Process Lasso-style process tuning is on).</summary>
    public static IReadOnlyList<string> BuildProcesses(ModeTuningConfig profile)
    {
        if (profile is null || !profile.ApplyProcessTuning) return Array.Empty<string>();
        var list = new List<string>();
        if (profile.ProcessClosePhoneLink) AddAll(list, PhoneLinkProcesses);
        if (profile.ProcessCloseAcerAico) AddAll(list, AcerAicoProcesses);
        if (profile.ProcessClosedApps is { Count: > 0 })
            foreach (string? raw in profile.ProcessClosedApps)
            {
                string name = NormalizeProcessName(raw);
                if (name.Length > 0 && !ProtectedProcessNames.Contains(name)) Add(list, name);
            }
        return list;
    }

    /// <summary>The Windows services the mode keeps stopped (only when its process tuning is on).</summary>
    public static IReadOnlyList<string> BuildServices(ModeTuningConfig profile)
    {
        if (profile is null || !profile.ApplyProcessTuning) return Array.Empty<string>();
        var list = new List<string>();
        if (profile.ProcessCloseAcerAico) AddAll(list, AcerAicoServices);
        if (profile.ProcessClosedServices is { Count: > 0 })
            foreach (string? raw in profile.ProcessClosedServices)
            {
                string name = NormalizeServiceName(raw);
                if (name.Length > 0 && !ProtectedServiceNames.Contains(name)) Add(list, name);
            }
        return list;
    }

    /// <summary>
    /// True when a Windows service belongs to Acer's OEM background stack (Acer*/Predator*/AICO* by service name or
    /// "Acer"/"Predator" in the display name), excluding Windows audio/driver services and PreySense.
    /// </summary>
    public static bool MatchesAcerOemService(string? name, string? displayName)
    {
        string normalized = NormalizeServiceName(name);
        if (normalized.Length == 0 || ProtectedServiceNames.Contains(normalized) || ExcludedAcerServiceNames.Contains(normalized))
            return false;
        return normalized.StartsWith("Acer", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("Predator", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("AICO", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(displayName)
                && (displayName.Contains("Acer", StringComparison.OrdinalIgnoreCase)
                    || displayName.Contains("Predator", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Every Acer OEM service currently installed, discovered from Windows' Service Control Manager.</summary>
    public static IReadOnlyList<string> DiscoverAcerOemServices()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (ServiceController service in ServiceController.GetServices())
            {
                using (service)
                {
                    try
                    {
                        if (MatchesAcerOemService(service.ServiceName, service.DisplayName))
                            found.Add(service.ServiceName);
                    }
                    catch { } // a service vanished or its display name is unreadable
                }
            }
        }
        catch (Exception ex) { AppLogger.Error($"[Process tuning] Could not enumerate Acer services: {ex.Message}"); }
        return found.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AddAll(List<string> list, IEnumerable<string> names)
    {
        foreach (string name in names) Add(list, name);
    }

    private static void Add(List<string> list, string name)
    {
        if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
    }

    // ---- Enforcement ----

    /// <summary>Sets the processes and services to keep closed/stopped while the mode is active; null/empty clears it.</summary>
    public void SetTargets(IEnumerable<string>? processes, IEnumerable<string>? services)
    {
        lock (_gate)
        {
            _processes.Clear();
            _services.Clear();
            if (processes is not null)
                foreach (string name in processes)
                {
                    string normalized = NormalizeProcessName(name);
                    if (normalized.Length > 0 && !ProtectedProcessNames.Contains(normalized)) _processes.Add(normalized);
                }
            if (services is not null)
                foreach (string name in services)
                {
                    string normalized = NormalizeServiceName(name);
                    if (normalized.Length > 0 && !ProtectedServiceNames.Contains(normalized)) _services.Add(normalized);
                }
            _active = _processes.Count > 0 || _services.Count > 0;
            if (!_active) _loggedClosed.Clear();
        }
    }

    public bool IsTargetProcess(string? processName)
    {
        string name = NormalizeProcessName(processName);
        if (name.Length == 0) return false;
        lock (_gate) return _active && _processes.Contains(name);
    }

    /// <summary>Closes one newly started process when its image name is a target. Returns true when it was closed.</summary>
    public bool TryCloseStartedProcess(int pid, string? processName)
    {
        string name = NormalizeProcessName(processName);
        if (pid <= 8 || pid == Environment.ProcessId || name.Length == 0) return false;
        lock (_gate)
        {
            if (!_active || !_processes.Contains(name)) return false;
            return KillProcess(pid, name);
        }
    }

    /// <summary>
    /// Closes every running process in the current session (or <paramref name="sessionId"/>) whose image name is a
    /// target. Returns how many were closed now.
    /// </summary>
    public int CloseRunningProcesses(int? sessionId = null)
    {
        string[] targets;
        lock (_gate)
        {
            if (!_active || _processes.Count == 0) return 0;
            targets = _processes.ToArray();
        }
        var wanted = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
        int session = sessionId ?? Process.GetCurrentProcess().SessionId;
        int self = Environment.ProcessId;
        int closed = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    int processSession = process.SessionId;
                    if (process.Id <= 8 || process.Id == self) continue;
                    if (processSession != session && processSession != 0) continue;
                    string name = NormalizeProcessName(process.ProcessName);
                    if (!wanted.Contains(name) || process.HasExited) continue;
                    process.Kill();
                    closed++;
                    LogClosed(name);
                }
                catch { } // protected or already gone
            }
        }
        return closed;
    }

    private bool KillProcess(int pid, string expectedName)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            int session = process.SessionId;
            if (process.Id == Environment.ProcessId ||
                (session != Process.GetCurrentProcess().SessionId && session != 0)) return false;
            if (!string.Equals(NormalizeProcessName(process.ProcessName), expectedName, StringComparison.OrdinalIgnoreCase))
                return false; // the PID now belongs to another program
            if (process.HasExited) return false;
            process.Kill();
            LogClosed(expectedName);
            return true;
        }
        catch
        {
            return false; // already gone or protected
        }
    }

    private void LogClosed(string name)
    {
        lock (_gate)
        {
            if (!_loggedClosed.Add(name)) return;
        }
        AppLogger.Log($"[Process tuning] Closed {name}; it stays closed while this mode is active.");
    }

    // ---- Services (through Windows' Service Control Manager) ----

    /// <summary>
    /// Stops the running services among <paramref name="names"/> (missing or already stopped ones are skipped) and
    /// waits up to 10 s for each to stop. Returns the names that were asked to stop, to be started again later.
    /// </summary>
    public static List<string> StopServices(IEnumerable<string> names)
    {
        var stopping = new List<string>();
        foreach (string raw in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string name = NormalizeServiceName(raw);
            if (name.Length == 0 || ProtectedServiceNames.Contains(name)) continue;
            try
            {
                using var sc = new ServiceController(name);
                if (sc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending) continue;
                sc.Stop();
                stopping.Add(name);
            }
            catch (InvalidOperationException) { } // not installed
            catch (Exception ex) { AppLogger.Error($"[Process tuning] Could not stop service {name}: {ex.Message}"); }
        }
        if (stopping.Count == 0) return stopping;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        foreach (string name in stopping)
        {
            try
            {
                using var sc = new ServiceController(name);
                var left = deadline - DateTime.UtcNow;
                if (left > TimeSpan.Zero) sc.WaitForStatus(ServiceControllerStatus.Stopped, left);
                AppLogger.Log($"[Process tuning] Stopped service {name}.");
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                AppLogger.Log($"[Process tuning] Service {name} is still stopping.");
            }
            catch (Exception ex) { AppLogger.Error($"[Process tuning] Service {name}: {ex.Message}"); }
        }
        return stopping;
    }

    /// <summary>Asks Windows to start the given services again; services already running are left alone.</summary>
    public static void StartServices(IEnumerable<string> names)
    {
        foreach (string raw in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string name = NormalizeServiceName(raw);
            if (name.Length == 0) continue;
            try
            {
                using var sc = new ServiceController(name);
                if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) continue;
                sc.Start();
                AppLogger.Log($"[Process tuning] Started service {name} again.");
            }
            catch (Exception ex) { AppLogger.Error($"[Process tuning] Could not start service {name}: {ex.Message}"); }
        }
    }
}
