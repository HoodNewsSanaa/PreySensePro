using System;
using System.Runtime.InteropServices;
using PreySense;

namespace PreySense.Gpu
{
    public static class NvmlHelper
    {
        const string NvmlDll = "nvml.dll";

        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliWatts);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultMilliWatts);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out nvmlMemory_t memory);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMHz);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong clocksThrottleReasons);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint limitMilliWatts);

        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceSetGpuLockedClocks(IntPtr device, uint minGpuClockMHz, uint maxGpuClockMHz);
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceResetGpuLockedClocks(IntPtr device);

        /// <summary>NVML's "lowest supported clock" value for the minimum of a locked-clock range.</summary>
        const uint NVML_CLOCK_LIMIT_ID_RANGE_START = 0xffffff00;
        public const int NVML_ERROR_NOT_SUPPORTED = 3;
        public const int NVML_ERROR_NO_PERMISSION = 4;

        [StructLayout(LayoutKind.Sequential)]
        struct nvmlMemory_t { public ulong total; public ulong free; public ulong used; }

        const int NVML_SUCCESS = 0;

        private static readonly object _lock = new();
        private static bool _init = false;
        // While the NVIDIA GPU is switched off in Device Manager, don't retry NVML every telemetry tick.
        private static long _nextInitAttemptTicks;
        private static IntPtr _cachedDevice = IntPtr.Zero;
        private static uint _cachedGpuIndex = uint.MaxValue;

        /// <summary>
        /// Fork: an open NVML session counts as an app on the RTX, so while PreySense kept it open the RTX could never
        /// go back to sleep. NVML now closes itself this long after its last use: the reads of one telemetry tick
        /// share one session, and nothing is held between ticks. Opening it again costs about 4 ms.
        /// </summary>
        internal const int IdleCloseMs = 500;
        private static long _lastUseTicks;
        private static System.Threading.Timer? _idleTimer;

        /// <summary>True once NVML has gone unused for <see cref="IdleCloseMs"/>.</summary>
        internal static bool IdleLongEnough(long lastUseTicks, long nowTicks) => nowTicks - lastUseTicks >= IdleCloseMs;

        private static void NoteUseLocked()
        {
            _lastUseTicks = Environment.TickCount64;
            _idleTimer ??= new System.Threading.Timer(_ => CloseIfIdle(), null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _idleTimer.Change(IdleCloseMs, System.Threading.Timeout.Infinite);
        }

        private static void CloseIfIdle()
        {
            lock (_lock)
            {
                if (!_init) return;
                long now = Environment.TickCount64;
                if (IdleLongEnough(_lastUseTicks, now)) ShutdownLocked();
                else _idleTimer?.Change(Math.Max(1, IdleCloseMs - (int)(now - _lastUseTicks)), System.Threading.Timeout.Infinite);
            }
        }

        private static void EnsureInitializedLocked()
        {
            if (_init) return;
            if (Environment.TickCount64 < _nextInitAttemptTicks) return;
            try
            {
                int rc = nvmlInit_v2();
                _init = rc == NVML_SUCCESS;
                AppLogger.Log($"NVML Init: {rc}");
            }
            catch (Exception e)
            {
                AppLogger.Log($"NVML Init exception: {e.Message}");
            }
            if (!_init) _nextInitAttemptTicks = Environment.TickCount64 + 30_000;
        }

        private static bool TryGetDeviceLocked(uint gpuIndex, out IntPtr device)
        {
            EnsureInitializedLocked();
            if (!_init)
            {
                device = IntPtr.Zero;
                return false;
            }
            NoteUseLocked();
            if (_cachedDevice != IntPtr.Zero && _cachedGpuIndex == gpuIndex)
            {
                device = _cachedDevice;
                return true;
            }
            if (nvmlDeviceGetHandleByIndex_v2(gpuIndex, out device) != NVML_SUCCESS || device == IntPtr.Zero)
            {
                device = IntPtr.Zero;
                return false;
            }
            _cachedDevice = device;
            _cachedGpuIndex = gpuIndex;
            return true;
        }

        public static int? GetGpuDefaultPowerLimitWatts(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return null;
                    if (nvmlDeviceGetPowerManagementDefaultLimit(device, out uint milliWatts) != NVML_SUCCESS) return null;
                    return PreySense.Core.Driver.GpuPowerBaseline.FromMilliwatts(milliWatts);
                }
                catch { return null; }
            }
        }

        public static float? GetGpuPower(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return null;
                    if (nvmlDeviceGetPowerUsage(device, out uint mW) != NVML_SUCCESS) return null;
                    if (mW > 600_000f) return null;
                    return mW / 1000f;
                }
                catch { return null; }
            }
        }

        public static (long usedMb, long totalMb)? GetMemoryInfo(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return null;
                    if (nvmlDeviceGetMemoryInfo(device, out nvmlMemory_t mem) != NVML_SUCCESS) return null;
                    if (mem.total == 0) return null;
                    const ulong MB = 1024 * 1024;
                    return ((long)(mem.used / MB), (long)(mem.total / MB));
                }
                catch { return null; }
            }
        }

        public static ulong? GetThrottleReasons(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return null;
                    if (nvmlDeviceGetCurrentClocksThrottleReasons(device, out ulong reasons) != NVML_SUCCESS) return null;
                    return reasons;
                }
                catch { return null; }
            }
        }

        public static float? GetGpuPowerLimitWatts(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return null;
                    if (nvmlDeviceGetEnforcedPowerLimit(device, out uint mW) != NVML_SUCCESS) return null;
                    if (mW == 0 || mW > 600_000) return null;
                    return mW / 1000f;
                }
                catch { return null; }
            }
        }

        public static int? GetGpuMemoryClock(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return null;
                    if (nvmlDeviceGetClockInfo(device, 2, out uint clockMHz) != NVML_SUCCESS) return null; // 2 = NVML_CLOCK_MEM
                    return (int)clockMHz;
                }
                catch { return null; }
            }
        }



        /// <summary>
        /// Fork: caps the GPU core clock at <paramref name="maxMhz"/> (the GPU's lowest clock stays the minimum).
        /// Returns the NVML status (0 = success, -1 = NVML unavailable). Needs administrator rights.
        /// </summary>
        public static int SetGpuLockedClocks(uint maxMhz, uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return -1;
                    int rc = nvmlDeviceSetGpuLockedClocks(device, NVML_CLOCK_LIMIT_ID_RANGE_START, maxMhz);
                    // Older drivers don't know the "lowest supported" value; 210 MHz is the lowest GeForce clock.
                    if (rc != NVML_SUCCESS && rc != NVML_ERROR_NO_PERMISSION)
                        rc = nvmlDeviceSetGpuLockedClocks(device, 210, maxMhz);
                    return rc;
                }
                catch (EntryPointNotFoundException) { return NVML_ERROR_NOT_SUPPORTED; }
                catch { return -1; }
            }
        }

        /// <summary>Fork: removes a clock cap set by <see cref="SetGpuLockedClocks"/>.</summary>
        public static int ResetGpuLockedClocks(uint gpuIndex = 0)
        {
            lock (_lock)
            {
                try
                {
                    if (!TryGetDeviceLocked(gpuIndex, out IntPtr device)) return -1;
                    return nvmlDeviceResetGpuLockedClocks(device);
                }
                catch (EntryPointNotFoundException) { return NVML_ERROR_NOT_SUPPORTED; }
                catch { return -1; }
            }
        }

        public static void Shutdown()
        {
            lock (_lock)
            {
                _nextInitAttemptTicks = 0;
                ShutdownLocked();
            }
        }

        private static void ShutdownLocked()
        {
            _cachedDevice = IntPtr.Zero;
            _cachedGpuIndex = uint.MaxValue;
            if (!_init) return;
            try
            {
                int rc = nvmlShutdown();
                AppLogger.Log($"NVML Shutdown: {rc}");
            }
            catch { }
            _init = false;
        }
    }
}
