using System;
using System.Linq;
using System.Text.Json;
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

        /// <summary>SchemaVersion 4 (minimum supported upgrade baseline: public v3.3.3).</summary>
        public const int CurrentSchemaVersion = 4;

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
            Overlay = Overlay?.Clone()!
        };
    }

    [JsonConverter(typeof(ApplicationThemeJsonConverter))]
    public enum ApplicationTheme { Dark, Light, Glass, Charcoal, Graphite, Midnight, Predator, Nord, Mocha, OledBlack, Obsidian, Ember, Forest, Paper }

    public sealed class ApplicationThemeJsonConverter : JsonConverter<ApplicationTheme>
    {
        public override ApplicationTheme Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numeric))
                return Enum.IsDefined((ApplicationTheme)numeric) ? (ApplicationTheme)numeric : ApplicationTheme.Dark;

            if (reader.TokenType != JsonTokenType.String)
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    reader.Skip();
                return ApplicationTheme.Dark;
            }
            string? raw = reader.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return ApplicationTheme.Dark;
            return Enum.TryParse<ApplicationTheme>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : ApplicationTheme.Dark;
        }

        public override void Write(Utf8JsonWriter writer, ApplicationTheme value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    [JsonConverter(typeof(UpdateCheckFrequencyJsonConverter))]
    public enum UpdateCheckFrequency { OnStartup, Daily, Weekly, Never }

    public sealed class UpdateCheckFrequencyJsonConverter : JsonConverter<UpdateCheckFrequency>
    {
        public override UpdateCheckFrequency Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numeric))
                return Enum.IsDefined((UpdateCheckFrequency)numeric) ? (UpdateCheckFrequency)numeric : UpdateCheckFrequency.Daily;

            string? raw = reader.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return UpdateCheckFrequency.Daily;
            return Enum.TryParse<UpdateCheckFrequency>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : UpdateCheckFrequency.Daily;
        }

        public override void Write(Utf8JsonWriter writer, UpdateCheckFrequency value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    public enum AccentColorMode { ThemeDefault, Windows, Custom }

    public sealed class GeneralConfig
    {
        public const ApplicationTheme DefaultTheme = ApplicationTheme.Graphite;

        /// <summary>UI Language code (e.g., 'en-US', 'zh-CN', 'hi-IN', 'es-ES', 'fr-FR', 'tr-TR').</summary>
        public string Language { get; set; } = "en-US";
        public Services.TemperatureUnitPreference TemperatureUnit { get; set; } = Services.TemperatureUnitPreference.Celsius;

        /// <summary>Selected built-in appearance. Defaults to Graphite.</summary>
        public ApplicationTheme? Theme { get; set; } = DefaultTheme;
        public AccentColorMode AccentMode { get; set; } = AccentColorMode.ThemeDefault;
        public string CustomAccentColor { get; set; } = "#00AEC7";

        /// <summary>Automatic update check frequency. Defaults to Daily.</summary>
        public UpdateCheckFrequency UpdateCheckFrequency { get; set; } = UpdateCheckFrequency.Daily;

        /// <summary>Whether hardware tuning controls are enabled.</summary>
        public bool HardwareTuningEnabled { get; set; } = false;

        /// <summary>Whether verbose debug logging is enabled.</summary>
        public bool DebugLogging { get; set; } = false;

        public DateTimeOffset? LastUpdateCheckUtc { get; set; }

        public string? LastUpdateCheckVersion { get; set; }

        public string? SkippedUpdateVersion { get; set; }

        /// <summary>
        /// Minutes the laptop stays awake while the Predator-key black screen is up (0 = Windows' own timers decide).
        /// </summary>
        public int BlackScreenKeepAwakeMinutes { get; set; }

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

        /// <summary>UTC timestamp of the last firmware-confirmed battery calibration completion (WMI event 0x0B, byte1=1).</summary>
        public DateTimeOffset? LastCalibratedUtc { get; set; }

        /// <summary>True while a PreySense-initiated battery calibration cycle is awaiting completion or cancellation.</summary>
        public bool CalibrationInProgress { get; set; }

        /// <summary>Seconds the battery widget averages the discharge rate over (30 to 1800).</summary>
        public int WidgetAverageSeconds { get; set; } = 300;

        /// <summary>True when the battery widget was left open: it reopens with PreySense.</summary>
        public bool WidgetOpen { get; set; }

        /// <summary>The battery widget's last position (device-independent pixels); null puts it top-right.</summary>
        public double? WidgetLeft { get; set; }
        public double? WidgetTop { get; set; }

        /// <summary>Show the battery session and health lines in the widget.</summary>
        public bool WidgetShowDetails { get; set; } = true;

        public double WidgetOpacity { get; set; } = 1.0;

        /// <summary>USB-C charge mode: power over USB-C (a power bank) counts as battery, so the battery savers stay on.</summary>
        public bool UsbCAsBattery { get; set; }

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

        /// <summary>A mode picked by hand, kept until the power source changes (null: the source's own mode).</summary>
        public byte? ManualMode { get; set; }

        /// <summary>The power source <see cref="ManualMode"/> was picked on (PowerSourceKind: 1 battery, 2 plugged in).</summary>
        public int? ManualModeSource { get; set; }

        public SessionConfig Clone() => (SessionConfig)MemberwiseClone();
    }
}
