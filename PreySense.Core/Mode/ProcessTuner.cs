using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using PreySense.Core.Hardware;

namespace PreySense.Mode;

/// <summary>What the per-mode background process tuning should do to eligible apps.</summary>
public readonly record struct ProcessTuningSettings(bool EfficiencyMode, bool LowerPriority, bool PreferECores)
{
    public bool Any => EfficiencyMode || LowerPriority || PreferECores;
}

/// <summary>
/// Process Lasso-style background tuning for a power mode: everything that is not currently drawn on top is put into
/// Windows' Efficiency Mode (EcoQoS), lowered to Below Normal priority (only when they are at Normal, so an app that set
/// its own priority is respected) and, on hybrid CPUs, prefer the E-cores. Only the process owning the foreground
/// top-level window (and a Store app hosted in its frame) stays untouched; other windows, browser tabs and helper
/// processes, other desktops and background services (session 0) are tuned. PreySense's own process and Windows'
/// shell/security and essential hardware/audio/display services are never touched. Everything is put back when the mode
/// ends or PreySense quits, and a process gets its old settings back the moment it owns the foreground window, then is
/// tuned again when another window takes over.
/// </summary>
public sealed class ProcessTuner : IDisposable
{
    internal const int NormalPriorityClass = 0x20;
    internal const int BelowNormalPriorityClass = 0x4000;

    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessAccess = ProcessSetInformation | ProcessQueryInformation | ProcessQueryLimitedInformation;
    private const int ProcessPowerThrottling = 4;
    private const uint ThrottleExecutionSpeed = 0x1;
    private const uint Th32csSnapProcess = 0x2;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "Secure System", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "LsaIso", "dwm", "audiodg", "fontdrvhost", "svchost", "conhost", "WUDFHost", "dasHost",
        "WmiPrvSE", "SearchIndexer", "SearchProtocolHost", "SearchFilterHost", "MsMpEng", "NisSrv",
        "MpDefenderCoreService", "SecurityHealthService", "SecurityHealthSystray", "SecurityHealthHost", "smartscreen",
        "spoolsv", "ctfmon", "sihost", "explorer", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "ShellExperienceHost", "TextInputHost", "ApplicationFrameHost", "ShellHost", "RuntimeBroker", "dllhost",
        "taskhostw", "LockApp", "LogonUI", "backgroundTaskHost", "consent", "rundll32", "UserOOBEBroker",
        "SystemSettingsBroker", "CompPkgSrv", "WidgetService", "SgrmBroker", "WUDFCompanionHost", "MoUsoCoreWorker",
        "TiWorker", "TrustedInstaller", "PreySense", "PreySense.Frontend",
        // Display, audio, networking and firmware/EC services whose latency matters even when they are in the background.
        "NVDisplay.Container", "nvcontainer", "RtkAudUService64", "DtsApo4Service", "wireguard",
        "AcerLightingService", "AcerService", "AcerServiceWrapper", "AcerHardwareService", "AcerSysHardwareService",
        "AcerEZSvc", "ADESv2Svc",
    };

    private readonly object _gate = new();
    private readonly Dictionary<int, Adjustment> _adjustments = new();
    private readonly HashSet<int> _suspendedForForeground = new();
    private readonly Func<IReadOnlyDictionary<int, byte>?> _efficiencyClassProvider;
    private ProcessTuningSettings _settings;
    private bool _active;
    private ulong? _eCoreMask;

    public ProcessTuner(Func<IReadOnlyDictionary<int, byte>?>? efficiencyClassProvider = null)
    {
        _efficiencyClassProvider = efficiencyClassProvider ?? CpuEfficiencyTopology.TryReadLogicalProcessorEfficiencyClasses;
    }

    public bool IsActive => _active;

    /// <summary>For tests: the processes PreySense changed, and whether they currently carry a change.</summary>
    internal int ActiveAdjustmentCount { get { lock (_gate) return _adjustments.Count; } }

    /// <summary>Applies the settings to every eligible background process now. Returns how many were changed.</summary>
    public int Apply(ProcessTuningSettings settings)
    {
        int changed;
        lock (_gate)
        {
            RestoreAllLocked();
            _settings = settings;
            if (!settings.Any) return 0;
            _active = true;
            _eCoreMask = settings.PreferECores
                ? BuildECoreMask(_efficiencyClassProvider())
                : null;
            int selfPid = Environment.ProcessId;
            int session = Process.GetCurrentProcess().SessionId;
            var parents = ReadParentMap();
            var active = ReadActivePids();
            changed = 0;
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    int pid = process.Id;
                    if (pid <= 8 || pid == selfPid) continue;
                    try
                    {
                        string name = process.ProcessName;
                        long start = process.StartTime.ToUniversalTime().Ticks;
                        if (!ShouldTune(pid, name, TrySessionId(process), session, active, parents, selfPid))
                            continue;
                        if (ApplyToProcess(pid, name, start, settings)) changed++;
                    }
                    catch { } // protected or already gone
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Tunes one process if the tuning is active and it is an eligible background process (used for newly started
    /// processes). Returns true when it changed something.
    /// </summary>
    public bool TuneProcess(int pid)
    {
        lock (_gate)
        {
            if (!_active || pid <= 8) return false;
            int selfPid = Environment.ProcessId;
            if (pid == selfPid || _adjustments.ContainsKey(pid)) return false;
            try
            {
                using var process = Process.GetProcessById(pid);
                string name = process.ProcessName;
                long start = process.StartTime.ToUniversalTime().Ticks;
                var parents = ReadParentMap();
                var active = ReadActivePids();
                if (!ShouldTune(pid, name, TrySessionId(process), Process.GetCurrentProcess().SessionId,
                        active, parents, selfPid))
                    return false;
                return ApplyToProcess(pid, name, start, _settings);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Called when another window comes to the foreground. An app PreySense had tuned gets its own settings back
    /// while it is in front (or has a visible window), and is tuned again once it goes back to the background.
    /// </summary>
    public void OnForegroundChanged(int foregroundPid, IntPtr foregroundWindow = default)
    {
        lock (_gate)
        {
            if (!_active || foregroundPid <= 0) return;
            var parents = ReadParentMap();
            var active = BuildActivePids(foregroundPid, ReadHostedWindowPids(foregroundWindow, foregroundPid));
            foreach (var adjustment in _adjustments.Values.ToList())
            {
                if (!active.Contains(adjustment.Pid)) continue;
                RestoreAdjustment(adjustment);
                _adjustments.Remove(adjustment.Pid);
                _suspendedForForeground.Add(adjustment.Pid);
            }

            int selfPid = Environment.ProcessId;
            int session = Process.GetCurrentProcess().SessionId;
            foreach (int pid in _suspendedForForeground.ToList())
            {
                if (active.Contains(pid)) continue;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    string name = process.ProcessName;
                    long start = process.StartTime.ToUniversalTime().Ticks;
                    if (!ShouldTune(pid, name, TrySessionId(process), session, active, parents, selfPid))
                        continue;
                    ApplyToProcess(pid, name, start, _settings);
                    _suspendedForForeground.Remove(pid);
                }
                catch
                {
                    _suspendedForForeground.Remove(pid); // the process is gone
                }
            }
        }
    }

    /// <summary>Puts every process's priority, affinity and Efficiency Mode state back the way PreySense found them.</summary>
    public void RestoreAll()
    {
        lock (_gate) RestoreAllLocked();
    }

    public void Dispose() => RestoreAll();

    private void RestoreAllLocked()
    {
        foreach (var adjustment in _adjustments.Values)
            RestoreAdjustment(adjustment);
        _adjustments.Clear();
        _suspendedForForeground.Clear();
        _active = false;
        _settings = default;
        _eCoreMask = null;
    }

    // ---- Pure rules (unit tested) ----

    internal static bool IsProtectedName(string name) =>
        string.IsNullOrWhiteSpace(name) || ProtectedProcessNames.Contains(name);

    /// <summary>
    /// True when the process is not currently drawn on top and may be tuned: any process in the current user session
    /// or a background service (session 0) except the foreground window's process, the processes hosted in its frame,
    /// protected system/hardware processes and PreySense's own tree. Background tabs and helper processes of the
    /// foreground app are not excluded: only the window actually drawn on top is.
    /// </summary>
    internal static bool ShouldTune(int pid, string name, int sessionId, int currentSessionId,
        IReadOnlySet<int> activePids, IReadOnlyDictionary<int, int> parents, int selfPid)
    {
        if (pid <= 8 || pid == selfPid) return false;
        if (sessionId != currentSessionId && sessionId != 0) return false;
        if (IsProtectedName(name) || activePids.Contains(pid)) return false;
        return !IsInTree(pid, selfPid, parents);
    }

    /// <summary>Walks the parent chain from <paramref name="pid"/> up toward its root.</summary>
    internal static bool IsInTree(int pid, int ancestorPid, IReadOnlyDictionary<int, int> parents)
    {
        int current = pid;
        for (int depth = 0; depth < 64; depth++)
        {
            if (current == ancestorPid) return true;
            if (current <= 0 || !parents.TryGetValue(current, out int parent) || parent == current) return false;
            current = parent;
        }
        return false;
    }

    /// <summary>
    /// The affinity mask of the efficiency cores (Windows efficiency class 0; class 1 is the P-cores on this
    /// platform) out of a logical-processor → efficiency-class map, or null when the map can't be used.
    /// </summary>
    internal static ulong? BuildECoreMask(IReadOnlyDictionary<int, byte>? efficiencyClasses)
    {
        if (efficiencyClasses is not { Count: > 0 }) return null;
        ulong mask = 0, all = 0;
        foreach (var (logical, efficiencyClass) in efficiencyClasses)
        {
            if (logical < 0 || logical >= 64) return null;
            all |= 1UL << logical;
            if (efficiencyClass == 0) mask |= 1UL << logical;
        }
        return mask != 0 && mask != all ? mask : null;
    }

    // ---- Win32 process changes ----

    private sealed class Adjustment
    {
        public int Pid;
        public long StartTicks;
        public bool PriorityChanged;
        public int OriginalPriority;
        public int AppliedPriority;
        public bool AffinityChanged;
        public ulong OriginalAffinity;
        public ulong AppliedAffinity;
        public bool EfficiencyChanged;
        public uint OriginalThrottlingStateMask;
        public bool Any => PriorityChanged || AffinityChanged || EfficiencyChanged;
    }

    private bool ApplyToProcess(int pid, string name, long startTicks, ProcessTuningSettings settings)
    {
        IntPtr handle = OpenProcess(ProcessAccess, false, pid);
        if (handle == IntPtr.Zero) return false;
        var adjustment = new Adjustment { Pid = pid, StartTicks = startTicks };
        try
        {
            if (settings.LowerPriority)
            {
                int current = GetPriorityClass(handle);
                if (current == NormalPriorityClass)
                {
                    if (SetPriorityClass(handle, BelowNormalPriorityClass))
                    {
                        adjustment.PriorityChanged = true;
                        adjustment.OriginalPriority = current;
                        adjustment.AppliedPriority = BelowNormalPriorityClass;
                    }
                }
                else if (current == 0)
                {
                    return false;
                }
            }

            if (settings.PreferECores && _eCoreMask is ulong eCoreMask
                && GetProcessAffinityMask(handle, out UIntPtr processMask, out _))
            {
                ulong original = processMask.ToUInt64();
                if (original != 0)
                {
                    ulong reduced = original & eCoreMask;
                    if (reduced == 0) reduced = eCoreMask;
                    if (reduced != original && SetProcessAffinityMask(handle, new UIntPtr(reduced)))
                    {
                        adjustment.AffinityChanged = true;
                        adjustment.OriginalAffinity = original;
                        adjustment.AppliedAffinity = reduced;
                    }
                }
            }

            if (settings.EfficiencyMode)
            {
                var state = new ProcessPowerThrottlingState { Version = 1 };
                if (GetProcessInformation(handle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
                {
                    if ((state.StateMask & ThrottleExecutionSpeed) == 0)
                    {
                        var apply = new ProcessPowerThrottlingState
                        {
                            Version = 1,
                            ControlMask = ThrottleExecutionSpeed,
                            StateMask = ThrottleExecutionSpeed,
                        };
                        if (SetProcessInformation(handle, ProcessPowerThrottling, ref apply, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
                        {
                            adjustment.EfficiencyChanged = true;
                            adjustment.OriginalThrottlingStateMask = state.StateMask;
                        }
                    }
                }
            }

            if (!adjustment.Any) return false;
            if (_adjustments.ContainsKey(pid)) return false;
            _adjustments[pid] = adjustment;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private void RestoreAdjustment(Adjustment adjustment)
    {
        try
        {
            using var process = Process.GetProcessById(adjustment.Pid);
            if (process.StartTime.ToUniversalTime().Ticks != adjustment.StartTicks) return; // a new process with the same PID
        }
        catch
        {
            return;
        }

        IntPtr handle = OpenProcess(ProcessAccess, false, adjustment.Pid);
        if (handle == IntPtr.Zero) return;
        try
        {
            if (adjustment.PriorityChanged && GetPriorityClass(handle) == adjustment.AppliedPriority)
                SetPriorityClass(handle, adjustment.OriginalPriority);

            if (adjustment.AffinityChanged && GetProcessAffinityMask(handle, out UIntPtr processMask, out _)
                && processMask.ToUInt64() == adjustment.AppliedAffinity)
                SetProcessAffinityMask(handle, new UIntPtr(adjustment.OriginalAffinity));

            if (adjustment.EfficiencyChanged)
            {
                var state = new ProcessPowerThrottlingState { Version = 1 };
                if (GetProcessInformation(handle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
                {
                    var restore = new ProcessPowerThrottlingState
                    {
                        Version = 1,
                        ControlMask = ThrottleExecutionSpeed,
                        StateMask = adjustment.OriginalThrottlingStateMask & ThrottleExecutionSpeed,
                    };
                    SetProcessInformation(handle, ProcessPowerThrottling, ref restore, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
                }
            }
        }
        catch { }
        finally { CloseHandle(handle); }
    }

    // ---- Process facts ----

    private static int TrySessionId(Process process)
    {
        try { return process.SessionId; }
        catch { return -1; }
    }

    private static Dictionary<int, int> ReadParentMap()
    {
        var map = new Dictionary<int, int>();
        IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return map;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally { CloseHandle(snapshot); }
        return map;
    }

    internal static int ReadForegroundPid()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(window, out uint pid);
        return (int)pid;
    }

    /// <summary>
    /// PIDs of the processes drawn on top: the foreground window's process plus any other process owning a child
    /// window of it (Store apps whose window is hosted in ApplicationFrameHost). Its background tabs and helpers are
    /// not included.
    /// </summary>
    internal static HashSet<int> ReadActivePids()
    {
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero) return new HashSet<int>();
        GetWindowThreadProcessId(window, out uint foregroundPid);
        return BuildActivePids((int)foregroundPid, ReadHostedWindowPids(window, (int)foregroundPid));
    }

    /// <summary>Other processes that own a child window of the foreground window (a Store app inside its frame).</summary>
    internal static HashSet<int> ReadHostedWindowPids(IntPtr foregroundWindow, int foregroundPid)
    {
        var hosted = new HashSet<int>();
        if (foregroundWindow == IntPtr.Zero) return hosted;
        EnumChildWindows(foregroundWindow, (child, _) =>
        {
            GetWindowThreadProcessId(child, out uint childPid);
            if (childPid != 0 && (int)childPid != foregroundPid) hosted.Add((int)childPid);
            return true;
        }, IntPtr.Zero);
        return hosted;
    }

    /// <summary>The foreground window's process and the processes hosted in child windows of it.</summary>
    internal static HashSet<int> BuildActivePids(int foregroundPid, IEnumerable<int> hostedPids)
    {
        var active = new HashSet<int>();
        if (foregroundPid > 0) active.Add(foregroundPid);
        foreach (int pid in hostedPids)
            if (pid > 0) active.Add(pid);
        return active;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern int GetPriorityClass(IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr process, int priorityClass);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr processAffinityMask, out UIntPtr systemAffinityMask);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(IntPtr process, UIntPtr processAffinityMask);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr process, int informationClass,
        ref ProcessPowerThrottlingState information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass,
        ref ProcessPowerThrottlingState information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
}
