using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace PreySense.Core.Configuration
{
    public sealed class TuningConfig : IJsonOnDeserialized
    {
        /// <summary>Preserves unrecognized settings when a newer file is edited by this build.</summary>
        [JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? AdditionalSettings { get; set; }

        void IJsonOnDeserialized.OnDeserialized()
        {
            if (AdditionalSettings is null) return;
            foreach (string key in AdditionalSettings.Keys.ToArray())
            {
                if (key.Equals("ApplyProchotOffset", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("ProchotOffsetCelsius", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("FactoryProchotOffsetCelsius", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("FactoryProchotOffsetLocked", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("FactoryTjMaxCelsius", StringComparison.OrdinalIgnoreCase))
                    AdditionalSettings.Remove(key);
            }
        }

        /// <summary>Master toggle: Enable CPU Power Limit Control across all performance modes.</summary>
        [JsonPropertyOrder(2)]
        public bool EnableCpuPowerLimitControl { get; set; } = true;

        /// <summary>Master toggle: Enable GPU Power Limit Control across all performance modes.</summary>
        [JsonPropertyOrder(3)]
        public bool EnableGpuPowerLimitControl { get; set; } = true;

        /// <summary>Apply each selected mode's CPU boost policy on every mode change.</summary>
        public bool EnableCpuBoostTuningControl { get; set; } = true;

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

        /// <summary>
        /// Fork: the CPU frequency cap (MHz) PreySense last wrote to the power plan, so a mode
        /// without a cap can remove only a cap that PreySense set. Null when PreySense has no cap in place.
        /// </summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedCpuFrequencyCapMhz { get; set; }

        /// <summary>
        /// Fork: the RTX clock limit (MHz) PreySense last asked for, so a mode without a limit
        /// removes only a limit PreySense set. Null when PreySense has no limit in place.
        /// </summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedGpuClockLockMhz { get; set; }

        /// <summary>Fork: the PCIe link power level PreySense last wrote; null when none is in place.</summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedPcieLinkPowerSaving { get; set; }

        /// <summary>Fork: Windows' PCIe link power values (AC/DC) from before PreySense changed them.</summary>
        [JsonPropertyOrder(15)]
        public int? OriginalPcieLinkPowerSavingAc { get; set; }

        [JsonPropertyOrder(15)]
        public int? OriginalPcieLinkPowerSavingDc { get; set; }

        /// <summary>Fork: the P-core maximum processor state (%) PreySense last wrote; null when none is in place.</summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedCpuMaxStatePercent { get; set; }

        /// <summary>Fork: Windows' P-core maximum processor state (AC/DC) from before PreySense changed it.</summary>
        [JsonPropertyOrder(15)]
        public int? OriginalCpuMaxStatePercentAc { get; set; }

        [JsonPropertyOrder(15)]
        public int? OriginalCpuMaxStatePercentDc { get; set; }

        /// <summary>Fork: the E-core maximum processor state (%) PreySense last wrote; null when none is in place.</summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedCpuMaxStateEfficientPercent { get; set; }

        /// <summary>Fork: Windows' E-core maximum processor state (AC/DC) from before PreySense changed it.</summary>
        [JsonPropertyOrder(15)]
        public int? OriginalCpuMaxStateEfficientPercentAc { get; set; }

        [JsonPropertyOrder(15)]
        public int? OriginalCpuMaxStateEfficientPercentDc { get; set; }

        /// <summary>Fork: the NVIDIA preferred GPU PreySense last wrote; null when none is in place.</summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedPreferredGpu { get; set; }

        /// <summary>
        /// Fork: NVIDIA's two Optimus settings (SHIM_MCCOMPAT, SHIM_RENDERING_MODE) from before PreySense
        /// changed them; null means the driver default was in use. Meaningful only while LastAppliedPreferredGpu is set.
        /// </summary>
        [JsonPropertyOrder(15)]
        public long? OriginalPreferredGpuMcCompat { get; set; }

        [JsonPropertyOrder(15)]
        public long? OriginalPreferredGpuRenderingMode { get; set; }

        /// <summary>Fork: the PhysX processor PreySense last wrote (0 = CPU); null when none is in place.</summary>
        [JsonPropertyOrder(15)]
        public int? LastAppliedPhysxProcessor { get; set; }

        /// <summary>Fork: NVIDIA's PhysX values from before PreySense changed them (null = absent).</summary>
        [JsonPropertyOrder(15)]
        public int? OriginalPhysxAuto { get; set; }

        [JsonPropertyOrder(15)]
        public long? OriginalPhysxGpuId { get; set; }

        /// <summary>
        /// Fork: Windows power plan settings PreySense currently holds for a mode (energy performance
        /// preference, core scheduling), keyed by setting GUID, with Windows' values from before the change.
        /// </summary>
        [JsonPropertyOrder(15)]
        public Dictionary<string, HeldPlanSettingState> HeldPlanSettings { get; set; } = new();

        /// <summary>Fork: NVIDIA services the RTX guard stopped, to start again when it turns off.</summary>
        [JsonPropertyOrder(15)]
        public List<string> RtxGuardStoppedServices { get; set; } = new();

        /// <summary>Fork: apps the RTX guard set to "Power saving" in Windows' graphics settings.</summary>
        [JsonPropertyOrder(15)]
        public List<string> RtxGuardMovedApps { get; set; } = new();

        /// <summary>
        /// Fork: apps the user had set to "High performance" that PreySense switched to Power saving while an
        /// Intel-preferred mode is active: entry name → the user's original value, put back afterwards (also after a crash).
        /// </summary>
        [JsonPropertyOrder(15)]
        public Dictionary<string, string> RtxGuardOverriddenApps { get; set; } = new();

        /// <summary>Fork: true while PreySense hides NVIDIA's Vulkan driver (VK_LOADER_DRIVERS_DISABLE), so a crash can't leave it hidden.</summary>
        [JsonPropertyOrder(15)]
        public bool RtxGuardVulkanHidden { get; set; }

        /// <summary>Fork: the user's own VK_LOADER_DRIVERS_DISABLE before PreySense added NVIDIA's driver (null when unset).</summary>
        [JsonPropertyOrder(15)]
        public string? RtxGuardVulkanOriginal { get; set; }

        /// <summary>
        /// Fork: true while the RTX guard has the RTX's HDMI/DisplayPort audio controller turned off, so
        /// it is turned back on after a crash or forced shutdown.
        /// </summary>
        [JsonPropertyOrder(15)]
        public bool RtxGuardDisabledAudio { get; set; }

        /// <summary>Fork: the power plan that was active before a mode switched plans, to switch back to.</summary>
        [JsonPropertyOrder(15)]
        public string? OriginalPowerPlan { get; set; }

        /// <summary>Fork: the power plan PreySense last switched to.</summary>
        [JsonPropertyOrder(15)]
        public string? LastAppliedPowerPlan { get; set; }

        /// <summary>Fork: the "PreySense Highest Performance" plan PreySense made, if any.</summary>
        [JsonPropertyOrder(15)]
        public string? PreySensePowerPlan { get; set; }

        /// <summary>Driver-read factory profiles, saved only after all five modes were captured.</summary>
        [JsonPropertyOrder(14)]
        public Dictionary<string, ModeTuningConfig> FactoryDefaults { get; set; } = new();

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
            profile.CpuPl1Watts is >= 5 and <= 300
            && profile.CpuPl2Watts is >= 5 and <= 300 && profile.CpuPl2Watts >= profile.CpuPl1Watts
            && profile.TauSeconds is >= 0 and <= 449;

        [JsonIgnore]
        public bool HasFactoryStaticCpuLimits =>
            FactoryStaticCpuPl1Watts is >= 5 and <= 300
            && FactoryStaticCpuPl2Watts is >= 5 and <= 300
            && FactoryStaticCpuPl2Watts >= FactoryStaticCpuPl1Watts;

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

        /// <summary>Fork: Battery Max, the PreySense-only mode on top of the firmware's Eco mode.</summary>
        [JsonPropertyOrder(7)]
        public ModeTuningConfig BatteryMax { get; set; } = new();

        public TuningConfig Clone() => new()
        {
            AdditionalSettings = AdditionalSettings is not null ? new Dictionary<string, System.Text.Json.JsonElement>(AdditionalSettings) : null,
            EnableCpuPowerLimitControl = EnableCpuPowerLimitControl,
            EnableGpuPowerLimitControl = EnableGpuPowerLimitControl,
            EnableCpuBoostTuningControl = EnableCpuBoostTuningControl,
            GpuBasePowerWatts = GpuBasePowerWatts,
            Erm4GpuProfilesSupported = Erm4GpuProfilesSupported,
            FactoryStaticCpuPl1Watts = FactoryStaticCpuPl1Watts,
            FactoryStaticCpuPl2Watts = FactoryStaticCpuPl2Watts,
            LastAppliedCpuFrequencyCapMhz = LastAppliedCpuFrequencyCapMhz,
            LastAppliedGpuClockLockMhz = LastAppliedGpuClockLockMhz,
            LastAppliedPcieLinkPowerSaving = LastAppliedPcieLinkPowerSaving,
            OriginalPcieLinkPowerSavingAc = OriginalPcieLinkPowerSavingAc,
            OriginalPcieLinkPowerSavingDc = OriginalPcieLinkPowerSavingDc,
            LastAppliedCpuMaxStatePercent = LastAppliedCpuMaxStatePercent,
            OriginalCpuMaxStatePercentAc = OriginalCpuMaxStatePercentAc,
            OriginalCpuMaxStatePercentDc = OriginalCpuMaxStatePercentDc,
            LastAppliedCpuMaxStateEfficientPercent = LastAppliedCpuMaxStateEfficientPercent,
            OriginalCpuMaxStateEfficientPercentAc = OriginalCpuMaxStateEfficientPercentAc,
            OriginalCpuMaxStateEfficientPercentDc = OriginalCpuMaxStateEfficientPercentDc,
            LastAppliedPreferredGpu = LastAppliedPreferredGpu,
            OriginalPreferredGpuMcCompat = OriginalPreferredGpuMcCompat,
            OriginalPreferredGpuRenderingMode = OriginalPreferredGpuRenderingMode,
            LastAppliedPhysxProcessor = LastAppliedPhysxProcessor,
            OriginalPhysxAuto = OriginalPhysxAuto,
            OriginalPhysxGpuId = OriginalPhysxGpuId,
            HeldPlanSettings = HeldPlanSettings?.ToDictionary(kvp => kvp.Key, kvp => kvp.Value?.Clone()!)!,
            RtxGuardStoppedServices = RtxGuardStoppedServices?.ToList()!,
            RtxGuardMovedApps = RtxGuardMovedApps?.ToList()!,
            RtxGuardOverriddenApps = RtxGuardOverriddenApps is null ? null! : new(RtxGuardOverriddenApps, StringComparer.OrdinalIgnoreCase),
            RtxGuardVulkanHidden = RtxGuardVulkanHidden,
            RtxGuardVulkanOriginal = RtxGuardVulkanOriginal,
            RtxGuardDisabledAudio = RtxGuardDisabledAudio,
            OriginalPowerPlan = OriginalPowerPlan,
            LastAppliedPowerPlan = LastAppliedPowerPlan,
            PreySensePowerPlan = PreySensePowerPlan,
            FactoryDefaults = FactoryDefaults?.ToDictionary(kvp => kvp.Key, kvp => kvp.Value?.Clone()!)!,
            Quiet = Quiet?.Clone()!,
            Eco = Eco?.Clone()!,
            Balanced = Balanced?.Clone()!,
            Performance = Performance?.Clone()!,
            Turbo = Turbo?.Clone()!,
            BatteryMax = BatteryMax?.Clone()!
        };
    }

    public sealed class ModeTuningConfig : IJsonOnDeserialized
    {
        /// <summary>Preserves unrecognized settings when a newer file is edited by this build.</summary>
        [JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? AdditionalSettings { get; set; }

        void IJsonOnDeserialized.OnDeserialized()
        {
            if (AdditionalSettings is null) return;
            foreach (string key in AdditionalSettings.Keys.ToArray())
            {
                if (key.Equals("GpuRuntimeLimitWatts", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("GpuDeltaWatts", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("GpuDynamicBoostWatts", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("PlatformPowerOffsetWatts", StringComparison.OrdinalIgnoreCase)
                    // Fork: the per-mode PROCHOT override went with upstream's PROCHOT support.
                    || key.Equals("ProchotOffsetOverrideCelsius", StringComparison.OrdinalIgnoreCase))
                    AdditionalSettings.Remove(key);
            }
        }

        public ModeTuningConfig Clone()
        {
            var copy = (ModeTuningConfig)MemberwiseClone();
            copy.AdditionalSettings = AdditionalSettings is not null
                ? new Dictionary<string, System.Text.Json.JsonElement>(AdditionalSettings)
                : null;
            return copy;
        }

        [JsonIgnore]
        public bool HasCpuLimitValues => CpuPl1Watts.HasValue && CpuPl2Watts.HasValue && TauSeconds.HasValue;

        /// <summary>True when at least one apply flag or custom GPU target is active.</summary>
        [JsonIgnore]
        public bool HasValues =>
            (ApplyCpuLimits || ApplyGpuLimits || GpuPowerCapWatts.HasValue)
            && (!ApplyCpuLimits || HasCpuLimitValues);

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

        /// <summary>Apply the independent ERM4 GPU offsets for this mode.</summary>
        public bool ApplyGpuLimits { get; set; }

        public int? GpuPowerCapWatts { get; set => field = value is >= 1 and < 5 ? 5 : value; }

        /// <summary>
        /// Fork (experimental): Windows "maximum processor frequency" for this mode, in MHz,
        /// written for every core class on the active power plan. Null or 0 means no cap.
        /// </summary>
        [JsonPropertyOrder(15)]
        public int? CpuMaxFrequencyMhz { get; set; }

        /// <summary>
        /// Fork: maximum RTX core clock for this mode, in MHz (like <c>nvidia-smi -lgc</c>).
        /// Null means no limit.
        /// </summary>
        [JsonPropertyOrder(16)]
        public int? GpuMaxClockMhz { get; set; }

        /// <summary>
        /// Fork: Windows PCIe Link State Power Management for this mode (0 = Off, 1 = Moderate,
        /// 2 = Maximum power savings). Null leaves Windows' own setting alone.
        /// </summary>
        [JsonPropertyOrder(17)]
        public int? PcieLinkPowerSaving { get; set; }

        /// <summary>
        /// Fork: Windows "Maximum processor state" for the P-cores in this mode, in percent (99 turns
        /// Turbo Boost off). Null leaves Windows' own setting alone.
        /// </summary>
        [JsonPropertyOrder(18)]
        public int? CpuMaxStatePercent { get; set; }

        /// <summary>
        /// Fork: Windows "Maximum processor state" for the E-cores in this mode, in percent.
        /// Null leaves Windows' own setting alone.
        /// </summary>
        [JsonPropertyOrder(19)]
        public int? CpuMaxStateEfficientPercent { get; set; }

        /// <summary>
        /// Fork: NVIDIA Control Panel's global "Preferred graphics processor" for this mode
        /// (0 = Integrated, 1 = NVIDIA, 16 = Auto-select). Null leaves NVIDIA's own setting alone.
        /// </summary>
        [JsonPropertyOrder(20)]
        public int? PreferredGpu { get; set; }

        /// <summary>
        /// Fork: NVIDIA's PhysX processor for this mode (0 = CPU). Null leaves NVIDIA's own setting alone.
        /// </summary>
        [JsonPropertyOrder(21)]
        public int? PhysxProcessor { get; set; }

        /// <summary>
        /// Fork: Windows energy performance preference for this mode, 0 (performance) to 100 (efficiency),
        /// for both core types. Null leaves Windows' own setting alone.
        /// </summary>
        [JsonPropertyOrder(22)]
        public int? EppPercent { get; set; }

        /// <summary>
        /// Fork: where Windows runs threads in this mode: 4 = prefer the E-cores, 3 = E-cores only.
        /// Null leaves Windows' own setting alone.
        /// </summary>
        [JsonPropertyOrder(23)]
        public int? CoreSchedulingPolicy { get; set; }

        /// <summary>Fork: true turns the keyboard and lid lighting off while this mode is active.</summary>
        [JsonPropertyOrder(24)]
        public bool? KeyboardLightingOff { get; set; }

        /// <summary>
        /// Fork: true keeps things from waking the RTX in this mode: NVIDIA's polling services are stopped,
        /// and apps found on the RTX are set to "Power saving" in Windows' graphics settings.
        /// </summary>
        [JsonPropertyOrder(25)]
        public bool? RtxGuard { get; set; }

        /// <summary>
        /// Fork: true restarts the apps still on the RTX, without asking, each time this mode is switched to (while
        /// Intel drives the screen), so they start again on the integrated GPU. False never moves apps between the
        /// GPUs in this mode (no prompt, no restarts); null asks first.
        /// </summary>
        [JsonPropertyOrder(26)]
        public bool? AutoMoveAppsOffRtx { get; set; }

        /// <summary>
        /// Fork: true keeps every CPU core unparked in this mode (Windows' core parking minimum cores at 100% for
        /// both core classes); Windows' own values are saved and written back for modes that leave it alone.
        /// </summary>
        [JsonPropertyOrder(27)]
        public bool? KeepAllCoresUnparked { get; set; }

        /// <summary>
        /// Fork: the Windows power plan (its GUID) this mode switches to; null leaves the plan alone. Windows'
        /// own plan is saved and switched back to for modes that set none.
        /// </summary>
        [JsonPropertyOrder(28)]
        public string? PowerPlan { get; set; }

        /// <summary>
        /// Fork (ParkControl section): minimum unparked cores in percent for both core classes; null leaves Windows'
        /// value. Older configs used <see cref="KeepAllCoresUnparked"/> = true, read as 100.
        /// </summary>
        [JsonPropertyOrder(29)]
        public int? UnparkedCoresPercent { get; set; }

        /// <summary>Fork (ParkControl section): minimum processor state in percent; 100 turns frequency scaling off. Null leaves Windows' value.</summary>
        [JsonPropertyOrder(30)]
        public int? MinProcessorStatePercent { get; set; }

        /// <summary>
        /// Fork (ParkControl section, Dynamic Boost): the power plan (GUID) to switch to after <see cref="IdleMinutes"/>
        /// without keyboard, mouse or touch input; the mode's own plan comes back on the next input. Null = off.
        /// </summary>
        [JsonPropertyOrder(31)]
        public string? IdlePowerPlan { get; set; }

        /// <summary>Fork (Dynamic Boost): minutes without input before the idle plan; null = 5.</summary>
        [JsonPropertyOrder(32)]
        public int? IdleMinutes { get; set; }

        /// <summary>Fork (ParkControl section): at most this percent of each core class unparked; null leaves Windows' value.</summary>
        [JsonPropertyOrder(33)]
        public int? MaxUnparkedCoresPercent { get; set; }

        /// <summary>
        /// Fork (ParkControl section): true parks cores eagerly (unpark one at a time after sustained load, park all
        /// that can be parked quickly); null leaves Windows' parking speed.
        /// </summary>
        [JsonPropertyOrder(34)]
        public bool? ParkEagerly { get; set; }
    }

    /// <summary>Fork: a power plan value PreySense holds, and Windows' AC/DC values from before.</summary>
    public sealed class HeldPlanSettingState
    {
        public int LastApplied { get; set; }
        public int? OriginalAc { get; set; }
        public int? OriginalDc { get; set; }

        public HeldPlanSettingState Clone() => (HeldPlanSettingState)MemberwiseClone();
    }
}

