using PreySense.Core.Services;

namespace PreySense.Mode;

/// <summary>
/// A mode picked by hand stays until the power source changes. The saved plugged-in and battery modes (Settings'
/// dropdowns) are only the starting point at each plug-in or unplug: picking another mode by hand no longer
/// overwrites them, so unplugging always lands in the battery mode (Battery Max) again. Kept across sleep, Acer's
/// repeated power events and PreySense restarts, as long as the source is the one it was picked on.
/// </summary>
public static class ManualModeOverride
{
    /// <summary>
    /// The mode to use on <paramref name="source"/>, and whether the saved pick still holds (false: drop it, the source
    /// changed since it was made).
    /// </summary>
    public static (byte Mode, bool Keep) Resolve(byte? pickedMode, int? pickedSource, PowerSourceKind source, byte sourceDefault)
    {
        if (pickedMode is not byte mode || pickedSource is not int pickedOn || source == PowerSourceKind.Unknown)
            return (sourceDefault, pickedMode is null || source == PowerSourceKind.Unknown);
        return pickedOn == (int)source ? (mode, true) : (sourceDefault, false);
    }

    /// <summary>What to save for a pick: nothing when it is the source's own mode, otherwise the pick and its source.</summary>
    public static (byte? Mode, int? Source) Record(byte mode, PowerSourceKind source, byte sourceDefault) =>
        source == PowerSourceKind.Unknown || mode == sourceDefault ? (null, null) : (mode, (int)source);
}
