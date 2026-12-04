using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PreySense.Mode
{
    /// <summary>A Windows power-plan setting: its subgroup and setting GUIDs.</summary>
    public readonly record struct PowerPlanSetting(Guid Subgroup, Guid Setting, string Name);

    /// <summary>
    /// Fork: writes Windows power-plan settings (AC and DC, on the active plan and its active overlay)
    /// and holds them: if something else rewrites a held setting, it is put back. Watching uses a registry change
    /// notification, so nothing runs while the values are left alone.
    /// </summary>
    public static class PowerPlanGuard
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<PowerPlanSetting, uint> Held = new();
        private const int MaxCorrectionsPerWindow = 20;
        private static readonly TimeSpan CorrectionWindow = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan CorrectionDelay = TimeSpan.FromMilliseconds(750);

        private static RegistryKey? _watchedKey;
        private static AutoResetEvent? _changed;
        private static RegisteredWaitHandle? _wait;
        private static Timer? _correctionTimer;
        private static readonly Queue<DateTime> Corrections = new();

        /// <summary>Writes <paramref name="value"/> for AC and DC and holds it until <see cref="Release"/>.</summary>
        public static bool Hold(PowerPlanSetting setting, uint value, bool required = true)
        {
            lock (Gate)
            {
                LoadOriginalsLocked();
                bool ok = WriteLocked(setting, value, value, required);
                Held[setting] = value;
                StartWatchLocked();
                return ok;
            }
        }

        /// <summary>Stops holding <paramref name="setting"/> and writes the given AC/DC values (when supplied).</summary>
        public static bool Release(PowerPlanSetting setting, uint? acValue = null, uint? dcValue = null, bool required = true)
        {
            lock (Gate)
            {
                LoadOriginalsLocked();
                Held.Remove(setting);
                if (Held.Count == 0) StopWatchLocked();
                // Fork: with no values to write, each plan and power mode still gets its own value back (before,
                // the values from before were forgotten and the held value stayed in Windows' power modes for good:
                // Battery Max's 50% CPU cap, 4 GHz cap and E-cores-only scheduling stayed in "Best performance",
                // halving the CPU in Performance and Turbo).
                return WriteLocked(setting, acValue, dcValue, required, releasing: true);
            }
        }

        /// <summary>The value currently held for <paramref name="setting"/>, if any.</summary>
        public static uint? HeldValue(PowerPlanSetting setting)
        {
            lock (Gate) return Held.TryGetValue(setting, out uint v) ? v : null;
        }

        /// <summary>Reads the setting's AC or DC value on the active plan.</summary>
        public static uint? Read(PowerPlanSetting setting, bool dc)
        {
            if (!TryGetActiveScheme(out Guid scheme)) return null;
            Guid sub = setting.Subgroup, id = setting.Setting;
            uint value;
            uint rc = dc
                ? PowerReadDCValueIndex(IntPtr.Zero, in scheme, in sub, in id, out value)
                : PowerReadACValueIndex(IntPtr.Zero, in scheme, in sub, in id, out value);
            return rc == 0 ? value : null;
        }

        /// <summary>
        /// Windows' power mode overlays (Best power efficiency, Better performance, Best performance). Each can
        /// override plan settings, and the one Windows actually applies can differ from the one selected (on this
        /// laptop the Best performance overlay set core parking to 10% on battery while another overlay was
        /// selected), so held values go to all of them and to whichever overlays Windows reports.
        /// </summary>
        private static readonly Guid[] KnownOverlays =
        {
            new("961cc777-2547-4f9d-8174-7d86181b8a7a"), // OVERLAY_SCHEME_MIN
            new("3af9b8d9-7c97-431d-ad78-34a8bfea439f"), // OVERLAY_SCHEME_HIGH
            new("ded574b5-45a0-4f42-8737-46345c09c238"), // OVERLAY_SCHEME_MAX
        };

        /// <summary>Each overlay's own values from before PreySense held a setting there, to put back on release.</summary>
        private static readonly Dictionary<(Guid Overlay, PowerPlanSetting Setting), (uint? Ac, uint? Dc)> OverlayOriginals = new();

        /// <summary>
        /// Fork: each power plan's own values from before PreySense held a setting there. A held setting follows the
        /// active plan (a mode's own plan, Dynamic Boost's idle plan), so it can end up in several plans; on release
        /// every one of them gets its own value back, not only the plan active at that moment. (Before, the plans
        /// switched away from kept PreySense's values: a battery mode's 30% CPU cap and PCIe link saving stayed in
        /// Balanced for good.)
        /// </summary>
        private static readonly Dictionary<(Guid Scheme, PowerPlanSetting Setting), (uint? Ac, uint? Dc)> PlanOriginals = new();

        private static List<Guid> OverlaysLocked(Guid scheme)
        {
            var overlays = new List<Guid>(KnownOverlays);
            if (TryGetActiveOverlay(out Guid effective)) overlays.Add(effective);
            if (TryGetActualOverlay(out Guid actual)) overlays.Add(actual);
            overlays.RemoveAll(o => o == Guid.Empty || o == scheme);
            return overlays.Distinct().ToList();
        }

        /// <summary>
        /// Fork: where the plans' and overlays' own values are kept between runs. Without it a restart, crash or power
        /// cut forgot them, and the next release could only write the caller's values to the active plan: the other
        /// plans kept PreySense's values for good.
        /// </summary>
        internal static string OriginalsPath =
            Path.Combine(PreySense.Core.Configuration.ConfigurationService.DefaultConfigDirectory, "power-plan-originals.txt");

        private static bool _originalsLoaded;

        /// <summary>
        /// Fork: marks that the leftover repair below has run. It used to run at every start, and then it also wiped the
        /// values PreySense itself had saved for the Balanced plan and Windows' power modes, so each start logged
        /// "Put back … CPU settings" and the plan lost its own values. Raise <see cref="LeftoverRepairVersion"/> to run it once more.
        /// </summary>
        internal static string LeftoverRepairMarkerPath =
            Path.Combine(PreySense.Core.Configuration.ConfigurationService.DefaultConfigDirectory, "power-plan-repaired.txt");

        internal const int LeftoverRepairVersion = 1;

        /// <summary>True when the marker file is missing or was written for an older repair.</summary>
        internal static bool ShouldRepairLeftovers(string? marker) =>
            !int.TryParse(marker?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int done) || done < LeftoverRepairVersion;

        /// <summary>One line per value: kind (plan/overlay), scheme, subgroup, setting, AC, DC, name.</summary>
        internal static string FormatOriginal(string kind, Guid scheme, PowerPlanSetting setting, uint? ac, uint? dc) =>
            string.Join("|", kind, scheme.ToString("D"), setting.Subgroup.ToString("D"), setting.Setting.ToString("D"),
                ac?.ToString(CultureInfo.InvariantCulture) ?? "", dc?.ToString(CultureInfo.InvariantCulture) ?? "",
                setting.Name.Replace("|", "/"));

        internal static bool TryParseOriginal(string line, out string kind, out Guid scheme, out PowerPlanSetting setting,
            out uint? ac, out uint? dc)
        {
            kind = ""; scheme = Guid.Empty; setting = default; ac = dc = null;
            var parts = line.Split('|');
            if (parts.Length < 7 || (parts[0] != "plan" && parts[0] != "overlay")) return false;
            if (!Guid.TryParse(parts[1], out scheme) || !Guid.TryParse(parts[2], out Guid sub) || !Guid.TryParse(parts[3], out Guid id))
                return false;
            uint value;
            if (parts[4].Length > 0) { if (!uint.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out value)) return false; ac = value; }
            if (parts[5].Length > 0) { if (!uint.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out value)) return false; dc = value; }
            kind = parts[0];
            setting = new PowerPlanSetting(sub, id, parts[6]);
            return true;
        }

        /// <summary>
        /// Fork: once per run, the own values saved by an earlier run come back into memory (not written: the held
        /// values stay until released, and then each plan gets its own value back).
        /// </summary>
        private static void LoadOriginalsLocked()
        {
            if (_originalsLoaded) return;
            _originalsLoaded = true;
            try
            {
                if (!File.Exists(OriginalsPath)) return;
                int loaded = 0;
                foreach (string line in File.ReadAllLines(OriginalsPath))
                {
                    if (!TryParseOriginal(line, out string kind, out Guid scheme, out var setting, out uint? ac, out uint? dc)) continue;
                    var key = (scheme, setting);
                    if (kind == "plan" ? PlanOriginals.TryAdd(key, (ac, dc)) : OverlayOriginals.TryAdd(key, (ac, dc))) loaded++;
                }
                if (loaded > 0) AppLogger.Log($"[Power plan] {loaded} power plan values from before PreySense's settings were read back.");
            }
            catch (Exception ex) { AppLogger.Error("[Power plan] Could not read the saved power plan values: " + ex.Message); }
            string? marker = null;
            try { if (File.Exists(LeftoverRepairMarkerPath)) marker = File.ReadAllText(LeftoverRepairMarkerPath); }
            catch (Exception ex) { AppLogger.Error("[Power plan] Could not read the repair marker: " + ex.Message); }
            if (!ShouldRepairLeftovers(marker)) return;
            if (RepairLeftoversLocked())
            {
                try { File.WriteAllText(LeftoverRepairMarkerPath, LeftoverRepairVersion.ToString(CultureInfo.InvariantCulture)); }
                catch (Exception ex) { AppLogger.Error("[Power plan] Could not save the repair marker: " + ex.Message); }
            }
        }

        internal static readonly Guid WindowsBalancedPlan = new("381b4222-f694-41f0-9685-ff5bb260df2e");

        /// <summary>
        /// Fork: the CPU settings PreySense's modes hold (CPU caps, energy preference, scheduling, core parking). Processor
        /// boost mode and PCIe link power saving aren't here: each mode sets them itself.
        /// </summary>
        internal static PowerPlanSetting[] ManagedCpuSettings => new[]
        {
            CpuMaxProcessorState.PerformanceCores, CpuMaxProcessorState.EfficientCores,
            ProcessorPolicySettings.EppEfficientCores, ProcessorPolicySettings.EppPerformanceCores,
            ProcessorPolicySettings.LongThreadScheduling, ProcessorPolicySettings.ShortThreadScheduling,
            ProcessorPolicySettings.UnparkedCoresEfficient, ProcessorPolicySettings.UnparkedCoresPerformance,
            ProcessorPolicySettings.MinStateEfficientCores, ProcessorPolicySettings.MinStatePerformanceCores,
            ProcessorPolicySettings.MaxUnparkedCoresEfficient, ProcessorPolicySettings.MaxUnparkedCoresPerformance,
            ProcessorPolicySettings.ParkingIncreasePolicy, ProcessorPolicySettings.ParkingDecreasePolicy,
            ProcessorPolicySettings.ParkingIncreaseTime, ProcessorPolicySettings.ParkingDecreaseTime,
        }.Concat(CpuFrequencyCap.Settings).ToArray();

        /// <summary>
        /// Fork: once per run, before any mode holds a setting, puts back what earlier versions left behind: Windows'
        /// Balanced plan gets Windows' defaults for the CPU settings PreySense manages, and Windows' power modes (Best
        /// power efficiency, Better performance, Best performance) lose the values PreySense wrote to them, so no mode inherits a
        /// battery mode's caps (Windows defines none of these settings in its power modes, so PreySense's values are taken
        /// out and the power modes follow the plan again). Values saved from before for those settings are dropped: they
        /// were the leftovers.
        /// </summary>
        private static bool RepairLeftoversLocked()
        {
            try
            {
                int fixedCount = 0;
                var settings = ManagedCpuSettings;
                foreach (var setting in settings)
                {
                    PlanOriginals.Remove((WindowsBalancedPlan, setting));
                    Guid sub = setting.Subgroup, id = setting.Setting;
                    if (PowerReadACDefaultIndex(IntPtr.Zero, in WindowsBalancedPlan, in sub, in id, out uint defAc) != 0
                        || PowerReadDCDefaultIndex(IntPtr.Zero, in WindowsBalancedPlan, in sub, in id, out uint defDc) != 0)
                        continue;
                    uint? curAc = ReadScheme(WindowsBalancedPlan, setting, dc: false);
                    uint? curDc = ReadScheme(WindowsBalancedPlan, setting, dc: true);
                    if ((curAc is not null && curAc != defAc) || (curDc is not null && curDc != defDc))
                    {
                        WriteScheme(WindowsBalancedPlan, setting, defAc, defDc);
                        fixedCount++;
                    }
                }
                var overlays = TryGetActiveScheme(out Guid scheme) ? OverlaysLocked(scheme) : new List<Guid>(KnownOverlays);
                foreach (var setting in settings)
                {
                    foreach (Guid overlay in overlays)
                    {
                        OverlayOriginals.Remove((overlay, setting));
                        if (OverlayHasOwnValue(overlay, setting) && DeleteOverlayValue(overlay, setting)) fixedCount++;
                    }
                }
                SaveOriginalsLocked();
                if (fixedCount > 0)
                {
                    AppLogger.Error($"[Power plan] Put back {fixedCount} CPU settings left behind in Windows' power plan and power modes.");
                    ScheduleActivateLocked();
                }
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Power plan] Could not check for leftover CPU settings: " + ex.Message);
                return false;
            }
        }

        private static void SaveOriginalsLocked()
        {
            try
            {
                if (PlanOriginals.Count == 0 && OverlayOriginals.Count == 0)
                {
                    if (File.Exists(OriginalsPath)) File.Delete(OriginalsPath);
                    return;
                }
                var lines = PlanOriginals.Select(p => FormatOriginal("plan", p.Key.Scheme, p.Key.Setting, p.Value.Ac, p.Value.Dc))
                    .Concat(OverlayOriginals.Select(o => FormatOriginal("overlay", o.Key.Overlay, o.Key.Setting, o.Value.Ac, o.Value.Dc)));
                string temp = OriginalsPath + ".tmp";
                File.WriteAllLines(temp, lines);
                File.Move(temp, OriginalsPath, overwrite: true);
            }
            catch (Exception ex) { AppLogger.Error("[Power plan] Could not save the power plan values: " + ex.Message); }
        }

        private static bool WriteLocked(PowerPlanSetting setting, uint? ac, uint? dc, bool required, bool releasing = false)
        {
            int saved = PlanOriginals.Count + OverlayOriginals.Count;
            try { return WriteSchemesLocked(setting, ac, dc, required, releasing); }
            finally
            {
                if (PlanOriginals.Count + OverlayOriginals.Count != saved) SaveOriginalsLocked();
            }
        }

        private static bool WriteSchemesLocked(PowerPlanSetting setting, uint? ac, uint? dc, bool required, bool releasing)
        {
            if (!TryGetActiveScheme(out Guid scheme)) return false;
            bool ok;
            if (releasing)
            {
                // The active plan: its own value if PreySense saw it, else the caller's saved values.
                ok = (PlanOriginals.Remove((scheme, setting), out var own) && (own.Ac is not null || own.Dc is not null)
                    ? WriteScheme(scheme, setting, own.Ac ?? ac, own.Dc ?? dc)
                    : WriteScheme(scheme, setting, ac, dc)) || !required;
                // Plans the setting followed and that are no longer active: their own values back.
                foreach (var key in PlanOriginals.Keys.Where(k => k.Setting == setting).ToList())
                {
                    PlanOriginals.Remove(key, out var original);
                    if (original.Ac is not null || original.Dc is not null)
                        WriteScheme(key.Scheme, setting, original.Ac, original.Dc);
                }
            }
            else
            {
                if (!PlanOriginals.ContainsKey((scheme, setting)))
                    PlanOriginals[(scheme, setting)] = (ReadScheme(scheme, setting, dc: false), ReadScheme(scheme, setting, dc: true));
                ok = WriteScheme(scheme, setting, ac, dc) || !required;
            }
            foreach (Guid overlay in OverlaysLocked(scheme))
            {
                var key = (overlay, setting);
                if (releasing)
                {
                    // The overlay's own value if it had one; otherwise PreySense's value is taken out, so the power
                    // mode follows the plan again. (Before, a power mode with no value of its own kept PreySense's.)
                    if (OverlayOriginals.Remove(key, out var original) && (original.Ac is not null || original.Dc is not null))
                        WriteScheme(overlay, setting, original.Ac ?? ac, original.Dc ?? dc);
                    else
                        DeleteOverlayValue(overlay, setting);
                }
                else
                {
                    // Fork: from the registry, not a read: a power mode with no value of its own reads as the plan's.
                    if (!OverlayOriginals.ContainsKey(key))
                        OverlayOriginals[key] = OverlayHasOwnValue(overlay, setting)
                            ? (ReadScheme(overlay, setting, dc: false), ReadScheme(overlay, setting, dc: true))
                            : (null, null);
                    WriteScheme(overlay, setting, ac, dc);
                }
            }
            ScheduleActivateLocked();
            return ok;
        }

        private static string OverlayKeyPath(Guid overlay, PowerPlanSetting setting) =>
            $@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\{overlay:D}\{setting.Subgroup:D}\{setting.Setting:D}";

        /// <summary>Fork: true when Windows' power mode has its own value for the setting (written by PreySense or by hand).</summary>
        private static bool OverlayHasOwnValue(Guid overlay, PowerPlanSetting setting)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(OverlayKeyPath(overlay, setting), writable: false);
                return key is not null && (key.GetValue("ACSettingIndex") is not null || key.GetValue("DCSettingIndex") is not null);
            }
            catch { return false; }
        }

        /// <summary>
        /// Fork: takes a power mode's own value out, so it follows the plan's value again. Windows doesn't let programs
        /// delete a single value from a power mode (its registry keys belong to the power service), so the power mode is
        /// reset to Windows' defaults and the values PreySense still holds are written to it again.
        /// </summary>
        private static bool DeleteOverlayValue(Guid overlay, PowerPlanSetting setting)
        {
            if (!OverlayHasOwnValue(overlay, setting)) return true;
            try
            {
                uint rc = PowerRestoreIndividualDefaultPowerScheme(in overlay);
                if (rc != 0)
                {
                    AppLogger.Error($"[Power plan] Could not reset power mode {overlay:D} to take {setting.Name} out (error {rc}).");
                    return false;
                }
                foreach (var (held, value) in Held)
                    if (held != setting) WriteScheme(overlay, held, value, value);
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"[Power plan] Could not take {setting.Name} out of power mode {overlay:D}: {ex.Message}");
                return false;
            }
        }

        private static uint? ReadScheme(Guid scheme, PowerPlanSetting setting, bool dc)
        {
            Guid sub = setting.Subgroup, id = setting.Setting;
            uint value;
            uint rc = dc
                ? PowerReadDCValueIndex(IntPtr.Zero, in scheme, in sub, in id, out value)
                : PowerReadACValueIndex(IntPtr.Zero, in scheme, in sub, in id, out value);
            return rc == 0 ? value : null;
        }

        private static Timer? _activateTimer;
        private static readonly TimeSpan ActivateDelay = TimeSpan.FromMilliseconds(300);

        /// <summary>
        /// Written values take effect when the plan is re-activated. A mode switch writes up to a dozen settings;
        /// re-activating after each one makes Windows re-apply the plan and notify every app a dozen times, which
        /// can stutter the system. One re-activation shortly after the last write is enough.
        /// </summary>
        private static void ScheduleActivateLocked()
        {
            _activateTimer ??= new Timer(_ => ActivateNow(), null, Timeout.Infinite, Timeout.Infinite);
            _activateTimer.Change(ActivateDelay, Timeout.InfiniteTimeSpan);
        }

        private static void ActivateNow()
        {
            try
            {
                if (TryGetActiveScheme(out Guid scheme)) PowerSetActiveScheme(IntPtr.Zero, in scheme);
            }
            catch (Exception ex) { AppLogger.Log("[Power plan] " + ex.Message); }
        }

        private static bool WriteScheme(Guid scheme, PowerPlanSetting setting, uint? ac, uint? dc)
        {
            Guid sub = setting.Subgroup, id = setting.Setting;
            bool ok = true;
            if (ac is uint a) ok &= PowerWriteACValueIndex(IntPtr.Zero, in scheme, in sub, in id, a) == 0;
            if (dc is uint d) ok &= PowerWriteDCValueIndex(IntPtr.Zero, in scheme, in sub, in id, d) == 0;
            return ok;
        }

        private static bool AllHeldLocked()
        {
            if (!TryGetActiveScheme(out Guid scheme)) return true;
            var schemes = OverlaysLocked(scheme);
            schemes.Insert(0, scheme);
            foreach (var (setting, value) in Held)
            {
                foreach (Guid s in schemes)
                {
                    // A setting this Windows build (or overlay) doesn't have reads as null: nothing to correct.
                    if (ReadScheme(s, setting, dc: false) is uint ac && ac != value) return false;
                    if (ReadScheme(s, setting, dc: true) is uint dc && dc != value) return false;
                }
            }
            return true;
        }

        private static void StartWatchLocked()
        {
            if (_wait is not null) return;
            try
            {
                _watchedKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", writable: false);
                if (_watchedKey is null) return;
                _changed = new AutoResetEvent(false);
                if (!Arm()) { StopWatchLocked(); return; }
                _correctionTimer = new Timer(_ => Correct(), null, Timeout.Infinite, Timeout.Infinite);
                _wait = ThreadPool.RegisterWaitForSingleObject(_changed, (_, _) => OnRegistryChanged(), null, Timeout.Infinite, executeOnlyOnce: false);
            }
            catch (Exception ex)
            {
                AppLogger.Log("[Power plan] Could not watch the power plan: " + ex.Message);
                StopWatchLocked();
            }
        }

        private static bool Arm()
        {
            if (_watchedKey is null || _changed is null) return false;
            // One-shot notification; re-armed after every change. Thread-agnostic so the pool thread may exit.
            return RegNotifyChangeKeyValue(_watchedKey.Handle, true,
                RegNotifyChangeLastSet | RegNotifyThreadAgnostic, _changed.SafeWaitHandle, true) == 0;
        }

        private static void OnRegistryChanged()
        {
            lock (Gate)
            {
                if (Held.Count == 0 || !Arm()) return;
                // Several values change at once during a plan or mode switch; act once they settle.
                _correctionTimer?.Change(CorrectionDelay, Timeout.InfiniteTimeSpan);
            }
        }

        private static void Correct()
        {
            lock (Gate)
            {
                if (Held.Count == 0 || AllHeldLocked()) return;
                DateTime now = DateTime.UtcNow;
                while (Corrections.Count > 0 && now - Corrections.Peek() > CorrectionWindow) Corrections.Dequeue();
                if (Corrections.Count >= MaxCorrectionsPerWindow)
                {
                    AppLogger.Log("[Power plan] Windows keeps resetting PreySense's power-plan settings; stopped re-applying them until the next mode change.");
                    Held.Clear();
                    StopWatchLocked();
                    return;
                }
                Corrections.Enqueue(now);
                foreach (var (setting, value) in Held)
                {
                    AppLogger.Log($"[Power plan] {setting.Name} was changed; restoring {value}.");
                    WriteLocked(setting, value, value, required: false);
                }
            }
        }

        private static void StopWatchLocked()
        {
            try { _wait?.Unregister(null); } catch { }
            _wait = null;
            try { _correctionTimer?.Dispose(); } catch { }
            _correctionTimer = null;
            try { _changed?.Dispose(); } catch { }
            _changed = null;
            try { _watchedKey?.Dispose(); } catch { }
            _watchedKey = null;
            Corrections.Clear();
        }

        private static bool TryGetActiveScheme(out Guid scheme)
        {
            scheme = Guid.Empty;
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero) return false;
            try { scheme = Marshal.PtrToStructure<Guid>(ptr); return true; }
            finally { LocalFree(ptr); }
        }

        private static bool TryGetActiveOverlay(out Guid overlay)
        {
            overlay = Guid.Empty;
            try { return PowerGetEffectiveOverlayScheme(out overlay) == 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        /// <summary>The overlay Windows actually applies, which can differ from the selected (effective) one.</summary>
        private static bool TryGetActualOverlay(out Guid overlay)
        {
            overlay = Guid.Empty;
            try { return PowerGetActualOverlayScheme(out overlay) == 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

        private const int RegNotifyChangeLastSet = 0x00000004;
        private const int RegNotifyThreadAgnostic = 0x10000000;

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool watchSubtree, int notifyFilter,
            SafeWaitHandle hEvent, bool asynchronous);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, in Guid schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid,
            in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, out uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid,
            in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, out uint dcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerRestoreIndividualDefaultPowerScheme(in Guid schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACDefaultIndex(IntPtr rootPowerKey, in Guid schemePersonalityGuid,
            in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, out uint acDefaultIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCDefaultIndex(IntPtr rootPowerKey, in Guid schemePersonalityGuid,
            in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, out uint dcDefaultIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid,
            in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid,
            in Guid subGroupOfPowerSettingsGuid, in Guid powerSettingGuid, uint dcValueIndex);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
