using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PreySense.Battery;

/// <summary>One battery widget reading from Windows' battery driver, with capacity and cycle count.</summary>
/// <param name="RateWatts">Negative while discharging, positive while charging; null when unknown.</param>
public readonly record struct BatteryWidgetReading(bool OnAc, double? RateWatts, double? RemainingWh, double? FullWh, double? DesignWh, int? Cycles)
{
    public double? Percent => RemainingWh is double r && FullWh is > 0 and double f ? Math.Clamp(r / f * 100, 0, 100) : null;
}

/// <summary>
/// Asks the battery driver directly (IOCTL_BATTERY_QUERY_STATUS / _INFORMATION). WMI's battery values only refresh when
/// something asks the driver and can lag by many seconds; the driver gives the firmware's latest reading.
/// </summary>
public sealed class BatteryWidgetReader : IDisposable
{
    private static readonly Guid BatteryClass = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");
    private const uint DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;
    private const uint IoctlQueryTag = 0x294040, IoctlQueryInformation = 0x294044, IoctlQueryStatus = 0x29404C;
    private const uint UnknownRate = 0x80000000, UnknownCapacity = 0xFFFFFFFF;
    private const uint BatterySystemBattery = 0x80000000;

    private SafeFileHandle? _handle;
    private uint _tag;
    private BatteryInformation? _info;
    private DateTime _infoRead;

    public BatteryWidgetReading? Read()
    {
        try
        {
            if (_handle is null && !Open()) return null;
            var wait = new BatteryWaitStatus { BatteryTag = _tag };
            if (!DeviceIoControl(_handle!, IoctlQueryStatus, ref wait, Marshal.SizeOf<BatteryWaitStatus>(),
                    out BatteryStatus status, Marshal.SizeOf<BatteryStatus>(), out _, IntPtr.Zero))
            {
                Close(); // the tag changes when the battery resets: open again next time
                return null;
            }

            // Full-charge capacity changes slowly: refresh it once a minute.
            if (_info is null || DateTime.UtcNow - _infoRead > TimeSpan.FromMinutes(1))
            {
                var query = new BatteryQueryInformation { BatteryTag = _tag, InformationLevel = 0 };
                if (DeviceIoControl(_handle!, IoctlQueryInformation, ref query, Marshal.SizeOf<BatteryQueryInformation>(),
                        out BatteryInformation info, Marshal.SizeOf<BatteryInformation>(), out _, IntPtr.Zero))
                {
                    _info = info;
                    _infoRead = DateTime.UtcNow;
                }
            }

            double? rate = unchecked((uint)status.Rate) == UnknownRate ? null : status.Rate / 1000.0;
            double? remaining = status.Capacity == UnknownCapacity ? null : status.Capacity / 1000.0;
            double? full = _info is { FullChargedCapacity: > 0 and not UnknownCapacity } i ? i.FullChargedCapacity / 1000.0 : null;
            double? design = _info is { DesignedCapacity: > 0 and not UnknownCapacity } d ? d.DesignedCapacity / 1000.0 : null;
            int? cycles = _info is { CycleCount: > 0 } c ? (int)c.CycleCount : null;
            return new BatteryWidgetReading((status.PowerState & 0x1) != 0, rate, remaining, full, design, cycles);
        }
        catch
        {
            Close();
            return null;
        }
    }

    private bool Open()
    {
        Guid classGuid = BatteryClass;
        IntPtr set = SetupDiGetClassDevs(ref classGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1)) return false;
        try
        {
            // GUID_DEVINTERFACE_BATTERY also lists peripheral batteries (mice, UPS): pick the system battery.
            for (uint index = 0; ; index++)
            {
                var data = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref classGuid, index, ref data)) return false;
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                if (size <= 0) continue;
                IntPtr detail = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6); // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, size, out _, IntPtr.Zero)) continue;
                    string? path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                    if (string.IsNullOrEmpty(path)) continue;
                    var handle = CreateFile(path, 0xC0000000, 0x3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
                    if (handle.IsInvalid) { handle.Dispose(); continue; }
                    uint noWait = 0;
                    if (!DeviceIoControl(handle, IoctlQueryTag, ref noWait, sizeof(uint), out uint tag, sizeof(uint), out _, IntPtr.Zero) || tag == 0)
                    {
                        handle.Dispose();
                        continue;
                    }
                    var query = new BatteryQueryInformation { BatteryTag = tag, InformationLevel = 0 };
                    if (!DeviceIoControl(handle, IoctlQueryInformation, ref query, Marshal.SizeOf<BatteryQueryInformation>(),
                            out BatteryInformation info, Marshal.SizeOf<BatteryInformation>(), out _, IntPtr.Zero))
                    {
                        handle.Dispose();
                        continue;
                    }
                    if ((info.Capabilities & BatterySystemBattery) == 0)
                    {
                        handle.Dispose();
                        continue;
                    }
                    _handle = handle;
                    _tag = tag;
                    _info = info;
                    _infoRead = DateTime.UtcNow;
                    return true;
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private void Close()
    {
        _handle?.Dispose();
        _handle = null;
        _tag = 0;
    }

    public void Dispose() => Close();

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData { public int CbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryWaitStatus { public uint BatteryTag; public uint Timeout; public uint PowerState; public uint LowCapacity; public uint HighCapacity; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryStatus { public uint PowerState; public uint Capacity; public uint Voltage; public int Rate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryQueryInformation { public uint BatteryTag; public int InformationLevel; public int AtRate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryInformation
    {
        public uint Capabilities;
        public byte Technology;
        public byte Reserved1, Reserved2, Reserved3;
        public uint Chemistry;
        public uint DesignedCapacity;
        public uint FullChargedCapacity;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
        public uint CriticalBias;
        public uint CycleCount;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid classGuid, uint index, ref SpDeviceInterfaceData data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr info);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref uint input, int inputSize, out uint output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref BatteryWaitStatus input, int inputSize, out BatteryStatus output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref BatteryQueryInformation input, int inputSize, out BatteryInformation output, int outputSize, out int returned, IntPtr overlapped);
}
