using System;
using System.Runtime.InteropServices;

namespace PreySense.Mode;

/// <summary>
/// Windows' "PCI Express → Link State Power Management" (ASPM) on the active power plan: 0 = Off, 1 = Moderate,
/// 2 = Maximum power savings. Lets PCIe links (SSD, Wi-Fi, …) drop into low-power states, which the processor needs
/// before it can reach its deepest package sleep states.
/// </summary>
public static class PcieLinkPowerSaving
{
    public const int Off = 0;
    public const int Moderate = 1;
    public const int Maximum = 2;

    private static readonly Guid Subgroup = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    private static readonly Guid Setting = new("ee12f906-d277-404b-b6da-e5fa1a576df5");

    /// <summary>The plugged-in and battery values on the active plan; null when Windows can't read them.</summary>
    public static (int Ac, int Dc)? Read()
    {
        if (!TryGetActiveScheme(out Guid scheme)) return null;
        return PowerReadACValueIndex(0, in scheme, in Subgroup, in Setting, out uint ac) == 0
            && PowerReadDCValueIndex(0, in scheme, in Subgroup, in Setting, out uint dc) == 0
            ? ((int)ac, (int)dc)
            : null;
    }

    /// <summary>Writes both values to the active plan and makes Windows use them now.</summary>
    public static bool Write(int ac, int dc)
    {
        if (!TryGetActiveScheme(out Guid scheme)) return false;
        uint acError = PowerWriteACValueIndex(0, in scheme, in Subgroup, in Setting, (uint)Math.Clamp(ac, Off, Maximum));
        uint dcError = PowerWriteDCValueIndex(0, in scheme, in Subgroup, in Setting, (uint)Math.Clamp(dc, Off, Maximum));
        return acError == 0 && dcError == 0 && PowerSetActiveScheme(0, in scheme) == 0;
    }

    private static bool TryGetActiveScheme(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (PowerGetActiveScheme(0, out nint pointer) != 0 || pointer == 0) return false;
        try { scheme = Marshal.PtrToStructure<Guid>(pointer); return true; }
        finally { LocalFree(pointer); }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(nint rootKey, out nint scheme);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(nint rootKey, in Guid scheme);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(nint rootKey, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(nint rootKey, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(nint rootKey, in Guid scheme, in Guid subgroup, in Guid setting, uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(nint rootKey, in Guid scheme, in Guid subgroup, in Guid setting, uint value);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint allocation);
}
