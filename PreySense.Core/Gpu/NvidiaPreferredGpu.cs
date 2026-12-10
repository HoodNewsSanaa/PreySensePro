using System;
using System.Runtime.InteropServices;

namespace PreySense.Gpu;

/// <summary>
/// NVIDIA's global "Preferred graphics processor" (NVIDIA Control Panel › Manage 3D settings › Global Settings), read
/// and written through the driver's settings database (NVAPI DRS). It decides which GPU a program starts on when it has
/// no choice of its own: set to "High-performance NVIDIA processor", Windows' Start menu, Search and every new app
/// start on the RTX and keep it awake. Per-app choices (Windows' graphics settings, NVIDIA program profiles) still win.
/// The setting lives in the driver's settings database, not on the RTX; PreySense still calls it only when it changes
/// something (Move off RTX, picking Battery Max, leaving the guard), never on a timer.
/// </summary>
public static class NvidiaPreferredGpu
{
    /// <summary>SHIM_MCCOMPAT: which GPU new programs use.</summary>
    public const uint ShimMcCompat = 0x10F9DC80;
    /// <summary>SHIM_RENDERING_MODE: the matching rendering mode the Control Panel writes with it.</summary>
    public const uint ShimRenderingMode = 0x10F9DC81;
    public const uint Integrated = 0x00;
    public const uint HighPerformance = 0x01;

    /// <summary>One setting as found: its value, and whether it was the driver's own default (not set by anyone).</summary>
    public readonly record struct Value(uint Current, bool IsDefault);

    public readonly record struct Choice(Value McCompat, Value RenderingMode)
    {
        public bool IsIntegrated => McCompat.Current == Integrated;
    }

    public static bool TryRead(out Choice choice)
    {
        choice = default;
        lock (Gate)
        {
            try
            {
                using var session = Session.Open();
                if (session is null) return false;
                if (!session.TryGet(ShimMcCompat, out var mc) || !session.TryGet(ShimRenderingMode, out var rm)) return false;
                choice = new Choice(mc, rm);
                return true;
            }
            catch (Exception ex) { AppLogger.Error("NVIDIA preferred GPU read failed: " + ex.Message); return false; }
        }
    }

    /// <summary>Sets new programs to start on the integrated GPU.</summary>
    public static bool TrySetIntegrated() => TryWrite(new Value(Integrated, false), new Value(Integrated, false));

    /// <summary>Puts back what was there before: a value someone chose, or the driver's own default.</summary>
    public static bool TryRestore(Choice previous) => TryWrite(previous.McCompat, previous.RenderingMode);

    private static bool TryWrite(Value mc, Value rm)
    {
        lock (Gate)
        {
            try
            {
                using var session = Session.Open();
                if (session is null) return false;
                bool ok = session.TrySetOrReset(ShimMcCompat, mc) & session.TrySetOrReset(ShimRenderingMode, rm);
                return ok && session.Save();
            }
            catch (Exception ex) { AppLogger.Error("NVIDIA preferred GPU write failed: " + ex.Message); return false; }
        }
    }

    // ---- NVAPI DRS ----

    private static readonly object Gate = new();
    private const int NvapiOk = 0;
    private const int NvapiSettingNotFound = -160;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Query(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitializeFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CreateSessionFn(out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SessionFn(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BaseProfileFn(IntPtr session, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetSettingFn(IntPtr session, IntPtr profile, uint id, ref Setting setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetSettingFn(IntPtr session, IntPtr profile, ref Setting setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeleteSettingFn(IntPtr session, IntPtr profile, uint id);

    private static T? Fn<T>(uint id) where T : Delegate
    {
        IntPtr pointer = Query(id);
        return pointer == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(pointer);
    }

    /// <summary>NVDRS_SETTING_V1 (12,320 bytes): name, id, type, location, flags, then the default and current values.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Setting
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2048)] public ushort[] Name;
        public uint Id;
        public uint Type;
        public uint Location;
        public uint IsCurrentPredefined;
        public uint IsPredefinedValid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4100)] public byte[] Predefined;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4100)] public byte[] Current;

        public static Setting Create(uint id) => new()
        {
            Version = (uint)Marshal.SizeOf<Setting>() | (1u << 16),
            Name = new ushort[2048],
            Id = id,
            Predefined = new byte[4100],
            Current = new byte[4100],
        };
    }

    private sealed class Session : IDisposable
    {
        private readonly IntPtr _session;
        private readonly IntPtr _profile;
        private readonly SessionFn _destroy;

        private Session(IntPtr session, IntPtr profile, SessionFn destroy)
        {
            _session = session;
            _profile = profile;
            _destroy = destroy;
        }

        public static Session? Open()
        {
            var initialize = Fn<InitializeFn>(0x0150E828);
            var create = Fn<CreateSessionFn>(0x0694D52E);
            var load = Fn<SessionFn>(0x375DBD6B);
            var destroy = Fn<SessionFn>(0xDAD9CFF8);
            var globalProfile = Fn<BaseProfileFn>(0x617BFF9F); // NvAPI_DRS_GetCurrentGlobalProfile: what the Control Panel's Global Settings show
            if (initialize is null || create is null || load is null || destroy is null || globalProfile is null) return null;
            if (initialize() != NvapiOk || create(out IntPtr session) != NvapiOk) return null;
            if (load(session) != NvapiOk || globalProfile(session, out IntPtr profile) != NvapiOk)
            {
                destroy(session);
                return null;
            }
            return new Session(session, profile, destroy);
        }

        public bool TryGet(uint id, out Value value)
        {
            value = default;
            var get = Fn<GetSettingFn>(0x73BF8338);
            if (get is null) return false;
            var setting = Setting.Create(id);
            int status = get(_session, _profile, id, ref setting);
            if (status == NvapiSettingNotFound) { value = new Value(Integrated, true); return true; }
            if (status != NvapiOk) return false;
            value = new Value(BitConverter.ToUInt32(setting.Current, 0), setting.IsCurrentPredefined != 0);
            return true;
        }

        /// <summary>Writes a chosen value, or deletes the global entry so the driver's default applies again.</summary>
        public bool TrySetOrReset(uint id, Value value)
        {
            if (value.IsDefault)
            {
                var delete = Fn<DeleteSettingFn>(0xE4A26362);
                int status = delete?.Invoke(_session, _profile, id) ?? -1;
                return status is NvapiOk or NvapiSettingNotFound;
            }
            var set = Fn<SetSettingFn>(0x577DD202);
            if (set is null) return false;
            var setting = Setting.Create(id);
            BitConverter.TryWriteBytes(setting.Current.AsSpan(0, 4), value.Current);
            return set(_session, _profile, ref setting) == NvapiOk;
        }

        public bool Save() => Fn<SessionFn>(0xFCBC7E14)?.Invoke(_session) == NvapiOk;

        public void Dispose() => _destroy(_session);
    }
}
