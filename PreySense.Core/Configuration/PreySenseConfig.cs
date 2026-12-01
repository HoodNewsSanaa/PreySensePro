using System;
using System.Linq;
using System.Text.Json.Serialization;
using PreySense.Mode;

namespace PreySense.Core.Configuration
{
    /// <summary>
    /// Root configuration model persisted to preysense.json.
    /// Units:
    /// - Power limits: Watts (W)
    /// - Time windows (Tau): Seconds (s)
    /// - Temperatures: Degrees Celsius (Â°C)
    /// - Fan Speeds / Percentages / Brightness / Opacity: Percent (0-100%)
    /// </summary>
    public sealed class PreySenseConfig
    {
        /// <summary>Preserves unrecognized settings when a newer file is edited by this build.</summary>
        [JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? AdditionalSettings { get; set; }

        public const int CurrentSchemaVersion = 2;

        /// <summary>Schema version of the configuration file.</summary>
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        /// <summary>Application preferences such as language, theme, startup, and debloating.</summary>
        public GeneralConfig General { get; set; } = new();

        /// <summary>Display settings including auto refresh rate.</summary>
        public DisplayConfig Display { get; set; } = new();

        /// <summary>Battery charge limit and USB charging settings.</summary>
        public BatteryConfig Battery { get; set; } = new();

        /// <summary>Session defaults such as active power mode and AC/Battery mode preferences.</summary>
        public SessionConfig Session { get; set; } = new();

        /// <summary>Hardware tuning profiles (CPU limits, GPU limits, and offsets) keyed by mode name.</summary>
        public TuningConfig Tuning { get; set; } = new();

        /// <summary>Per-mode custom fan curve settings.</summary>
        public FanConfig Fans { get; set; } = new();

        /// <summary>RGB Keyboard and Cover lighting configuration.</summary>
        public LightingConfig Lighting { get; set; } = new();

        /// <summary>On-Screen Display (OSD) overlay layout and metric preferences.</summary>
        public OverlayConfig Overlay { get; set; } = new();

        /// <summary>Opt-in game detection and executable-to-operating-mode profiles.</summary>
        public GamesConfig Games { get; set; } = new();

        public PreySenseConfig Clone() => new()
        {
            AdditionalSettings = AdditionalSettings is not null ? new Dictionary<string, System.Text.Json.JsonElement>(AdditionalSettings) : null,
            SchemaVersion = SchemaVersion,
            General = General?.Clone()!,
            Display = Display?.Clone()!,
            Battery = Battery?.Clone()!,
            Session = Session?.Clone()!,
            Tuning = Tuning?.Clone()!,
            Fans = Fans?.Clone()!,
            Lighting = Lighting?.Clone()!,
            Overlay = Overlay?.Clone()!,
            Games = Games?.Clone()!
        };
    }

    public sealed class GamesConfig
    {
        public bool Enabled { get; set; } = false;
        public bool ShowPerformanceModeControl { get; set; } = true;
        public bool ShowCpuBoostControl { get; set; } = true;
        public bool ShowCpuPowerLimitControl { get; set; } = true;
        public bool ShowGpuPowerLimitControl { get; set; } = true;
        public List<GameProfile> Profiles { get; set; } = new();

        public GamesConfig Clone() => new()
        {
            Enabled = Enabled,
            ShowPerformanceModeControl = ShowPerformanceModeControl,
            ShowCpuBoostControl = ShowCpuBoostControl,
            ShowCpuPowerLimitControl = ShowCpuPowerLimitControl,
            ShowGpuPowerLimitControl = ShowGpuPowerLimitControl,
            Profiles = Profiles?.Select(p => p?.Copy()!).ToList()!
        };
    }

    [JsonConverter(typeof(JsonStringEnumConverter<ApplicationTheme>))]
    public enum ApplicationTheme { Dark, Light, Glass }

    public sealed class GeneralConfig
    {
        /// <summary>UI Language code (e.g., 'en-US', 'zh-CN', 'hi-IN', 'es-ES', 'fr-FR', 'tr-TR').</summary>
        public string Language { get; set; } = "en-US";

        /// <summary>Selected appearance. Defaults to Dark when null.</summary>
        public ApplicationTheme? Theme { get; set; }

        /// <summary>Whether hardware tuning controls are enabled.</summary>
        public bool HardwareTuningEnabled { get; set; } = false;

        /// <summary>Fork: the user's choice to keep the Acer OEM services stopped and disabled.</summary>
        public bool AcerServicesDebloated { get; set; } = false;

        /// <summary>
        /// Fork: while PreySense's window is hidden or minimized, run its own work in Windows'
        /// efficiency mode and check the RTX less often, so PreySense doesn't keep the laptop out of low-power states.
        /// </summary>
        public bool SleepInBackground { get; set; } = true;

        /// <summary>
        /// Fork: while the Predator-key black screen is up, keep the laptop (and its screen, which is black) from
        /// sleeping for this many minutes (0 = Windows' own sleep and screen-off timers apply, 1–60).
        /// </summary>
        public int BlackScreenKeepAwakeMinutes { get; set; }

        /// <summary>
        /// Fork: selecting Battery Max switches the GPU mode to Optimus, keeps apps on the integrated GPU (RTX guard,
        /// preferred GPU Integrated graphics) whatever the mode's own settings say, offers to restart apps on the RTX, and
        /// sets the screen's lowest refresh rate once any GPU switch has settled.
        /// </summary>
        public bool BatteryMaxIntelOnly { get; set; } = true;

        /// <summary>
        /// Fork: the GPU mode (1 = Auto, 2 = dGPU Only) Battery Max switched away from to put the screen on Intel; put
        /// back when Battery Max ends, unless another GPU mode was picked meanwhile. Null when nothing is pending.
        /// </summary>
        public int? GpuModeBeforeBatteryMax { get; set; }

        /// <summary>
        /// Fork: plugging in or unplugging switches to the mode chosen for that power source. Off keeps the current mode
        /// until it's changed by hand.
        /// </summary>
        public bool SwitchModeWithPowerSource { get; set; } = true;

        public string? SkippedUpdateVersion { get; set; }
        public GeneralConfig Clone() => (GeneralConfig)MemberwiseClone();
    }

    public sealed class DisplayConfig
    {
        /// <summary>Automatically lower refresh rate when on battery.</summary>
        public bool AutoRefreshRate { get; set; } = false;

        public bool? LcdOverdriveSupported { get; set; }
        public bool LcdOverdriveEnabled { get; set; }

        public DisplayConfig Clone() => (DisplayConfig)MemberwiseClone();
    }

    public sealed class BatteryConfig
    {
        /// <summary>Power-off USB charging battery cutoff: 0 disables; 10, 20 or 30 percent.</summary>
        public int UsbPowerOffChargingCutoffPercent { get; set; } = 0;

        /// <summary>80% battery charge limiter enabled.</summary>
        public bool ChargeLimitEnabled { get; set; } = true;

        /// <summary>Fork: how far back the battery widget averages the drain, in seconds (default 5 minutes, rolling).</summary>
        public int WidgetAverageSeconds { get; set; } = 300;

        public BatteryConfig Clone() => (BatteryConfig)MemberwiseClone();
    }

    public sealed class SessionConfig
    {
        /// <summary>Active power mode (0 = Quiet, 1 = Balanced, 4 = Performance, 5 = Turbo, 6 = Eco).</summary>
        public byte ActivePowerMode { get; set; } = 1;

        /// <summary>Preferred power mode when connected to AC power.</summary>
        public byte AcPowerMode { get; set; } = 1;


        /// <summary>Preferred power mode when running on battery.</summary>
        public byte BatteryPowerMode { get; set; } = 6;

        /// <summary>Preferred GPU mode index: 0 = Integrated, 1 = Dynamic/Optimus, 2 = Discrete.</summary>
        public int GpuModePreference { get; set; } = 1;

        public SessionConfig Clone() => (SessionConfig)MemberwiseClone();
    }
}
