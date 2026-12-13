using System;
using System.Runtime.InteropServices;

namespace PreySense.Mode;

/// <summary>
/// Windows 11's energy saver (Quick Settings): on in Battery Max, off in every other mode. Windows offers no supported
/// way for a program to switch it. Settings does it by publishing a Windows notification (WNF state
/// 0x41C6013DA3BC3075, 4 bytes: 1 on, 2 off); the power service applies it and saves it as
/// HKLM\...\Control\Power\EnergySaverState. Found in SettingsHandlers_OneCore_BatterySaver.dll and checked on build
/// 26300: publishing 1 turned energy saver on and 2 turned it off. Needs no admin.
/// </summary>
public static class WindowsEnergySaver
{
    private const ulong EnergySaverStateName = 0x41C6013DA3BC3075;
    public const int On = 1;
    public const int Off = 2;

    /// <summary>1 on, 2 off; null when this Windows has no such state (older builds).</summary>
    public static int? ReadState()
    {
        ulong name = EnergySaverStateName;
        var buffer = new byte[4];
        uint size = (uint)buffer.Length;
        int status = NtQueryWnfStateData(ref name, IntPtr.Zero, IntPtr.Zero, out _, buffer, ref size);
        if (status != 0 || size != 4) return null;
        int value = BitConverter.ToInt32(buffer, 0);
        return value is On or Off ? value : null;
    }

    /// <summary>Switches energy saver as Settings does.</summary>
    public static void Write(int state)
    {
        int status = RtlPublishWnfStateData(EnergySaverStateName, IntPtr.Zero, BitConverter.GetBytes(state), 4, IntPtr.Zero);
        if (status != 0)
            throw new InvalidOperationException($"Windows refused the energy saver change (0x{status:X8}).");
    }

    /// <summary>Leaving Battery Max: energy saver goes off whenever it is on, also when it was on before Battery Max.</summary>
    public static bool ShouldTurnOff(int? current) => current == On;

    [DllImport("ntdll.dll")]
    private static extern int RtlPublishWnfStateData(ulong stateName, IntPtr typeId, byte[] buffer, uint length, IntPtr explicitScope);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryWnfStateData(ref ulong stateName, IntPtr typeId, IntPtr explicitScope,
        out uint changeStamp, byte[] buffer, ref uint bufferSize);
}
