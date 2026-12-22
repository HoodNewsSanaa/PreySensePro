using System;
using System.Runtime.InteropServices;

namespace PreySense.Mode;

/// <summary>One setting of a Windows power plan, with its plugged-in (AC) and battery (DC) values.</summary>
public sealed record WindowsPlanSetting(Guid Subgroup, Guid Setting)
{
    /// <summary>Sleep → Hibernate after, in seconds (0: never).</summary>
    public static readonly WindowsPlanSetting HibernateAfter = new(
        new("238c9fa8-0aad-41ed-83f4-97be242c8f20"), new("9d7815a6-7ee4-497e-8888-515a05f02364"));

    public const uint HibernateAfterSeconds = 3600;

    /// <summary>An hour, unless the plan already hibernates sooner.</summary>
    public static uint HibernateSeconds(uint current) =>
        current is > 0 and <= HibernateAfterSeconds ? current : HibernateAfterSeconds;

    /// <summary>The original comes back, unless the value was changed by someone else since it was applied.</summary>
    public static uint ValueToRestore(uint current, uint applied, uint original) => current == applied ? original : current;

    public static Guid? ActiveScheme()
    {
        if (PowerGetActiveScheme(0, out nint pointer) != 0 || pointer == 0) return null;
        try { return Marshal.PtrToStructure<Guid>(pointer); }
        finally { LocalFree(pointer); }
    }

    public (uint Ac, uint Dc)? Read(Guid scheme) =>
        PowerReadACValueIndex(0, in scheme, Subgroup, Setting, out uint ac) == 0
        && PowerReadDCValueIndex(0, in scheme, Subgroup, Setting, out uint dc) == 0
            ? (ac, dc)
            : null;

    /// <summary>Writes both values, and makes Windows use them now if the plan is the active one.</summary>
    public bool Write(Guid scheme, uint ac, uint dc)
    {
        uint acError = PowerWriteACValueIndex(0, in scheme, Subgroup, Setting, ac);
        uint dcError = PowerWriteDCValueIndex(0, in scheme, Subgroup, Setting, dc);
        return acError == 0 && dcError == 0 && (ActiveScheme() != scheme || PowerSetActiveScheme(0, in scheme) == 0);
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
