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
    /// <summary>Processes that are (or were last) in front: looked at again once another window takes over.</summary>
    private readonly HashSet<int> _suspendedForForeground = new();
    /// <summary>
    /// The last change made to each process while the tuning is active, kept after it is put back or the process ends:
    /// Windows hands a process's affinity and Below Normal priority down to the programs it starts.
    /// </summary>
    private readonly Dictionary<int, Adjustment> _lineage = new();
    private readonly Func<IReadOnlyDictionary<int, byte>?> _efficiencyClassProvider;
    private readonly Func<int, bool>? _onlyPids;
    private readonly int _selfPid = Environment.ProcessId;
    private ProcessTuningSettings _settings;
    private bool _active;
    private ulong? _eCoreMask;

    public ProcessTuner(Func<IReadOnlyDictionary<int, byte>?>? efficiencyClassProvider = null)
    {
        _efficiencyClassProvider = efficiencyClassProvider ?? CpuEfficiencyTopology.TryReadLogicalProcessorEfficiencyClasses;
    }

    /// <summary>For tests: touches only the given processes, and may treat its own children as ordinary programs.</summary>
    internal ProcessTuner(Func<IReadOnlyDictionary<int, byte>?> efficiencyClassProvider, Func<int, bool> onlyPids, int selfPid)
        : this(efficiencyClassProvider)
    {
        _onlyPids = onlyPids;
        _selfPid = selfPid;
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
            int selfPid = _selfPid;
            int session = Process.GetCurrentProcess().SessionId;
            var parents = ReadParentMap();
            var active = ReadActivePids();
            _suspendedForForeground.UnionWith(active); // tuned once they leave the foreground
            changed = 0;
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    int pid = process.Id;
                    if (pid <= 8 || pid == selfPid || _onlyPids?.Invoke(pid) == false) continue;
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
            int selfPid = _selfPid;
            if (pid == selfPid || _onlyPids?.Invoke(pid) == false) return false;
            try
            {
                using var process = Process.GetProcessById(pid);
                string name = process.ProcessName;
                long start = process.StartTime.ToUniversalTime().Ticks;
                var parents = ReadParentMap();
                var active = ReadActivePids();
                if (!ShouldTune(pid, name, TrySessionId(process), Process.GetCurrentProcess().SessionId,
                        active, parents, selfPid))
                {
                    if (active.Contains(pid)) _suspendedForForeground.Add(pid);
                    return false;
                }
                return ApplyToProcess(pid, name, start, _settings);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Called as soon as a process starts. A program started by a tuned one inherits its E-core affinity and lower
    /// priority from Windows, so what the parent had before is recorded as the new program's own settings; a program
    /// that is in front or must not be tuned gets them back at once.
    /// </summary>
    public void OnProcessStarted(int pid, int parentPid)
    {
        lock (_gate)
        {
            if (!_active || pid <= 8 || pid == _selfPid || !_lineage.TryGetValue(parentPid, out var parent)) return;
            if (_lineage.Count > MaxLineage) PruneLineageLocked();
            if (AdoptInheritedLocked(pid, parent) is not { Any: true } inherited || inherited.StartTicks == 0) return;
            var active = ReadActivePids();
            if (ShouldTuneNow(pid, active))
            {
                _adjustments[pid] = inherited;
                return;
            }
            RestoreAdjustment(inherited);
            if (active.Contains(pid)) _suspendedForForeground.Add(pid);
        }
    }

    private const int MaxLineage = 1024;

    private void PruneLineageLocked()
    {
        var running = ReadParentMap();
        foreach (int pid in _lineage.Keys.Where(pid => !running.ContainsKey(pid)).ToList())
            _lineage.Remove(pid);
    }

    private bool ShouldTuneNow(int pid, IReadOnlySet<int> active)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return ShouldTune(pid, process.ProcessName, TrySessionId(process), Process.GetCurrentProcess().SessionId,
                active, ReadParentMap(), _selfPid);
        }
        catch { return false; }
    }

    /// <summary>
    /// Records what <paramref name="pid"/> inherited from its tuned parent, with the parent's own settings as the
    /// values to go back to. A process that has already ended is still recorded (with no start time), so programs it
    /// started on the way are recognised too. Returns null when nothing was inherited.
    /// </summary>
    private Adjustment? AdoptInheritedLocked(int pid, Adjustment parent)
    {
        if (!parent.PriorityChanged && !parent.AffinityChanged) return null;
        var inherited = new Adjustment
        {
            Pid = pid,
            PriorityChanged = parent.PriorityChanged,
            OriginalPriority = parent.OriginalPriority,
            AppliedPriority = parent.AppliedPriority,
            AffinityChanged = parent.AffinityChanged,
            OriginalAffinity = parent.OriginalAffinity,
            AppliedAffinity = parent.AppliedAffinity,
        };
        IntPtr handle = IntPtr.Zero;
        try
        {
            using var process = Process.GetProcessById(pid);
            long start = process.StartTime.ToUniversalTime().Ticks;
            handle = OpenProcess(ProcessAccess, false, pid);
            if (handle != IntPtr.Zero)
            {
                inherited.PriorityChanged &= GetPriorityClass(handle) == parent.AppliedPriority;
                inherited.AffinityChanged &= GetProcessAffinityMask(handle, out UIntPtr mask, out _)
                    && mask.ToUInt64() == parent.AppliedAffinity;
                if (!inherited.Any) return null;
                inherited.StartTicks = start;
            }
        }
        catch { } // already gone
        finally { if (handle != IntPtr.Zero) CloseHandle(handle); }
        _lineage[pid] = inherited;
        return inherited;
    }

    /// <summary>
    /// When the tuning ends: gives programs that a tuned one started, but whose start was not seen yet, the settings
    /// their parent had before.
    /// </summary>
    private void RestoreMissedChildrenLocked()
    {
        if (_lineage.Count == 0) return;
        var parents = ReadParentMap();
        bool found = true;
        for (int depth = 0; found && depth < 16; depth++)
        {
            found = false;
            foreach (var (pid, parentPid) in parents)
            {
                if (pid <= 8 || pid == _selfPid || _lineage.ContainsKey(pid)
                    || !_lineage.TryGetValue(parentPid, out var parent)) continue;
                if (AdoptInheritedLocked(pid, parent) is not { Any: true } inherited) continue;
                RestoreAdjustment(inherited);
                found = true; // it may have started programs of its own
            }
        }
    }

    /// <summary>
    /// Called when another window comes to the foreground. An app PreySense had tuned gets its own settings back
    /// while it is in front, and every app that was in front is tuned once it goes back to the background, including
    /// one that was already there when the tuning started.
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
            }

            int selfPid = _selfPid;
            int session = Process.GetCurrentProcess().SessionId;
            foreach (int pid in _suspendedForForeground.ToList())
            {
                if (active.Contains(pid)) continue;
                _suspendedForForeground.Remove(pid);
                if (_onlyPids?.Invoke(pid) == false) continue;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    string name = process.ProcessName;
                    long start = process.StartTime.ToUniversalTime().Ticks;
                    if (ShouldTune(pid, name, TrySessionId(process), session, active, parents, selfPid))
                        ApplyToProcess(pid, name, start, _settings);
                }
                catch { } // the process is gone
            }
            _suspendedForForeground.UnionWith(active);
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
        RestoreMissedChildrenLocked();
        _adjustments.Clear();
        _lineage.Clear();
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
        public uint OriginalThrottlingControlMask;
        public uint OriginalThrottlingStateMask;
        public bool Any => PriorityChanged || AffinityChanged || EfficiencyChanged;
    }

    private bool ApplyToProcess(int pid, string name, long startTicks, ProcessTuningSettings settings)
    {
        IntPtr handle = OpenProcess(ProcessAccess, false, pid);
        if (handle == IntPtr.Zero) return false;
        // A program that inherited part of the tuning already has a record: only what is missing is added to it.
        if (!_adjustments.TryGetValue(pid, out var adjustment) || adjustment.StartTicks != startTicks)
            adjustment = new Adjustment { Pid = pid, StartTicks = startTicks };
        bool changed = false;
        try
        {
            if (settings.LowerPriority && !adjustment.PriorityChanged)
            {
                int current = GetPriorityClass(handle);
                if (current == NormalPriorityClass)
                {
                    if (SetPriorityClass(handle, BelowNormalPriorityClass))
                    {
                        changed = adjustment.PriorityChanged = true;
                        adjustment.OriginalPriority = current;
                        adjustment.AppliedPriority = BelowNormalPriorityClass;
                    }
                }
                else if (current == 0)
                {
                    return false;
                }
            }

            if (settings.PreferECores && !adjustment.AffinityChanged && _eCoreMask is ulong eCoreMask
                && GetProcessAffinityMask(handle, out UIntPtr processMask, out _))
            {
                ulong original = processMask.ToUInt64();
                if (original != 0)
                {
                    ulong reduced = original & eCoreMask;
                    if (reduced == 0) reduced = eCoreMask;
                    if (reduced != original && SetProcessAffinityMask(handle, new UIntPtr(reduced)))
                    {
                        changed = adjustment.AffinityChanged = true;
                        adjustment.OriginalAffinity = original;
                        adjustment.AppliedAffinity = reduced;
                    }
                }
            }

            if (settings.EfficiencyMode && !adjustment.EfficiencyChanged)
            {
                var state = new ProcessPowerThrottlingState { Version = 1 };
                if (GetProcessInformation(handle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
                {
                    if ((state.StateMask & ThrottleExecutionSpeed) == 0)
                    {
                        var apply = new ProcessPowerThrottlingState
                        {
                            Version = 1,
                            // Setting replaces the whole state, so the app's other choices are passed along.
                            ControlMask = state.ControlMask | ThrottleExecutionSpeed,
                            StateMask = state.StateMask | ThrottleExecutionSpeed,
                        };
                        if (SetProcessInformation(handle, ProcessPowerThrottling, ref apply, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
                        {
                            changed = adjustment.EfficiencyChanged = true;
                            adjustment.OriginalThrottlingControlMask = state.ControlMask;
                            adjustment.OriginalThrottlingStateMask = state.StateMask;
                        }
                    }
                }
            }

            if (!adjustment.Any) return false;
            _adjustments[pid] = adjustment;
            _lineage[pid] = adjustment;
            return changed;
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
                if (GetProcessInformation(handle, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>())
                    && (state.StateMask & ThrottleExecutionSpeed) != 0) // otherwise the app chose for itself meanwhile
                {
                    // The control bit goes back too: left set, it would opt the app out of Windows' own throttling.
                    var restore = new ProcessPowerThrottlingState
                    {
                        Version = 1,
                        ControlMask = (state.ControlMask & ~ThrottleExecutionSpeed)
                            | (adjustment.OriginalThrottlingControlMask & ThrottleExecutionSpeed),
                        StateMask = (state.StateMask & ~ThrottleExecutionSpeed)
                            | (adjustment.OriginalThrottlingStateMask & ThrottleExecutionSpeed),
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

    internal static Dictionary<int, int> ReadParentMap()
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
