using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PreySense.Core.Hardware;

/// <summary>One reading straight from Windows' battery driver.</summary>
/// <param name="RateMilliwatts">Negative while discharging, positive while charging; null when unknown.</param>
public readonly record struct BatteryDriverStatus(bool? OnAcPower, int? RateMilliwatts, double? CapacityMilliwattHours);

/// <summary>
/// Fork: asks Windows' battery driver directly (IOCTL_BATTERY_QUERY_STATUS). WMI's BatteryStatus only gets a new
/// value when something asks the driver, so it can lag by 2–20 seconds; asking the driver gets the firmware's latest
/// reading, which on these laptops changes about once a second. Reading it never wakes the RTX.
/// </summary>
public sealed class BatteryDriver : IDisposable
{
    private static readonly Guid BatteryClass = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");
    private const uint DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;
    private const uint IoctlBatteryQueryTag = 0x294040, IoctlBatteryQueryStatus = 0x29404C;
    private const uint PowerOnLine = 0x1;
    private const uint UnknownRate = 0x80000000, UnknownCapacity = 0xFFFFFFFF;

    private SafeFileHandle? _handle;
    private uint _tag;
    private int _failures;

    /// <summary>The latest reading, or null when the driver can't be read (then callers use WMI).</summary>
    public BatteryDriverStatus? Query()
    {
        if (_failures >= 5) return null; // not this laptop's way: stop trying
        try
        {
            if (_handle is null && !Open()) { _failures++; return null; }
            var wait = new BatteryWaitStatus { BatteryTag = _tag };
            if (!DeviceIoControl(_handle!, IoctlBatteryQueryStatus, ref wait, Marshal.SizeOf<BatteryWaitStatus>(),
                    out BatteryStatus status, Marshal.SizeOf<BatteryStatus>(), out _, IntPtr.Zero))
            {
                Close(); // the battery's tag changes when it's swapped or reset: open it again next time
                _failures++;
                return null;
            }
            _failures = 0;
            return FromStatus(status.PowerState, status.Capacity, status.Rate);
        }
        catch
        {
            Close();
            _failures++;
            return null;
        }
    }

    /// <summary>Turns the driver's raw fields into a reading (the unknown markers become null).</summary>
    internal static BatteryDriverStatus FromStatus(uint powerState, uint capacity, int rate) => new(
        (powerState & PowerOnLine) != 0,
        unchecked((uint)rate) == UnknownRate ? null : rate,
        capacity == UnknownCapacity ? null : capacity);

    private bool Open()
    {
        Guid classGuid = BatteryClass;
        IntPtr set = SetupDiGetClassDevs(ref classGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1)) return false;
        try
        {
            var data = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
            if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref classGuid, 0, ref data)) return false;
            SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
            if (size <= 0) return false;
            IntPtr detail = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6); // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize
                if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, size, out _, IntPtr.Zero)) return false;
                string? path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                if (string.IsNullOrEmpty(path)) return false;
                var handle = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero,
                    OpenExisting, FileAttributeNormal, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); return false; }
                uint noWait = 0;
                if (!DeviceIoControl(handle, IoctlBatteryQueryTag, ref noWait, sizeof(uint), out uint tag, sizeof(uint), out _, IntPtr.Zero)
                    || tag == 0)
                {
                    handle.Dispose();
                    return false;
                }
                _handle = handle;
                _tag = tag;
                return true;
            }
            finally { Marshal.FreeHGlobal(detail); }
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

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1, FileShareWrite = 0x2, OpenExisting = 3, FileAttributeNormal = 0x80;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData { public int CbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryWaitStatus { public uint BatteryTag; public uint Timeout; public uint PowerState; public uint LowCapacity; public uint HighCapacity; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryStatus { public uint PowerState; public uint Capacity; public uint Voltage; public int Rate; }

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
}
