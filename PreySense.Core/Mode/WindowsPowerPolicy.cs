namespace PreySense.Mode
{
    /// <summary>
    /// Maps Acer performance modes to the Windows overlay scheme PreySense applies
    /// on every mode switch. This is not a user-editable per-mode setting.
    /// </summary>
    public static class WindowsPowerPolicy
    {
        public const int OverlayEfficiency = 0;
        public const int OverlayBalanced = 1;
        public const int OverlayPerformance = 2;

        public static int OverlaySchemeForMode(byte acerMode)
        {
            return ProfileManager.FirmwareMode(acerMode) switch
            {
                0x00 or 0x06 => OverlayEfficiency,
                0x04 or 0x05 => OverlayPerformance,
                0x01 => OverlayBalanced,
                _ => throw new ArgumentOutOfRangeException(nameof(acerMode))
            };
        }

        public static Guid OverlayGuid(int overlay) => overlay switch
        {
            OverlayEfficiency => PreySense.Helpers.AcerWmi.WindowsPowerOverlayEfficiency,
            OverlayPerformance => PreySense.Helpers.AcerWmi.WindowsPowerOverlayPerformance,
            _ => PreySense.Helpers.AcerWmi.WindowsPowerOverlayBalanced
        };

        /// <summary>
        /// Fork: Windows keeps one power mode overlay for plugged in and one for battery, and setting it only changes
        /// the one for the current power source. A mode picked while plugged in left the battery overlay at whatever
        /// was set last on battery (Best performance after a Turbo switch, overriding Battery Max's EPP, CPU cap and
        /// core parking). Called again when the power source changes. Returns true when it had to change it.
        /// </summary>
        public static bool EnsureOverlayForMode(byte acerMode)
        {
            try
            {
                Guid wanted = OverlayGuid(OverlaySchemeForMode(acerMode));
                if (PowerGetActualOverlayScheme(out Guid actual) == 0 && actual == wanted
                    && PowerGetEffectiveOverlayScheme(out Guid effective) == 0 && effective == wanted)
                    return false;
                return PowerSetActiveOverlayScheme(wanted) == 0;
            }
            catch (EntryPointNotFoundException) { return false; }
            catch (ArgumentOutOfRangeException) { return false; }
        }

        [System.Runtime.InteropServices.DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveOverlayScheme(Guid scheme);

        [System.Runtime.InteropServices.DllImport("powrprof.dll")]
        private static extern uint PowerGetActualOverlayScheme(out Guid scheme);

        [System.Runtime.InteropServices.DllImport("powrprof.dll")]
        private static extern uint PowerGetEffectiveOverlayScheme(out Guid scheme);
    }
}
