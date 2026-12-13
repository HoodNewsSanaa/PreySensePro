namespace PreySense.Battery;

/// <summary>
/// The 80% charge limit lives in the firmware, which has been seen dropping it (Dec 10: the battery charged past 80%
/// right after waking from sleep and overnight after a shutdown, though every start had sent the limit). PreySense
/// reads the firmware's real charge mode at start, wake and exit, logs it, and sends the limit again when it finds Full.
/// </summary>
public static class ChargeLimitCheck
{
    public enum Action
    {
        /// <summary>The firmware matches the setting.</summary>
        None,
        /// <summary>The limit is on in PreySense but the firmware charges to full: send it again.</summary>
        Resend,
        /// <summary>Calibration is running, or the mode can't be read: leave the firmware alone.</summary>
        LeaveAlone
    }

    public static Action Decide(bool limitWanted, BatteryHealthControlState firmware) => firmware switch
    {
        BatteryHealthControlState.Full => limitWanted ? Action.Resend : Action.None,
        BatteryHealthControlState.Optimized => Action.None,
        _ => Action.LeaveAlone
    };
}
