namespace PreySense.Mode;

/// <summary>Immediate boost increases with temperature hysteresis on decreases; no timer or keepalive.</summary>
public sealed class FanCurveFollower
{
    public const int CoolingHysteresisCelsius = 3;
    private int _cpuStage, _gpuStage;
    public int CpuStage => _cpuStage;
    public int GpuStage => _gpuStage;
    public int? CpuPendingStage => null;
    public int? GpuPendingStage => null;

    // Legacy timing arguments remain source-compatible but never delay a request.
    public (int CpuPercent, int GpuPercent, int Stage) Evaluate(
        int cpuTemp, int gpuTemp, FanStage[] stages, int delaySeconds = 0, long nowMs = 0)
    {
        if (stages == null || stages.Length == 0) return (0, 0, 0);
        _cpuStage = Follow(cpuTemp, stages, false, _cpuStage);
        _gpuStage = Follow(gpuTemp is > 0 and <= 125 ? gpuTemp : cpuTemp, stages, true, _gpuStage);
        return (stages[_cpuStage].CpuDutyPercent, stages[_gpuStage].GpuDutyPercent, Math.Max(_cpuStage, _gpuStage));
    }

    /// <summary>
    /// Fork: fans only stop well below the temperature that started them. With the usual 3 °C they would start and
    /// stop every minute or so near the trip point, and the spin-up is the part you hear.
    /// </summary>
    public const int FanStopHysteresisCelsius = 12;

    private static bool Reached(int temperature, int rise) => rise < FanStage.DisabledTripCelsius && temperature >= rise;
    private static bool Cooled(int temperature, int rise, int hysteresis) =>
        rise >= FanStage.DisabledTripCelsius || temperature <= rise - hysteresis;
    private static int Follow(int temperature, FanStage[] stages, bool gpu, int current)
    {
        int stage = Math.Clamp(current, 0, stages.Length - 1);
        int Rise(int index) => stages[index].RiseCelsius(gpu);
        int Duty(int index) => gpu ? stages[index].GpuDutyPercent : stages[index].CpuDutyPercent;
        // Stepping down into a stage where this fan is off needs the larger margin.
        int Hysteresis(int index) => Duty(index) == 0 && Duty(index + 1) > 0 ? FanStopHysteresisCelsius : CoolingHysteresisCelsius;
        while (stage < stages.Length - 1 && Reached(temperature, Rise(stage))) stage++;
        while (stage > 0 && Cooled(temperature, Rise(stage - 1), Hysteresis(stage - 1))) stage--;
        return stage;
    }
    public void Reset() { _cpuStage = _gpuStage = 0; }
}
