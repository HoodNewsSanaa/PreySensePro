using System;
using System.Threading;
using PreySense.Core.Configuration;

namespace PreySense.Mode
{
    /// <summary>
    /// Manages per-mode performance profiles, loading/saving from preysense.json
    /// and applying hardware settings when modes are switched.
    /// </summary>
    public static class ProfileManager
    {
        /// <summary>Optional store override for tests; production always uses <see cref="ConfigurationService.Instance"/>.</summary>
        public static ConfigurationService? ConfigurationStore { get; set; }

        /// <summary>The firmware's Eco operating mode.</summary>
        public const byte EcoMode = 0x06;

        /// <summary>
        /// Fork: "Battery Max", a PreySense-only mode. The firmware has nothing below Eco, so it runs the firmware's
        /// Eco mode with its own tuning profile, Mode Extras and fan curve on top. The value is not an Acer mode code
        /// and is never sent to the firmware: <see cref="FirmwareMode"/> turns it into Eco.
        /// </summary>
        public const byte BatteryMax = 0x10;

        public static bool IsSupportedMode(byte mode) => mode is 0 or 1 or 4 or 5 or 6 or BatteryMax;

        /// <summary>The Acer operating mode written to (and read back from) the firmware for a PreySense mode.</summary>
        public static byte FirmwareMode(byte mode) => mode == BatteryMax ? EcoMode : mode;

        /// <summary>
        /// Maps a mode code to its display name.
        /// </summary>
        public static string ModeToProfileName(byte mode)
        {
            return mode switch
            {
                0x00 => "Quiet",
                0x06 => "Eco",
                0x04 => "Performance",
                0x05 => "Turbo",
                0x01 => "Balanced",
                BatteryMax => "Battery Max",
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
        }

        /// <summary>
        /// The name factory defaults are captured under: Battery Max shares Eco's, since it runs the firmware's Eco mode.
        /// </summary>
        public static string FactoryProfileName(byte mode) => ModeToProfileName(FirmwareMode(mode));

        public static readonly string[] SourceProfileNames = { "Eco", "Quiet", "Balanced", "Performance", "Turbo", "Battery Max" };

        private static readonly byte[] SourceProfileModes = { 0x06, 0x00, 0x01, 0x04, 0x05, BatteryMax };

        public static int SourceProfileIndex(byte mode) => mode switch
        {
            0x06 => 0,
            0x00 => 1,
            0x01 => 2,
            0x04 => 3,
            0x05 => 4,
            BatteryMax => 5,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        public static byte SourceProfileMode(int index)
            => index >= 0 && index < SourceProfileModes.Length ? SourceProfileModes[index] : throw new ArgumentOutOfRangeException(nameof(index));

        /// <summary>Battery source-profile fallback when no dropdown selection is set.</summary>
        public static byte DefaultBatterySourceMode => 0x06;

        /// <summary>Resolves a battery source-profile index, defaulting to Eco when unset.</summary>
        public static int BatterySourceProfileIndexOrDefault(int index)
            => index >= 0 && index < SourceProfileModes.Length ? index : SourceProfileIndex(DefaultBatterySourceMode);

        /// <summary>Resolves a battery source-profile mode, defaulting to Eco when unset.</summary>
        public static byte BatterySourceProfileModeOrDefault(int index)
            => SourceProfileMode(BatterySourceProfileIndexOrDefault(index));
    }

    /// <summary>
    /// Fork: keeps Battery Max apart from Eco at the hardware boundary. Asking for Battery Max writes Eco to the
    /// firmware and remembers the choice; reading the firmware back as Eco then reports Battery Max, so every check
    /// that compares the selected mode with the firmware's keeps working. When the firmware is found in any other
    /// mode, or Eco itself is chosen, Battery Max is forgotten.
    /// </summary>
    public sealed class SelectedPowerMode
    {
        private int _batteryMax;

        public bool IsBatteryMax => Volatile.Read(ref _batteryMax) == 1;

        /// <summary>The firmware mode to write for a requested mode.</summary>
        public static byte ToFirmware(byte mode) => ProfileManager.FirmwareMode(mode);

        /// <summary>Records a mode the firmware accepted.</summary>
        public void Selected(byte mode) => Volatile.Write(ref _batteryMax, mode == ProfileManager.BatteryMax ? 1 : 0);

        /// <summary>The PreySense mode for a firmware readback.</summary>
        public byte FromFirmware(byte firmwareMode)
        {
            if (firmwareMode == ProfileManager.EcoMode)
                return IsBatteryMax ? ProfileManager.BatteryMax : firmwareMode;
            if (ProfileManager.IsSupportedMode(firmwareMode))
                Volatile.Write(ref _batteryMax, 0); // the firmware moved on by itself
            return firmwareMode;
        }
    }
}
