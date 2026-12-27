using System;
using PreySense.Core.Hardware;

namespace PreySense.Frontend.Services;

/// <summary>
/// Whether the RTX has power, from the EC's own flag (VGAF). It's read from EC memory through the PreySense driver,
/// never from the RTX or NVIDIA's driver, so it can't wake it. Windows' device record can say "asleep" while the card
/// still has power. The EC flag can also clear in light sleep, so check the PCIe port too.
/// Only used on models where upstream verified the flag with the RTX both awake and asleep, and only once PreySense
/// has already started its driver (reading never starts it).
/// </summary>
internal static class RtxPowerSensor
{
    internal static bool IsPowerDownObserved(int? gpu, int? port, bool? ecPowered) =>
        gpu == 4 && port == 4 && ecPowered != true;

    private static Func<string?>? _model;
    private static Func<bool>? _qualified;
    private static bool? _isQualified;

    /// <summary>Set by the real hardware service; tests never set it, so they never read EC memory.</summary>
    internal static void Configure(Func<string?> model, Func<bool> qualified)
    {
        _model = model;
        _qualified = qualified;
        _isQualified = null;
    }

    /// <summary>True when the EC flag can be read on this laptop.</summary>
    internal static bool IsAvailable => ReadPowered() is not null;

    /// <summary>True = the RTX has power, false = it is powered off, null = the EC flag can't be read here.</summary>
    internal static bool? ReadPowered()
    {
        try
        {
            if (_model is null || _qualified is null) return null;
            _isQualified ??= _qualified();
            if (_isQualified != true) return null;
            var backend = CpuDriverRuntime.InitializedBackend;
            if (backend is null || !backend.IsInitialized) return null;
            return EcDiagnosticsReader.TryReadDgpuPowered(backend, _model(), out bool powered) ? powered : null;
        }
        catch
        {
            return null;
        }
    }
}
