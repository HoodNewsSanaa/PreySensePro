using PreySense.Core.Hardware;

namespace PreySense.Core.Services;

/// <summary>
/// USB-C charge mode: with Battery.UsbCAsBattery on, power coming in over USB-C (a power bank, or any USB-C charger:
/// the EC can't tell them apart) counts as battery for PreySense, so the battery mode and every battery saver stay on
/// and the power bank's charge goes further. The barrel charger always counts as plugged in. Windows itself still
/// sees the charger.
/// </summary>
public static class PowerSourcePolicy
{
    /// <summary>The source PreySense acts on, from Windows' reading and the EC's inlet.</summary>
    public static PowerSourceKind Effective(PowerSourceKind raw, bool usbCAsBattery, PowerInletKind? inlet) =>
        raw == PowerSourceKind.Ac && usbCAsBattery && inlet == PowerInletKind.UsbCPd ? PowerSourceKind.Battery : raw;

    /// <summary>
    /// True when the EC hasn't settled on an inlet yet right after plugging in (it still reads battery or unknown
    /// while Windows already reports AC): PreySense looks again a moment later.
    /// </summary>
    public static bool InletStillSettling(PowerSourceKind raw, bool usbCAsBattery, PowerInletKind? inlet) =>
        raw == PowerSourceKind.Ac && usbCAsBattery && inlet is null or PowerInletKind.Unknown or PowerInletKind.Battery;
}
