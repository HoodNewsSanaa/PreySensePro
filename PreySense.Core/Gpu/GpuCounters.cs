using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PreySense.Gpu;

/// <summary>
/// Fork: reads Windows' GPU performance counters (per process memory and engine use) straight from the performance
/// data helper (pdh.dll), the way Task Manager does. The WMI classes PreySense used before read the same counters
/// through the WMI service, which costs a cross-process call, wakes WmiPrvSE and refreshes every class each time.
/// Each counter keeps one open query; engine use is sampled over a short window at each read, like WMI's.
/// </summary>
public static class GpuCounters
{
    public const string DedicatedUsage = @"\GPU Process Memory(*)\Dedicated Usage";
    public const string SharedUsage = @"\GPU Process Memory(*)\Shared Usage";
    public const string LocalUsage = @"\GPU Process Memory(*)\Local Usage";
    public const string EngineUtilization = @"\GPU Engine(*)\Utilization Percentage";

    private sealed class Query
    {
        public IntPtr Handle;
        public IntPtr Counter;
        public DateTime LastCollect;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Query> Queries = new(StringComparer.Ordinal);
    private static bool _unavailable;
    private static readonly TimeSpan RateWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Every instance of a wildcard counter with its value, or null when the counter can't be read (callers then
    /// fall back to WMI).
    /// </summary>
    public static List<(string Instance, double Value)>? Read(string path)
    {
        lock (Gate)
        {
            if (_unavailable) return null;
            try
            {
                if (!Queries.TryGetValue(path, out var query))
                {
                    query = Open(path);
                    if (query is null) return null;
                    Queries[path] = query;
                }
                // A rate (engine use) is the change between two samples: a fresh pair, so it means "in use now", not
                // "used at some point since the last read". Memory reads from one sample.
                bool rate = path == EngineUtilization;
                DateTime now = DateTime.UtcNow;
                if (rate && now - query.LastCollect > RateWindow * 4)
                {
                    if (PdhCollectQueryData(query.Handle) != 0) return null;
                    Thread.Sleep(RateWindow);
                }
                if (PdhCollectQueryData(query.Handle) != 0) return null;
                query.LastCollect = DateTime.UtcNow;
                return Values(query.Counter);
            }
            catch (DllNotFoundException) { _unavailable = true; return null; }
            catch (EntryPointNotFoundException) { _unavailable = true; return null; }
            catch (Exception ex)
            {
                AppLogger.Log("[GPU counters] " + ex.Message);
                return null;
            }
        }
    }

    private static Query? Open(string path)
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out IntPtr handle) != 0) return null;
        if (PdhAddEnglishCounter(handle, path, IntPtr.Zero, out IntPtr counter) != 0)
        {
            PdhCloseQuery(handle);
            return null;
        }
        return new Query { Handle = handle, Counter = counter };
    }

    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhFmtNoCap100 = 0x00008000;
    private const uint PdhCstatusValidData = 0, PdhCstatusNewData = 1;

    private static List<(string, double)>? Values(IntPtr counter)
    {
        uint size = 0;
        uint rc = PdhGetFormattedCounterArray(counter, PdhFmtDouble | PdhFmtNoCap100, ref size, out uint count, IntPtr.Zero);
        var list = new List<(string, double)>();
        if (rc == 0) return list; // no instances
        if (rc != PdhMoreData || size == 0) return null;
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = PdhGetFormattedCounterArray(counter, PdhFmtDouble | PdhFmtNoCap100, ref size, out count, buffer);
            if (rc != 0) return null;
            // PDH_FMT_COUNTERVALUE_ITEM_W: name pointer, then PDH_FMT_COUNTERVALUE { DWORD CStatus; union (8 bytes) }.
            int itemSize = IntPtr.Size + 16;
            for (int i = 0; i < count; i++)
            {
                IntPtr item = buffer + i * itemSize;
                uint status = (uint)Marshal.ReadInt32(item + IntPtr.Size);
                if (status != PdhCstatusValidData && status != PdhCstatusNewData) continue;
                string? name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8));
                if (name is not null) list.Add((name, value));
            }
            return list;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize,
        out uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
