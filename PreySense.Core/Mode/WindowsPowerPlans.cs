using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PreySense.Mode
{
    /// <summary>A Windows power plan installed on this PC.</summary>
    public readonly record struct WindowsPowerPlan(Guid Id, string Name);

    /// <summary>
    /// Fork: lists Windows power plans, reads and sets the active one, and adds Windows' hidden
    /// High performance and Ultimate performance plans on request. Plans made by other apps (such as
    /// Bitsum Highest Performance from ParkControl) are listed like any other plan.
    /// </summary>
    public static class WindowsPowerPlans
    {
        public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
        public static readonly Guid HighPerformanceTemplate = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        public static readonly Guid UltimatePerformanceTemplate = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

        /// <summary>True for plans named after Bitsum (ParkControl / Process Lasso).</summary>
        public static bool IsBitsumPlan(string? name) =>
            name?.Contains("Bitsum", StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>Every installed power plan, in Windows' order.</summary>
        public static IReadOnlyList<WindowsPowerPlan> List()
        {
            var plans = new List<WindowsPowerPlan>();
            var buffer = new byte[16];
            for (uint index = 0; index < 256; index++)
            {
                uint size = (uint)buffer.Length;
                if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size) != 0) break;
                var id = new Guid(buffer);
                plans.Add(new WindowsPowerPlan(id, FriendlyName(id) ?? id.ToString("D")));
            }
            return plans;
        }

        /// <summary>The installed plan with this id, or null.</summary>
        public static WindowsPowerPlan? Find(Guid id)
        {
            foreach (var plan in List())
                if (plan.Id == id) return plan;
            return null;
        }

        public static Guid? Active()
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStructure<Guid>(ptr); }
            finally { LocalFree(ptr); }
        }

        public static bool Activate(Guid id) => PowerSetActiveScheme(IntPtr.Zero, in id) == 0;

        /// <summary>
        /// Adds a copy of one of Windows' hidden plans (High performance, Ultimate performance) and returns its id.
        /// Null when Windows has no such template (some Modern Standby PCs) or refuses.
        /// </summary>
        public static Guid? AddFromTemplate(Guid template)
        {
            IntPtr dest = IntPtr.Zero;
            if (PowerDuplicateScheme(IntPtr.Zero, in template, ref dest) != 0 || dest == IntPtr.Zero) return null;
            try { return Marshal.PtrToStructure<Guid>(dest); }
            finally { LocalFree(dest); }
        }

        /// <summary>Name of the plan PreySense makes itself (ParkControl section).</summary>
        public const string PreySenseHighestPerformanceName = "PreySense Highest Performance";

        public static bool IsPreySensePlan(string? name) =>
            string.Equals(name, PreySenseHighestPerformanceName, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Fork: makes "PreySense Highest Performance", a copy of Balanced (present on every PC, Modern Standby
        /// included) tuned the way ParkControl's Bitsum Highest Performance plan is: every core unparked, minimum
        /// processor state 100% (no frequency scaling), energy preference 0 (all performance) and aggressive boost,
        /// plugged in and on battery. Returns its id, or null when Windows refuses.
        /// </summary>
        public static Guid? CreateHighestPerformance()
        {
            Guid source = Balanced;
            if (Find(source) is null && Active() is Guid active) source = active;
            IntPtr dest = IntPtr.Zero;
            if (PowerDuplicateScheme(IntPtr.Zero, in source, ref dest) != 0 || dest == IntPtr.Zero) return null;
            Guid id;
            try { id = Marshal.PtrToStructure<Guid>(dest); }
            finally { LocalFree(dest); }

            byte[] name = System.Text.Encoding.Unicode.GetBytes(PreySenseHighestPerformanceName + "\0");
            PowerWriteFriendlyName(IntPtr.Zero, in id, IntPtr.Zero, IntPtr.Zero, name, (uint)name.Length);
            var values = new (PowerPlanSetting Setting, uint Value)[]
            {
                (ProcessorPolicySettings.UnparkedCoresEfficient, 100),
                (ProcessorPolicySettings.UnparkedCoresPerformance, 100),
                (ProcessorPolicySettings.MinStateEfficientCores, 100),
                (ProcessorPolicySettings.MinStatePerformanceCores, 100),
                (ProcessorPolicySettings.EppEfficientCores, 0),
                (ProcessorPolicySettings.EppPerformanceCores, 0),
                (ProcessorPolicySettings.BoostMode, ProcessorPolicySettings.BoostModeAggressive),
            };
            foreach (var (setting, value) in values)
            {
                Guid sub = setting.Subgroup, settingId = setting.Setting;
                PowerWriteACValueIndex(IntPtr.Zero, in id, in sub, in settingId, value);
                PowerWriteDCValueIndex(IntPtr.Zero, in id, in sub, in settingId, value);
            }
            return id;
        }

        private static string? FriendlyName(Guid id)
        {
            uint size = 0;
            if (PowerReadFriendlyName(IntPtr.Zero, in id, IntPtr.Zero, IntPtr.Zero, null, ref size) != 0 || size < 2) return null;
            var buffer = new byte[size];
            if (PowerReadFriendlyName(IntPtr.Zero, in id, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0) return null;
            string name = System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
            return name.Length == 0 ? null : name;
        }

        private const uint AccessScheme = 16;

        [DllImport("powrprof.dll")]
        private static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupGuid,
            uint accessFlags, uint index, byte[] buffer, ref uint bufferSize);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, in Guid schemeGuid, IntPtr subGroupGuid,
            IntPtr settingGuid, byte[]? buffer, ref uint bufferSize);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, in Guid schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerDuplicateScheme(IntPtr rootPowerKey, in Guid sourceSchemeGuid, ref IntPtr destinationSchemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteFriendlyName(IntPtr rootPowerKey, in Guid schemeGuid, IntPtr subGroupGuid,
            IntPtr settingGuid, byte[] buffer, uint bufferSize);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, in Guid schemeGuid,
            in Guid subGroupGuid, in Guid settingGuid, uint value);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, in Guid schemeGuid,
            in Guid subGroupGuid, in Guid settingGuid, uint value);

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LastInputInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint Size;
            public uint Time;
        }

        /// <summary>
        /// Fork: how many logical processors Windows has parked right now, out of how many, from the "Parking Status"
        /// performance counter (the same one Resource Monitor's CPU tab shows). Null if the counter can't be read.
        /// </summary>
        public static (int Parked, int Total)? ParkedCores()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT Name, ParkingStatus FROM Win32_PerfFormattedData_Counters_ProcessorInformation");
                int parked = 0, total = 0;
                foreach (System.Management.ManagementBaseObject row in searcher.Get())
                {
                    using (row)
                    {
                        if ((row["Name"] as string)?.Contains("_Total", StringComparison.Ordinal) != false) continue;
                        total++;
                        if (Convert.ToUInt32(row["ParkingStatus"] ?? 0u) != 0) parked++;
                    }
                }
                return total == 0 ? null : (parked, total);
            }
            catch { return null; }
        }

        /// <summary>
        /// True while an app asks Windows to keep the display on (games, video players, presentations): the same
        /// request that stops Windows turning the screen off. Controller input doesn't count as input to Windows,
        /// so this is what keeps a game or a video from looking idle.
        /// </summary>
        public static bool DisplayKeptOn()
        {
            const int SystemExecutionState = 16;
            const uint DisplayRequired = 0x00000002;
            return CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out uint state, sizeof(uint)) == 0
                && (state & DisplayRequired) != 0;
        }

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength,
            out uint outputBuffer, uint outputBufferLength);

        /// <summary>How long since the last keyboard, mouse or touch input in this session, or null if unknown.</summary>
        public static TimeSpan? TimeSinceLastInput()
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) return null;
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
