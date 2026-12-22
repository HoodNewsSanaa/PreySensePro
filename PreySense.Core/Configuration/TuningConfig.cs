using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace PreySense.Core.Configuration
{
    public sealed class TuningConfig
    {
        /// <summary>Preserves unrecognized settings when a newer file is edited by this build.</summary>
        [JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? AdditionalSettings { get; set; }

        /// <summary>Hardware default power limit in Watts detected via NVML or factory calibration.</summary>
        [JsonPropertyOrder(8)]
        public int? GpuBasePowerWatts { get; set; }

        /// <summary>Whether factory calibration found the Acer ERM4 GPU profile table.</summary>
        public bool? Erm4GpuProfilesSupported { get; set; }

        /// <summary>Global static CPU PL1 from MSR 0x610 at calibration (RAPL package floor).</summary>
        [JsonPropertyOrder(12)]
        public int? FactoryStaticCpuPl1Watts { get; set; }

        /// <summary>Global static CPU PL2 from MSR 0x610 at calibration (RAPL package floor).</summary>
        [JsonPropertyOrder(13)]
        public int? FactoryStaticCpuPl2Watts { get; set; }

        /// <summary>Driver-read factory profiles, saved only after all five modes were captured.</summary>
        [JsonPropertyOrder(14)]
        public Dictionary<string, ModeTuningConfig> FactoryDefaults { get; set; } = new();

        /// <summary>Requested EC ACTP adapter power-limit preset in Watts (180, 230, or 330).</summary>
        [JsonPropertyOrder(15)]
        public int? AdapterPowerLimitWatts { get; set; }

        /// <summary>Tracks migration of legacy 330 W (0x0A -> 0x09) ACTP preset configs across SchemaVersion 4 builds.</summary>
        [JsonPropertyOrder(16)]
        public int AdapterPowerPresetVersion { get; set; }

        /// <summary>Highest higher-than-factory ACTP wattage explicitly confirmed by the user for a rated adapter.</summary>
        [JsonPropertyOrder(19)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? AdapterPowerLimitConfirmedWatts { get; set; }

        /// <summary>Persisted ownership snapshot of Windows processor policy values modified by PreySense.</summary>
        [JsonPropertyOrder(17)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ProcessorPolicySnapshotState? ProcessorPolicySnapshot { get; set; }

        /// <summary>Persisted state and backup metadata for granular Intel EPO DriverData overrides.</summary>
        [JsonPropertyOrder(18)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IntelEpoOverrideState? IntelEpoOverride { get; set; }

        /// <summary>Global CPU thermal limit (TCC activation temperature) and the factory offset to restore.</summary>
        [JsonPropertyOrder(34)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CpuThermalLimitSettings? CpuThermalLimit { get; set; }

        /// <summary>RTX Guard: NVIDIA services it stopped, started again when the guard ends (also after a crash).</summary>
        [JsonPropertyOrder(19)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? RtxGuardStoppedServices { get; set; }

        /// <summary>RTX Guard: apps it set to "Power saving" after they woke the RTX (program paths or Store app IDs).</summary>
        [JsonPropertyOrder(20)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? RtxGuardMovedApps { get; set; }

        /// <summary>RTX Guard: "High performance" apps it switched to Power saving, with the user's original value.</summary>
        [JsonPropertyOrder(21)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? RtxGuardOverriddenApps { get; set; }

        /// <summary>RTX Guard: true while it has the RTX's HDMI/DisplayPort audio controller turned off.</summary>
        [JsonPropertyOrder(22)]
        public bool RtxGuardDisabledAudio { get; set; }

        /// <summary>
        /// Move off RTX: NVIDIA's global preferred GPU as it was before it was set to Integrated; put back when a mode
        /// without RTX Guard is chosen. Null when PreySense hasn't changed it.
        /// </summary>
        [JsonPropertyOrder(23)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public NvidiaPreferredGpuConfig? RtxGuardNvidiaPreferredGpu { get; set; }

        /// <summary>
        /// Battery Max: the plan's PCIe link power saving values from before it set Maximum; written back in other
        /// modes and at quit (also after a crash). Null when PreySense hasn't changed them.
        /// </summary>
        [JsonPropertyOrder(24)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PcieSavingConfig? BatteryMaxPcieOriginal { get; set; }

        /// <summary>Battery Max turned Bluetooth off (nothing was connected); turned back on when it ends.</summary>
        [JsonPropertyOrder(25)]
        public bool BatteryMaxTurnedBluetoothOff { get; set; }

        /// <summary>Battery Max turned Windows' transparency effects off; turned back on when it ends.</summary>
        [JsonPropertyOrder(26)]
        public bool BatteryMaxTurnedTransparencyOff { get; set; }

        /// <summary>True while RTX Guard hides NVIDIA's Vulkan driver (VK_LOADER_DRIVERS_DISABLE), so a crash can't leave it hidden.</summary>
        [JsonPropertyOrder(27)]
        public bool RtxGuardVulkanHidden { get; set; }

        /// <summary>The user's own VK_LOADER_DRIVERS_DISABLE value from before RTX Guard changed it (null: not set).</summary>
        [JsonPropertyOrder(28)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RtxGuardVulkanOriginal { get; set; }

        /// <summary>Office/NVIDIA scheduled tasks Battery Max disabled (full paths); enabled again when it ends.</summary>
        [JsonPropertyOrder(29)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? BatteryMaxPausedTasks { get; set; }

        /// <summary>Battery Max stopped Intel Graphics Software's service; started again when it ends.</summary>
        [JsonPropertyOrder(30)]
        public bool BatteryMaxStoppedIntelGraphics { get; set; }

        /// <summary>True while Battery Max adds the skip-DX12-info flag to WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS.</summary>
        [JsonPropertyOrder(31)]
        public bool BatteryMaxWebView2FlagSet { get; set; }

        /// <summary>The user's own WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS from before Battery Max changed it (null: not set).</summary>
        [JsonPropertyOrder(32)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BatteryMaxWebView2Original { get; set; }

        /// <summary>Windows energy saver's state when Battery Max started (null: Battery Max isn't holding it on); the next mode turns it off.</summary>
        [JsonPropertyOrder(33)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? BatteryMaxEnergySaverOriginal { get; set; }

        /// <summary>Version of the recommended Battery Max tuning defaults already applied to this file (0: not yet).</summary>
        [JsonPropertyOrder(35)]
        public int BatteryMaxDefaultsVersion { get; set; }

        /// <summary>Registry values the per-mode Windows extras changed, with their originals, so they are put back when the mode ends or after a crash.</summary>
        [JsonPropertyOrder(36)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<OwnedRegistryBackup>? WindowsExtraRegistryBackups { get; set; }

        /// <summary>Windows services a keep-closed process rule stopped; started again when the mode ends or at quit (also after a crash). Null when none.</summary>
        [JsonPropertyOrder(37)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? ProcessClosedStoppedServices { get; set; }

        /// <summary>Battery Max's hibernate saver: the plan's "Hibernate after" from before (null: not changed).</summary>
        [JsonPropertyOrder(38)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PlanSettingBackup? BatteryMaxHibernateOriginal { get; set; }

        /// <summary>
        /// True when all five modes have valid CPU factory limits. GPU ERM4 fields may be
        /// </summary>
        [JsonIgnore]
        public bool HasFactoryDefaults => new[] { "Eco", "Quiet", "Balanced", "Performance", "Turbo" }
            .All(name => FactoryDefaults != null && FactoryDefaults.TryGetValue(name, out var profile)
                && profile != null && HasValidFactoryCpu(profile));

        [JsonIgnore]
        public bool HasFactoryGpuProfiles => Erm4GpuProfilesSupported != false && HasFactoryDefaults && FactoryDefaults.Values.All(p => p.GpuWatts is > 0);

        private static bool HasValidFactoryCpu(ModeTuningConfig profile) =>
            profile.CpuPl1Watts is >= 5 and <= 1000
            && profile.CpuPl2Watts is >= 5 and <= 1000
            && profile.TauSeconds is >= 0 and <= 449;

        [JsonIgnore]
        public bool HasFactoryStaticCpuLimits =>
            FactoryStaticCpuPl1Watts is >= 5 and <= 1000
            && FactoryStaticCpuPl2Watts is >= 5 and <= 1000;

        [JsonPropertyOrder(2)]
        public ModeTuningConfig Quiet { get; set; } = new();

        [JsonPropertyOrder(3)]
        public ModeTuningConfig Eco { get; set; } = new();

        [JsonPropertyOrder(4)]
        public ModeTuningConfig Balanced { get; set; } = new();

        [JsonPropertyOrder(5)]
        public ModeTuningConfig Performance { get; set; } = new();

        [JsonPropertyOrder(6)]
        public ModeTuningConfig Turbo { get; set; } = new();

        /// <summary>PreySense Pro Battery Max: its own tuning on top of the firmware's Eco mode.</summary>
        [JsonPropertyOrder(7)]
        public ModeTuningConfig BatteryMax { get; set; } = CreateDefaultBatteryMax();

        /// <summary>
        /// Battery Max's recommended out-of-the-box tuning (ThrottleStop/ParkControl/Process Lasso/ZeroHook
        /// equivalents), used for new files and once for existing files by <c>BatteryMaxDefaultsVersion</c>.
        /// </summary>
        public static ModeTuningConfig CreateDefaultBatteryMax() => new()
        {
            ApplyCpuProcessorPolicy = true,
            CpuEnergyPerformancePreferencePercent = 80,
            CpuMinProcessorStatePercent = 0,
            ApplyCoreParking = true,
            CpuMinUnparkedCoresPercent = 0,
            CpuMaxUnparkedCoresPercent = 100,
            CpuParkEagerly = true,
            CpuCoreScheduling = PreySense.Mode.WindowsProcessorPolicy.SchedulingPreferECores,
            CpuHeteroParking = true,
            ApplyProcessTuning = true,
            ProcessEfficiencyMode = true,
            ProcessLowerPriority = true,
            ProcessPreferECores = true,
            ProcessClosePhoneLink = true,
            ProcessCloseAcerAico = true,
            ProcessStopAcerServices = true,
            ProcessClosedApps = PreySense.Mode.BackgroundProcessCloser.WidgetProcesses.ToList(),
            ProcessClosedServices = PreySense.Mode.BackgroundProcessCloser.BatteryMaxUnusedServices.ToList(),
            ApplyWindowsExtras = true,
            WindowsExtraEdgeBackgroundOff = true,
            WindowsExtraGameDvrOff = true,
            WindowsExtraDynamicLightingOff = true,
            WindowsExtraMmcReserveLow = true,
            WindowsExtraKeyboardLightOff = true,
        };

        public TuningConfig Clone() => new()
        {
            AdditionalSettings = AdditionalSettings is not null ? new Dictionary<string, System.Text.Json.JsonElement>(AdditionalSettings) : null,
            GpuBasePowerWatts = GpuBasePowerWatts,
            Erm4GpuProfilesSupported = Erm4GpuProfilesSupported,
            FactoryStaticCpuPl1Watts = FactoryStaticCpuPl1Watts,
            FactoryStaticCpuPl2Watts = FactoryStaticCpuPl2Watts,
            FactoryDefaults = FactoryDefaults?.ToDictionary(kvp => kvp.Key, kvp => kvp.Value?.Clone()!)!,
            AdapterPowerLimitWatts = AdapterPowerLimitWatts,
            AdapterPowerPresetVersion = AdapterPowerPresetVersion,
            AdapterPowerLimitConfirmedWatts = AdapterPowerLimitConfirmedWatts,
            ProcessorPolicySnapshot = ProcessorPolicySnapshot?.Clone(),
            IntelEpoOverride = IntelEpoOverride?.Clone(),
            CpuThermalLimit = CpuThermalLimit,
            RtxGuardStoppedServices = RtxGuardStoppedServices?.ToList(),
            RtxGuardMovedApps = RtxGuardMovedApps?.ToList(),
            RtxGuardOverriddenApps = RtxGuardOverriddenApps is null
                ? null
                : new Dictionary<string, string>(RtxGuardOverriddenApps, StringComparer.OrdinalIgnoreCase),
            RtxGuardDisabledAudio = RtxGuardDisabledAudio,
            RtxGuardNvidiaPreferredGpu = RtxGuardNvidiaPreferredGpu is null ? null : RtxGuardNvidiaPreferredGpu with { },
            BatteryMaxPcieOriginal = BatteryMaxPcieOriginal,
            BatteryMaxTurnedBluetoothOff = BatteryMaxTurnedBluetoothOff,
            BatteryMaxTurnedTransparencyOff = BatteryMaxTurnedTransparencyOff,
            RtxGuardVulkanHidden = RtxGuardVulkanHidden,
            RtxGuardVulkanOriginal = RtxGuardVulkanOriginal,
            BatteryMaxPausedTasks = BatteryMaxPausedTasks?.ToList(),
            BatteryMaxStoppedIntelGraphics = BatteryMaxStoppedIntelGraphics,
            BatteryMaxWebView2FlagSet = BatteryMaxWebView2FlagSet,
            BatteryMaxWebView2Original = BatteryMaxWebView2Original,
            BatteryMaxEnergySaverOriginal = BatteryMaxEnergySaverOriginal,
            BatteryMaxDefaultsVersion = BatteryMaxDefaultsVersion,
            BatteryMaxHibernateOriginal = BatteryMaxHibernateOriginal,
            WindowsExtraRegistryBackups = WindowsExtraRegistryBackups?.Select(b => b.Clone()).ToList(),
            ProcessClosedStoppedServices = ProcessClosedStoppedServices?.ToList(),
            Quiet = Quiet?.Clone()!,
            Eco = Eco?.Clone()!,
            Balanced = Balanced?.Clone()!,
            Performance = Performance?.Clone()!,
            Turbo = Turbo?.Clone()!,
            BatteryMax = BatteryMax?.Clone()!
        };
    }

    public sealed class ModeTuningConfig
    {
        public PreySense.Mode.WindowsPowerMode? WindowsPowerMode { get; set; }

        /// <summary>Preserves unrecognized settings when a newer file is edited by this build.</summary>
        [JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? AdditionalSettings { get; set; }

        public ModeTuningConfig Clone()
        {
            var copy = (ModeTuningConfig)MemberwiseClone();
            copy.AdditionalSettings = AdditionalSettings is not null
                ? new Dictionary<string, System.Text.Json.JsonElement>(AdditionalSettings)
                : null;
            copy.ProcessClosedApps = ProcessClosedApps?.ToList();
            copy.ProcessClosedServices = ProcessClosedServices?.ToList();
            return copy;
        }

        [JsonIgnore]
        public bool HasCpuLimitValues => CpuPl1Watts.HasValue && CpuPl2Watts.HasValue && TauSeconds.HasValue;

        /// <summary>True when at least one apply flag or custom GPU target is active.</summary>
        [JsonIgnore]
        public bool HasValues =>
            (ApplyCpuLimits || ApplyGpuLimits || GpuPowerCapWatts.HasValue)
            && (!ApplyCpuLimits || HasCpuLimitValues);

        [JsonIgnore]
        public bool HasProcessorPolicyValues =>
            CpuPCoreMaxFrequencyMhz.HasValue || CpuECoreMaxFrequencyMhz.HasValue;

        /// <summary>Windows PERFBOOSTMODE 0–6 from <see cref="CpuBoostMode"/>, or legacy on/off <see cref="CpuBoost"/>.</summary>
        [JsonIgnore]
        public int? EffectiveCpuBoostMode =>
            CpuBoostMode is >= 0 and <= 6 ? CpuBoostMode
            : CpuBoost == true ? 1
            : CpuBoost == false ? 0
            : null;

        /// <summary>CPU Long-term power limit (PL1) in Watts.</summary>
        [JsonPropertyOrder(1)]
        public int? CpuPl1Watts { get; set; }

        /// <summary>CPU Short-term burst power limit (PL2) in Watts.</summary>
        [JsonPropertyOrder(2)]
        public int? CpuPl2Watts { get; set; }

        /// <summary>CPU Tau burst duration in seconds (0-449).</summary>
        [JsonPropertyName("CpuTurboTimeLimitSeconds")]
        [JsonPropertyOrder(3)]
        public int? TauSeconds { get; set; }

        /// <summary>Legacy on/off boost flag. Prefer <see cref="CpuBoostMode"/>.</summary>
        [JsonPropertyOrder(5)]
        public bool? CpuBoost { get; set; }

        /// <summary>Per-mode Windows PERFBOOSTMODE (0 Disabled … 6 Efficient Aggressive At Guaranteed).</summary>
        [JsonPropertyOrder(4)]
        public int? CpuBoostMode { get; set; }

        /// <summary>Nominal GPU power reference from a verified baseline and offsets; not an enforced limit.</summary>
        [JsonPropertyName("GpuNominalPowerWatts")]
        [JsonPropertyOrder(10)]
        public int? GpuWatts { get; set; }

        /// <summary>Apply CPU limits flag for this profile.</summary>
        [JsonPropertyOrder(0)]
        public bool ApplyCpuLimits { get; set; } = false;

        /// <summary>Apply the selected Windows CPU boost policy independently of power limits.</summary>
        public bool ApplyCpuBoost { get; set; }

        public bool ApplyCpuProcessorPolicy { get; set; }

        /// <summary>Maximum P-core frequency in MHz. Zero is unlimited; null leaves the setting unchanged.</summary>
        public int? CpuPCoreMaxFrequencyMhz { get; set; }

        /// <summary>Maximum E-core frequency in MHz. Zero is unlimited; null leaves the setting unchanged.</summary>
        public int? CpuECoreMaxFrequencyMhz { get; set; }

        /// <summary>
        /// True keeps things from waking the RTX in this mode while the screen is on the integrated GPU: NVIDIA's
        /// polling services are stopped, its HDMI audio is turned off, and apps found on the RTX are set to "Power saving".
        /// </summary>
        public bool? RtxGuard { get; set; }

        /// <summary>
        /// Processor energy performance preference (Windows PERFEPP / PERFEPP1, 0-100%), the same knob as ThrottleStop's
        /// Speed Shift EPP (100% = EPP 255, most efficient). Null leaves Windows' own.
        /// </summary>
        public int? CpuEnergyPerformancePreferencePercent { get; set; }

        /// <summary>Minimum processor state (PROCTHROTTLEMIN / PROCTHROTTLEMIN1, 0-100%); null leaves Windows' own.</summary>
        public int? CpuMinProcessorStatePercent { get; set; }

        /// <summary>Apply this mode's Windows core parking settings (the values below; null leaves Windows' own).</summary>
        public bool ApplyCoreParking { get; set; }

        /// <summary>Core parking minimum cores (CPMINCORES), in percent of each core class; 100 keeps every core unparked.</summary>
        public int? CpuMinUnparkedCoresPercent { get; set; }

        /// <summary>Core parking maximum cores (CPMAXCORES), in percent of each core class; the rest always stay parked.</summary>
        public int? CpuMaxUnparkedCoresPercent { get; set; }

        /// <summary>True parks cores eagerly: unpark one at a time after sustained load, park all that can be parked quickly.</summary>
        public bool? CpuParkEagerly { get; set; }

        /// <summary>
        /// Which core type Windows runs threads on (hybrid chips): 4 prefer E-cores, 3 E-cores only, 2 prefer P-cores,
        /// 1 P-cores only. Null leaves Windows' own.
        /// </summary>
        public int? CpuCoreScheduling { get; set; }

        /// <summary>
        /// True uses Windows' energy-first heterogeneous parking policy (HETEROPOLICY = 4, ParkControl's "Hetero
        /// Parking"); false/null leaves Windows' own.
        /// </summary>
        public bool? CpuHeteroParking { get; set; }

        [JsonIgnore]
        public bool HasCoreParkingValues =>
            CpuMinUnparkedCoresPercent.HasValue || CpuMaxUnparkedCoresPercent.HasValue || CpuParkEagerly == true
            || CpuCoreScheduling.HasValue || CpuHeteroParking == true;

        /// <summary>Apply Process Lasso-style rules to background apps while this mode is active.</summary>
        public bool ApplyProcessTuning { get; set; }

        /// <summary>Put background apps into Windows Efficiency Mode (EcoQoS: efficient cores, lower clocks).</summary>
        public bool ProcessEfficiencyMode { get; set; }

        /// <summary>Lower background apps to Below Normal priority (what Process Lasso's ProBalance does to CPU hogs).</summary>
        public bool ProcessLowerPriority { get; set; }

        /// <summary>Prefer the E-cores for background apps (CPU affinity, hybrid chips only).</summary>
        public bool ProcessPreferECores { get; set; }

        /// <summary>Process Lasso-style keep-closed rule: close Phone Link's background apps and keep them closed while this mode is active.</summary>
        public bool ProcessClosePhoneLink { get; set; }

        /// <summary>Process Lasso-style keep-closed rule: close Acer's AICO/Parallax wallpaper stack and keep its services stopped while this mode is active.</summary>
        public bool ProcessCloseAcerAico { get; set; }

        /// <summary>Stop Acer's OEM background services (Care Center, Quick Access, Device Info, System Monitor, Lighting, AICO, etc.) while this mode is active, and start them again when it ends.</summary>
        public bool ProcessStopAcerServices { get; set; }

        /// <summary>Extra process image names (for example "Steam") kept closed while this mode is active (needs ApplyProcessTuning).</summary>
        public List<string>? ProcessClosedApps { get; set; }

        /// <summary>Extra Windows service names kept stopped while this mode is active (needs ApplyProcessTuning).</summary>
        public List<string>? ProcessClosedServices { get; set; }

        /// <summary>ZeroHook-style reversible Windows tweaks applied while this mode is active.</summary>
        public bool ApplyWindowsExtras { get; set; }

        /// <summary>Turn off Microsoft Edge background mode and startup boost while this mode is active.</summary>
        public bool WindowsExtraEdgeBackgroundOff { get; set; }

        /// <summary>Turn off Xbox Game Bar background capture (Game DVR) while this mode is active.</summary>
        public bool WindowsExtraGameDvrOff { get; set; }

        /// <summary>Turn off Windows 11 Dynamic Lighting while this mode is active.</summary>
        public bool WindowsExtraDynamicLightingOff { get; set; }

        /// <summary>Lower Windows' MMCSS background CPU reserve from 20% to 10% while this mode is active.</summary>
        public bool WindowsExtraMmcReserveLow { get; set; }

        /// <summary>Battery Max only: keep the keyboard light off.</summary>
        public bool WindowsExtraKeyboardLightOff { get; set; }

        /// <summary>Battery Max only: hibernate after an hour of sleep on battery. Off unless chosen.</summary>
        public bool WindowsExtraHibernate { get; set; }

        /// <summary>Apply the independent ERM4 GPU offsets for this mode.</summary>
        public bool ApplyGpuLimits { get; set; }

        /// <summary>Apply the selected Windows Power Mode for this profile.</summary>
        public bool ApplyWindowsPowerMode { get; set; } = true;

        public int? GpuPowerCapWatts { get; set => field = value is >= 1 and < 5 ? 5 : value; }
    }

    public sealed class ProcessorPolicySnapshotState
    {
        public List<ProcessorPolicySnapshotEntryState> Entries { get; set; } = new();
        public bool RefreshPending { get; set; }

        public ProcessorPolicySnapshotState Clone() => new()
        {
            Entries = Entries?
                .Where(e => e is not null)
                .Select(e => e with
                {
                    Ac = e.Ac is null ? null : e.Ac with { },
                    Dc = e.Dc is null ? null : e.Dc with { }
                })
                .ToList() ?? new(),
            RefreshPending = RefreshPending
        };

        public static bool AreEqual(ProcessorPolicySnapshotState? left, ProcessorPolicySnapshotState? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null)
                return false;
            if (left.RefreshPending != right.RefreshPending)
                return false;

            var leftEntries = left.Entries ?? [];
            var rightEntries = right.Entries ?? [];
            return leftEntries.SequenceEqual(rightEntries);
        }
    }

    public sealed record ProcessorPolicySnapshotEntryState
    {
        public Guid Scheme { get; set; }
        public Guid Setting { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ProcessorPolicyOwnedValueState? Ac { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ProcessorPolicyOwnedValueState? Dc { get; set; }
    }

    public sealed record ProcessorPolicyOwnedValueState
    {
        public uint Original { get; set; }
        public uint Applied { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public uint? PriorApplied { get; set; }
    }

    public sealed class IntelEpoOverrideState
    {
        public string SourceDriverStorePath { get; set; } = string.Empty;
        public string SourceOemSha256 { get; set; } = string.Empty;
        public string GeneratedOverrideSha256 { get; set; } = string.Empty;
        public bool HadPreExistingExternalOverride { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PreExistingExternalOverrideBase64 { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool PendingApply { get; set; }

        public IntelEpoOverrideState Clone() => new()
        {
            SourceDriverStorePath = SourceDriverStorePath,
            SourceOemSha256 = SourceOemSha256,
            GeneratedOverrideSha256 = GeneratedOverrideSha256,
            HadPreExistingExternalOverride = HadPreExistingExternalOverride,
            PreExistingExternalOverrideBase64 = PreExistingExternalOverrideBase64,
            PendingApply = PendingApply
        };

        public static bool AreEqual(IntelEpoOverrideState? left, IntelEpoOverrideState? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left is null || right is null)
                return false;

            return string.Equals(left.SourceDriverStorePath, right.SourceDriverStorePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.SourceOemSha256, right.SourceOemSha256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.GeneratedOverrideSha256, right.GeneratedOverrideSha256, StringComparison.OrdinalIgnoreCase)
                && left.HadPreExistingExternalOverride == right.HadPreExistingExternalOverride
                && string.Equals(left.PreExistingExternalOverrideBase64, right.PreExistingExternalOverrideBase64, StringComparison.Ordinal)
                && left.PendingApply == right.PendingApply;
        }
    }
    /// <summary>The plan's PCIe link power saving values (0 Off, 1 Moderate, 2 Maximum) plugged in and on battery.</summary>
    public sealed record PcieSavingConfig(int Ac, int Dc);

    /// <summary>A power plan setting PreySense changed: the plan, its own values, and the ones PreySense wrote.</summary>
    public sealed record PlanSettingBackup(Guid Scheme, uint Ac, uint Dc, uint AppliedAc, uint AppliedDc);

    /// <summary>NVIDIA's global preferred GPU (SHIM_MCCOMPAT and SHIM_RENDERING_MODE) as saved before PreySense changed it.</summary>
    public sealed record NvidiaPreferredGpuConfig
    {
        public uint McCompat { get; init; }
        public bool McCompatWasDefault { get; init; }
        public uint RenderingMode { get; init; }
        public bool RenderingModeWasDefault { get; init; }
    }
}
