using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PreySense.Gpu;

/// <summary>
/// Fork: names the programs that wake the RTX for a moment. The RTX guard's GPU counters only show apps that keep
/// memory or work on the RTX, so a program that just opens it for a second (a browser checking its GPUs, a media
/// decoder starting) leaves nothing behind. This listens to Windows' graphics kernel events (Microsoft-Windows-DxgKrnl,
/// a real-time ETW session; PreySense runs as administrator) for two things:
/// <list type="bullet">
/// <item>a program creating a graphics device on the RTX (Device start, event 27; existing ones via rundown, 29);</item>
/// <item>a program asking a sleeping GPU for power (PowerRequestDuringD3, event 368). While Intel drives the screen it
/// never sleeps, so that is the RTX; the event is logged in the requesting program's context.</item>
/// </list>
/// Only those few event IDs are delivered (a kernel-side filter), so it costs nothing while nothing happens, and it
/// never touches the RTX itself. Which kernel adapter is the RTX is worked out from the adapter list Windows sends at
/// the start (the hybrid-discrete GPU), and confirmed from processes the GPU counters show on the RTX.
/// </summary>
public sealed class RtxWakeTracer : IDisposable
{
    public readonly record struct Culprit(int Pid, string Path, string Reason, DateTime SeenUtc);

    internal static readonly Guid DxgKrnlProviderId = new("802EC45A-1E99-4B83-9920-87C98277BA9D");
    internal const ushort EventAdapterRundown = 26, EventDeviceStart = 27, EventDeviceRundown = 29, EventPowerRequestDuringD3 = 368;
    // Resource | LongHaul (device events), Diagnostics (power request during D3), plus the rundown events' bit.
    private const ulong Keywords = 0x40UL | 0x800UL | 0x400000UL | 0x4000000000000000UL;
    private const string SessionName = "PreySenseRtxWakeTrace";

    /// <summary>D3DKMT_ADAPTERTYPE bits in the adapter events.</summary>
    internal const uint AdapterSoftwareDevice = 0x4, AdapterHybridDiscrete = 0x10;

    private readonly object _gate = new();
    private readonly Dictionary<ulong, (uint VidPnSources, uint Type)> _adapters = new();
    private readonly Dictionary<ulong, HashSet<int>> _devicesByAdapter = new();
    private readonly Dictionary<int, Culprit> _culprits = new();
    private ulong _rtxAdapter, _learnedRtxAdapter;
    private Thread? _thread;
    private long _sessionHandle, _traceHandle;
    private volatile bool _stopped = true;
    private EventRecordCallback? _callback;
    private readonly int _ownPid = Environment.ProcessId;
    private int _dwmPid;

    public bool IsRunning => !_stopped;

    /// <summary>True once processes the GPU counters show on the RTX have confirmed which kernel adapter it is.</summary>
    public bool IsConfirmed { get { lock (_gate) return _learnedRtxAdapter != 0; } }

    /// <summary>The kernel adapter pointer taken to be the RTX (0 while unknown).</summary>
    public ulong RtxAdapter { get { lock (_gate) return _learnedRtxAdapter != 0 ? _learnedRtxAdapter : _rtxAdapter; } }

    public void Start()
    {
        lock (_gate)
        {
            if (!_stopped) return;
            _stopped = false;
            _dwmPid = System.Diagnostics.Process.GetProcessesByName("dwm").Select(p => { using (p) return p.Id; }).FirstOrDefault();
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "PreySense RTX wake trace", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            if (_traceHandle != 0 && _traceHandle != -1) CloseTrace(_traceHandle);
            _traceHandle = 0;
            StopSession();
        }
    }

    public void Dispose() => Stop();

    /// <summary>Programs that woke or opened the RTX since the last call (each once).</summary>
    public List<Culprit> TakeCulprits()
    {
        lock (_gate)
        {
            var list = _culprits.Values.ToList();
            _culprits.Clear();
            return list;
        }
    }

    /// <summary>
    /// Confirms which kernel adapter is the RTX: <paramref name="rtxOnlyPids"/> are processes the GPU counters show
    /// on the RTX and not on Intel. The adapter all their devices are on is the RTX.
    /// </summary>
    public void Learn(IEnumerable<int> rtxOnlyPids)
    {
        lock (_gate)
        {
            var pids = rtxOnlyPids.ToHashSet();
            if (pids.Count == 0) return;
            ulong? found = ResolveFromProcesses(_devicesByAdapter, pids, _dwmPid);
            if (found is ulong adapter && adapter != _learnedRtxAdapter)
            {
                _learnedRtxAdapter = adapter;
                AppLogger.Log($"[RTX wake trace] RTX adapter confirmed: 0x{adapter:X}.");
            }
        }
    }

    // ── Pure helpers (tested) ────────────────────────────────────────────────

    /// <summary>The adapter every one of these processes has devices on, other than the screen's; null if not one.</summary>
    internal static ulong? ResolveFromProcesses(IReadOnlyDictionary<ulong, HashSet<int>> devicesByAdapter, ISet<int> rtxPids, int dwmPid)
    {
        var candidates = devicesByAdapter
            .Where(a => !a.Value.Contains(dwmPid) && a.Value.Overlaps(rtxPids))
            .Select(a => a.Key).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// The RTX among the adapters Windows listed: the one flagged hybrid discrete; failing that, the only hardware
    /// adapter with display outputs that isn't hosting the desktop compositor's devices. 0 when it can't tell.
    /// </summary>
    internal static ulong ResolveFromAdapters(IReadOnlyDictionary<ulong, (uint VidPnSources, uint Type)> adapters,
        IReadOnlyDictionary<ulong, HashSet<int>> devicesByAdapter, int dwmPid)
    {
        var hardware = adapters.Where(a => (a.Value.Type & AdapterSoftwareDevice) == 0).ToList();
        var discrete = hardware.Where(a => (a.Value.Type & AdapterHybridDiscrete) != 0).Select(a => a.Key).ToList();
        if (discrete.Count == 1) return discrete[0];
        var others = hardware
            .Where(a => a.Value.VidPnSources > 0)
            .Where(a => !(devicesByAdapter.TryGetValue(a.Key, out var pids) && pids.Contains(dwmPid)))
            .Select(a => a.Key).ToList();
        return others.Count == 1 && devicesByAdapter.Any(d => d.Value.Contains(dwmPid)) ? others[0] : 0;
    }

    /// <summary>Device events: hProcessId (pointer) then pDxgAdapter (pointer).</summary>
    internal static bool TryParseDevice(ReadOnlySpan<byte> data, bool pointer32, out int pid, out ulong adapter)
    {
        int size = pointer32 ? 4 : 8;
        pid = 0; adapter = 0;
        if (data.Length < size * 2) return false;
        pid = (int)ReadPointer(data, 0, pointer32);
        adapter = ReadPointer(data, size, pointer32);
        return true;
    }

    /// <summary>Adapter events: pDxgAdapter, NbVidPnSources and AdapterType (after a variable-length topology list).</summary>
    internal static bool TryParseAdapter(ReadOnlySpan<byte> data, bool pointer32, out ulong adapter, out uint vidPnSources, out uint type)
    {
        int p = pointer32 ? 4 : 8;
        adapter = 0; vidPnSources = 0; type = 0;
        // pDeviceObject, pDxgAdapter, NbVidPnSources, HighestAcceptableAddress (8), MaxSlotId,
        // ApertureSegmentCommitLimit (8), 9 × UInt32, 4 × UInt8, 4 × UInt32, NbAsymetricProcessingNodes.
        int nodesAt = 2 * p + 4 + 8 + 4 + 8 + 9 * 4 + 4 + 4 * 4;
        if (data.Length < nodesAt + 4) return false;
        adapter = ReadPointer(data, p, pointer32);
        vidPnSources = BitConverter.ToUInt32(data.Slice(2 * p, 4));
        uint nodes = BitConverter.ToUInt32(data.Slice(nodesAt, 4));
        if (nodes > 64) return false;
        int typeAt = nodesAt + 4 + (int)nodes * 4 + 4; // ReservedTopology[nodes], NumPowerComponents
        if (data.Length < typeAt + 4) return false;
        type = BitConverter.ToUInt32(data.Slice(typeAt, 4));
        return true;
    }

    private static ulong ReadPointer(ReadOnlySpan<byte> data, int offset, bool pointer32) =>
        pointer32 ? BitConverter.ToUInt32(data.Slice(offset, 4)) : BitConverter.ToUInt64(data.Slice(offset, 8));

    // ── Event handling ───────────────────────────────────────────────────────

    private unsafe void OnEvent(ref EVENT_RECORD record)
    {
        try
        {
            if (record.EventHeader.ProviderId != DxgKrnlProviderId) return;
            bool pointer32 = (record.EventHeader.Flags & 0x20) != 0; // EVENT_HEADER_FLAG_32_BIT_HEADER
            var data = new ReadOnlySpan<byte>((void*)record.UserData, record.UserDataLength);
            switch (record.EventHeader.Id)
            {
                case EventAdapterRundown:
                    if (TryParseAdapter(data, pointer32, out ulong adapter, out uint sources, out uint type))
                        lock (_gate) { _adapters[adapter] = (sources, type); UpdateRtxAdapterLocked(); }
                    break;
                case EventDeviceStart:
                case EventDeviceRundown:
                    if (!TryParseDevice(data, pointer32, out int pid, out ulong onAdapter)) break;
                    ulong rtx;
                    lock (_gate)
                    {
                        if (!_devicesByAdapter.TryGetValue(onAdapter, out var pids))
                            _devicesByAdapter[onAdapter] = pids = new HashSet<int>();
                        if (pids.Count < 4096) pids.Add(pid);
                        if (record.EventHeader.Id == EventDeviceRundown) UpdateRtxAdapterLocked();
                        rtx = _learnedRtxAdapter != 0 ? _learnedRtxAdapter : _rtxAdapter;
                    }
                    if (rtx != 0 && onAdapter == rtx)
                        AddCulprit(pid, "opened the RTX");
                    break;
                case EventPowerRequestDuringD3:
                    AddCulprit((int)record.EventHeader.ProcessId, "woke the RTX");
                    break;
            }
        }
        catch { /* never let a malformed event stop the trace */ }
    }

    private void UpdateRtxAdapterLocked()
    {
        ulong resolved = ResolveFromAdapters(_adapters, _devicesByAdapter, _dwmPid);
        if (resolved != 0) _rtxAdapter = resolved;
    }

    private void AddCulprit(int pid, string reason)
    {
        if (pid is 0 or 4 || pid == _ownPid || pid == _dwmPid) return;
        string? path = ImagePath(pid);
        if (path is null) return;
        lock (_gate)
        {
            if (_culprits.Count < 256) _culprits[pid] = new Culprit(pid, path, reason, DateTime.UtcNow);
        }
    }

    private static string? ImagePath(int pid)
    {
        IntPtr handle = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally { CloseHandle(handle); }
    }

    // ── ETW session ──────────────────────────────────────────────────────────

    private void Run()
    {
        long traceHandle;
        lock (_gate)
        {
            if (_stopped) return;
            StopSession(); // a session left over from a crash
            var props = SessionProperties();
            uint hr = StartTrace(out _sessionHandle, SessionName, ref props);
            if (hr != 0)
            {
                AppLogger.Error($"[RTX wake trace] Could not start the trace: failed (0x{hr:X}).");
                _stopped = true;
                return;
            }
            if (!EnableProvider())
            {
                StopSession();
                _stopped = true;
                return;
            }
            _callback = OnEvent;
            IntPtr name = Marshal.StringToHGlobalUni(SessionName);
            try
            {
                var logfile = new EVENT_TRACE_LOGFILE
                {
                    LoggerName = name,
                    ProcessTraceMode = 0x00000100 /*REAL_TIME*/ | 0x10000000 /*EVENT_RECORD*/,
                    EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callback),
                };
                _traceHandle = OpenTrace(ref logfile);
            }
            finally { Marshal.FreeHGlobal(name); }
            if (_traceHandle == 0 || _traceHandle == -1)
            {
                AppLogger.Error("[RTX wake trace] Could not open the trace: failed.");
                StopSession();
                _stopped = true;
                return;
            }
            traceHandle = _traceHandle;
            // Ask DxgKrnl to list the adapters and existing devices, to work out which adapter is the RTX.
            EnableTraceEx2(_sessionHandle, DxgKrnlProviderId, 2 /*CAPTURE_STATE*/, 4, Keywords, 0, 0, IntPtr.Zero);
        }
        AppLogger.Log("[RTX wake trace] Started.");
        ProcessTrace(new[] { traceHandle }, 1, IntPtr.Zero, IntPtr.Zero); // blocks until Stop
        AppLogger.Log("[RTX wake trace] Stopped.");
    }

    /// <summary>Enables DxgKrnl with a kernel-side filter, so only the few events used here are ever delivered.</summary>
    private bool EnableProvider()
    {
        ushort[] ids = { EventAdapterRundown, EventDeviceStart, EventDeviceRundown, EventPowerRequestDuringD3 };
        int idBytes = 4 + 2 * ids.Length; // EVENT_FILTER_EVENT_ID: FilterIn, Reserved, Count, Events[]
        IntPtr idBuf = Marshal.AllocHGlobal(idBytes);
        IntPtr desc = Marshal.AllocHGlobal(Marshal.SizeOf<EVENT_FILTER_DESCRIPTOR>());
        IntPtr parameters = Marshal.AllocHGlobal(Marshal.SizeOf<ENABLE_TRACE_PARAMETERS>());
        try
        {
            Marshal.WriteByte(idBuf, 0, 1);
            Marshal.WriteByte(idBuf, 1, 0);
            Marshal.WriteInt16(idBuf, 2, (short)ids.Length);
            for (int i = 0; i < ids.Length; i++) Marshal.WriteInt16(idBuf, 4 + 2 * i, (short)ids[i]);
            Marshal.StructureToPtr(new EVENT_FILTER_DESCRIPTOR { Ptr = (ulong)idBuf.ToInt64(), Size = (uint)idBytes, Type = 0x80000200 }, desc, false);
            Marshal.StructureToPtr(new ENABLE_TRACE_PARAMETERS { Version = 2, EnableFilterDesc = desc, FilterDescCount = 1 }, parameters, false);
            uint hr = EnableTraceEx2(_sessionHandle, DxgKrnlProviderId, 1 /*ENABLE*/, 4, Keywords, 0, 0, parameters);
            if (hr != 0) AppLogger.Error($"[RTX wake trace] Could not enable DxgKrnl events: failed (0x{hr:X}).");
            return hr == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(parameters);
            Marshal.FreeHGlobal(desc);
            Marshal.FreeHGlobal(idBuf);
        }
    }

    private void StopSession()
    {
        var props = SessionProperties();
        ControlTrace(0, SessionName, ref props, 1 /*STOP*/);
        _sessionHandle = 0;
    }

    private static EVENT_TRACE_PROPERTIES SessionProperties() => new()
    {
        Wnode = new WNODE_HEADER { BufferSize = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>(), Flags = 0x00020000 /*TRACED_GUID*/ },
        LogFileMode = 0x00000100, // real time
        LoggerNameOffset = (uint)Marshal.OffsetOf<EVENT_TRACE_PROPERTIES>(nameof(EVENT_TRACE_PROPERTIES.LoggerName)),
        BufferSize = 8,
        MinimumBuffers = 2,
        MaximumBuffers = 4,
        FlushTimer = 5, // deliver within 5 seconds: well inside the 15-second match window, 5x fewer wake-ups
    };

    // ── P/Invoke ─────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize, ProviderId;
        public ulong HistoricalContext, TimeStamp;
        public Guid Guid;
        public uint ClientContext, Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset, LoggerNameOffset;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1024)] public string LoggerName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1024)] public string LogFileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size, HeaderType, Flags, EventProperty;
        public uint ThreadId, ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public ushort Id;
        public byte Version, Channel, Level, Opcode;
        public ushort Task;
        public ulong Keyword;
        public uint KernelTime, UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT { public byte ProcessorNumber, Alignment; public ushort LoggerId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount, UserDataLength;
        public IntPtr ExtendedData, UserData, UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_FILTER_DESCRIPTOR { public ulong Ptr; public uint Size, Type; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENABLE_TRACE_PARAMETERS
    {
        public uint Version, EnableProperty, ControlFlags;
        public Guid SourceId;
        public IntPtr EnableFilterDesc;
        public uint FilterDescCount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EVENT_TRACE_LOGFILE
    {
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
    }

    private delegate void EventRecordCallback(ref EVENT_RECORD record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTrace(out long sessionHandle, string sessionName, ref EVENT_TRACE_PROPERTIES properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTrace(long sessionHandle, string? sessionName, ref EVENT_TRACE_PROPERTIES properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(long sessionHandle, in Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern long OpenTrace(ref EVENT_TRACE_LOGFILE logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(long[] handles, uint count, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(long traceHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
