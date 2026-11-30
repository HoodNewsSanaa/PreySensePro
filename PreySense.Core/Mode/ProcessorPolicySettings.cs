using System;

namespace PreySense.Mode
{
    /// <summary>
    /// Fork: Windows processor power settings PreySense can set per mode, held on the active power plan by
    /// <see cref="PowerPlanGuard"/>.
    /// <list type="bullet">
    /// <item>Energy performance preference (PERFEPP / PERFEPP1): 0 = all performance, 100 = all efficiency. Tells the
    /// CPU how eagerly to raise its clocks. Class 0 is the E-cores and class 1 the P-cores on Intel hybrid chips.</item>
    /// <item>Heterogeneous scheduling policy (SCHEDPOLICY for long-running threads, SHORTSCHEDPOLICY for short ones):
    /// 0 all processors, 1 performant only, 2 prefer performant, 3 efficient only, 4 prefer efficient, 5 automatic.</item>
    /// </list>
    /// </summary>
    public static class ProcessorPolicySettings
    {
        private static readonly Guid SubgroupProcessor = new("54533251-82be-4824-96c1-47b60b740d00");

        public static readonly PowerPlanSetting EppEfficientCores = new(
            SubgroupProcessor, new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"), "Energy performance preference (E-cores)");

        public static readonly PowerPlanSetting EppPerformanceCores = new(
            SubgroupProcessor, new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6864"), "Energy performance preference (P-cores)");

        public static readonly PowerPlanSetting LongThreadScheduling = new(
            SubgroupProcessor, new Guid("93b8b6dc-0698-4d1c-9ee4-0644e900c85d"), "Scheduling policy (long threads)");

        public static readonly PowerPlanSetting ShortThreadScheduling = new(
            SubgroupProcessor, new Guid("bae08b81-2d5e-4688-ad6a-13243356654b"), "Scheduling policy (short threads)");

        /// <summary>
        /// Fork: core parking minimum cores (CPMINCORES / CPMINCORES1), in percent of each core class. 100 keeps every
        /// core unparked, so Windows may run threads on all of them instead of packing light work onto a few.
        /// </summary>
        public static readonly PowerPlanSetting UnparkedCoresEfficient = new(
            SubgroupProcessor, new Guid("0cc5b647-c1df-4637-891a-dec35c318583"), "Core parking min cores (class 0)");

        public static readonly PowerPlanSetting UnparkedCoresPerformance = new(
            SubgroupProcessor, new Guid("0cc5b647-c1df-4637-891a-dec35c318584"), "Core parking min cores (class 1)");

        public const int AllCoresUnparked = 100;

        /// <summary>Fork: core parking percentages offered per mode (ParkControl section); 100 keeps every core unparked.</summary>
        public static readonly int[] UnparkedCoresChoices = { 0, 10, 25, 50, 75, 100 };

        public static bool IsValidPercent(int? percent) => percent is >= 0 and <= 100;

        /// <summary>
        /// Fork: minimum processor state (PROCTHROTTLEMIN / PROCTHROTTLEMIN1), in percent. 100 turns frequency scaling
        /// off: the cores never clock below their base frequency.
        /// </summary>
        public static readonly PowerPlanSetting MinStateEfficientCores = new(
            SubgroupProcessor, new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c"), "Minimum processor state (class 0)");

        public static readonly PowerPlanSetting MinStatePerformanceCores = new(
            SubgroupProcessor, new Guid("893dee8e-2bef-41e0-89c6-b55d0929964d"), "Minimum processor state (class 1)");

        /// <summary>Minimum processor state percentages offered per mode; 100 = frequency scaling off.</summary>
        public static readonly int[] MinStateChoices = { 5, 25, 50, 75, 100 };

        /// <summary>Processor performance boost mode (PERFBOOSTMODE): 2 = aggressive.</summary>
        public static readonly PowerPlanSetting BoostMode = new(
            SubgroupProcessor, new Guid("be337238-0d82-4146-a960-4f3749d470c7"), "Processor boost mode");

        public const int BoostModeAggressive = 2;

        /// <summary>
        /// Fork: core parking max cores (CPMAXCORES / CPMAXCORES1), in percent of each core class: at most this many
        /// cores are ever unparked, so the rest always stay parked.
        /// </summary>
        public static readonly PowerPlanSetting MaxUnparkedCoresEfficient = new(
            SubgroupProcessor, new Guid("ea062031-0e34-4ff1-9b6d-eb1059334028"), "Core parking max cores (class 0)");

        public static readonly PowerPlanSetting MaxUnparkedCoresPerformance = new(
            SubgroupProcessor, new Guid("ea062031-0e34-4ff1-9b6d-eb1059334029"), "Core parking max cores (class 1)");

        /// <summary>Max unparked core percentages offered per mode.</summary>
        public static readonly int[] MaxUnparkedCoresChoices = { 75, 50, 25 };

        /// <summary>How many cores Windows unparks / parks at a time: 0 ideal, 1 single core, 2 all possible, 3 one eighth.</summary>
        public static readonly PowerPlanSetting ParkingIncreasePolicy = new(
            SubgroupProcessor, new Guid("c7be0679-2817-4d69-9d02-519a537ed0c6"), "Core parking increase policy");

        public static readonly PowerPlanSetting ParkingDecreasePolicy = new(
            SubgroupProcessor, new Guid("71021b41-c749-4d21-be74-a00f335d582b"), "Core parking decrease policy");

        /// <summary>Check intervals Windows waits before unparking / parking cores (1-100).</summary>
        public static readonly PowerPlanSetting ParkingIncreaseTime = new(
            SubgroupProcessor, new Guid("2ddd5a84-5a71-437e-912a-db0b8c788732"), "Core parking increase time");

        public static readonly PowerPlanSetting ParkingDecreaseTime = new(
            SubgroupProcessor, new Guid("dfd10d17-d5eb-45dd-877a-9a34ddd15c82"), "Core parking decrease time");

        /// <summary>
        /// "Park eagerly": unpark one core at a time and only after 3 checks of sustained load; park every core that
        /// can be parked, after 1 check. Windows' Balanced uses ideal / ideal, 1 and 3.
        /// </summary>
        public static readonly (PowerPlanSetting Setting, int Value)[] EagerParking =
        {
            (ParkingIncreasePolicy, 1),
            (ParkingDecreasePolicy, 2),
            (ParkingIncreaseTime, 3),
            (ParkingDecreaseTime, 1),
        };

        public const int SchedulingEfficientOnly = 3;
        public const int SchedulingPreferEfficient = 4;

        public static bool IsValidEpp(int? percent) => percent is >= 0 and <= 100;

        /// <summary>The per-mode choices offered: prefer E-cores, or E-cores only.</summary>
        public static bool IsValidScheduling(int? policy) => policy is SchedulingEfficientOnly or SchedulingPreferEfficient;

        /// <summary>Writes <paramref name="value"/> for AC and DC and holds it until <see cref="Restore"/>.</summary>
        public static bool Apply(PowerPlanSetting setting, int value) => PowerPlanGuard.Hold(setting, (uint)Math.Max(0, value));

        /// <summary>Stops holding the setting and writes back the values it had before PreySense changed it.</summary>
        public static bool Restore(PowerPlanSetting setting, int? ac, int? dc) =>
            PowerPlanGuard.Release(setting, ac is int a ? (uint)a : null, dc is int d ? (uint)d : null);

        /// <summary>The current AC or DC value on the active plan.</summary>
        public static int? Read(PowerPlanSetting setting, bool dc) =>
            PowerPlanGuard.Read(setting, dc) is uint v ? (int)v : null;
    }
}
