using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PreySense.Mode;

/// <summary>
/// Windows 11's energy saver (Quick Settings), switched on for Battery Max. Windows offers no supported way for a
/// program to do this: Settings keeps the switch in HKLM\...\Control\Power\EnergySaverState (1 on, 2 off, seen on
/// build 26300 by flipping it in Quick Settings). PreySense writes that value and asks the power service to re-read
/// its settings; Battery Max logs what Windows reports afterwards. Every other mode turns it off.
/// </summary>
public static class WindowsEnergySaver
{
    private const string PowerKey = @"SYSTEM\CurrentControlSet\Control\Power";
    private const string ValueName = "EnergySaverState";
    public const int On = 1;
    public const int Off = 2;

    /// <summary>1 on, 2 off; null when this Windows has no such value (older builds).</summary>
    public static int? ReadState()
    {
        using var key = Registry.LocalMachine.OpenSubKey(PowerKey);
        return key?.GetValue(ValueName) is int value ? value : null;
    }

    /// <summary>Writes the switch (needs admin) and asks the power service to apply it.</summary>
    public static void Write(int state)
    {
        using (var key = Registry.LocalMachine.OpenSubKey(PowerKey, writable: true)
            ?? throw new InvalidOperationException("Power settings key not found."))
            key.SetValue(ValueName, state, RegistryValueKind.DWord);
        ReapplyActiveScheme();
    }

    /// <summary>Leaving Battery Max: energy saver goes off whenever it is on, also when it was on before Battery Max.</summary>
    public static bool ShouldTurnOff(int? current) => current == On;

    /// <summary>Re-activating the current plan makes the power service read its settings again.</summary>
    private static void ReapplyActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr scheme) != 0 || scheme == IntPtr.Zero) return;
        try { PowerSetActiveScheme(IntPtr.Zero, scheme); }
        finally { LocalFree(scheme); }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, IntPtr schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
