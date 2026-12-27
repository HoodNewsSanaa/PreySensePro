using System;
using System.Threading;
using System.Threading.Tasks;
using PreySense.Core.Services;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

public partial class MainViewModel
{
    // The laptop always starts with the screen on Intel. NVIDIA's driver usually moves it to the RTX by itself soon
    // after sign-in, but not always.
    private const int NvidiaOnlyDriverWaitMs = 10_000;
    private const int NvidiaOnlyRetryMs = 5_000;
    private const int NvidiaOnlyAttempts = 3;
    private int _gpuModeSwitches;

    /// <summary>
    /// Right after sign-in, when plugged in: puts the screen back on the RTX if NVIDIA GPU Only was the last mode chosen
    /// and the driver didn't do it. Never when PreySense is started later.
    /// </summary>
    private async Task RestoreNvidiaOnlyAfterSignInAsync(Task sessionRestored)
    {
        try
        {
            await sessionRestored.ConfigureAwait(false); // the power mode and power source are known from here on
            if (!await Task.Run(StartedAtSignInAsync).ConfigureAwait(false)) return;
            await RestoreNvidiaOnlyAsync(
                () => RtxGuard.IsDesktopScreenOnAdapter("NVIDIA"),
                () => _dispatcher.InvokeAsync(() => ApplyGpuMuxModeCoreAsync((int)DdsDisplayMode.NvidiaGpuOnly, persistPreference: false)).Task.Unwrap(),
                NvidiaOnlyDriverWaitMs, NvidiaOnlyRetryMs).ConfigureAwait(false);
        }
        catch (Exception ex) { AppLogger.Error("[GPU mode] Restoring NVIDIA GPU Only: " + ex.Message); }
    }

    internal async Task RestoreNvidiaOnlyAsync(Func<bool?> screenOnRtx, Func<Task> switchToRtx, int driverWaitMs, int retryMs,
        Func<bool>? fullScreenApp = null)
    {
        fullScreenApp ??= IsFullScreenAppRunning;
        if (!WantsNvidiaOnlyRestored()) return;
        int switches = Volatile.Read(ref _gpuModeSwitches);
        // When anything else switches the GPU mode meanwhile, such as a click on a tile, that one wins.
        bool Superseded() => _disposed || switches != Volatile.Read(ref _gpuModeSwitches) ||
            Volatile.Read(ref _gpuSwitchInProgress) != 0;

        for (int attempt = 1; attempt <= NvidiaOnlyAttempts; attempt++)
        {
            long until = Environment.TickCount64 + (attempt == 1 ? driverWaitMs : retryMs);
            do
            {
                if (Superseded() || screenOnRtx() == true) return;
                await Task.Delay(Math.Min(500, retryMs)).ConfigureAwait(false);
            }
            while (Environment.TickCount64 < until);

            if (Superseded() || screenOnRtx() != false || !WantsNvidiaOnlyRestored()) return;
            if (fullScreenApp())
            {
                AppLogger.Info($"[GPU mode] Something fills the screen; NVIDIA GPU Only not restored (try {attempt} of {NvidiaOnlyAttempts}).");
                continue;
            }
            await switchToRtx().ConfigureAwait(false);
            switches = Volatile.Read(ref _gpuModeSwitches);
            if (IsGpuNvidiaOnlyActive)
            {
                AppLogger.Info("[GPU mode] The screen started on Intel; switched back to NVIDIA GPU Only.");
                return;
            }
            AppLogger.Info($"[GPU mode] Could not switch back to NVIDIA GPU Only (try {attempt} of {NvidiaOnlyAttempts}): {DiagnosticMessage}");
        }
    }

    private bool WantsNvidiaOnlyRestored() =>
        PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent().Session.GpuModePreference == (int)DdsDisplayMode.NvidiaGpuOnly &&
        IsAcConnected && ActivePowerMode != PreySense.Mode.ProfileManager.BatteryMax &&
        !IsBiosDiscreteGpuActive && !IsGpuIgpuOnlyActive && !IsOnUsbCNow();

    /// <summary>Reads the inlet itself: what the dashboard shows isn't kept up to date while its window is hidden.</summary>
    private bool IsOnUsbCNow()
    {
        var inlet = PowerInletReader is not null
            ? PowerInletReader()
            : (_hw as PreySense.Frontend.Services.ProductionHardwareService)?.ReadPowerInletTelemetry();
        return inlet is { Supported: true, Inlet: PreySense.Core.Hardware.PowerInletKind.UsbCPd };
    }
}
