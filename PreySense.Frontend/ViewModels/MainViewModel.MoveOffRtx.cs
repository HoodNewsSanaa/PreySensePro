using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PreySense.Frontend.Services;
using PreySense.Gpu;

namespace PreySense.Frontend.ViewModels;

/// <summary>
/// "Move off RTX" on the dashboard: one press sets every app on the RTX right now to Power saving (Intel), the same
/// way RTX Guard does, whether or not the guard is on. It only looks at the RTX when Windows and the EC say it is
/// awake, so pressing it while the RTX sleeps doesn't wake it. Apps set to High performance in Windows are switched
/// too, since the button is pressed on purpose. Windows applies the change only when an app starts, so the moved apps
/// are then closed the normal way and started again.
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan MoveOffRtxStatusTime = TimeSpan.FromSeconds(10);
    private int _moveOffRtxStatusId;

    [ObservableProperty]
    private string _moveOffRtxStatus = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveOffRtxCommand))]
    private bool _isMovingOffRtx;

    private bool? _showMoveOffRtx;

    /// <summary>Shown on laptops with an NVIDIA GPU, in the real app only.</summary>
    public bool ShowMoveOffRtx => _showMoveOffRtx ??=
        RtxGuardEnabledHere && PreySense.Helpers.DeviceHelper.HasSingleNvidiaDisplayAdapter();

    private bool CanMoveOffRtx() => !IsMovingOffRtx;

    [RelayCommand(CanExecute = nameof(CanMoveOffRtx))]
    private async Task MoveOffRtxAsync()
    {
        if (!RtxGuardEnabledHere) return;
        IsMovingOffRtx = true;
        string status;
        try
        {
            status = await Task.Run(MoveOffRtxNow);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[Move off RTX] " + ex.Message);
            status = LocalizationService.Get("Move_Off_Rtx_Failed");
        }
        finally
        {
            IsMovingOffRtx = false;
        }

        int id = Interlocked.Increment(ref _moveOffRtxStatusId);
        MoveOffRtxStatus = status;
        await Task.Delay(MoveOffRtxStatusTime);
        if (id == Volatile.Read(ref _moveOffRtxStatusId)) MoveOffRtxStatus = string.Empty;
    }

    private string MoveOffRtxNow()
    {
        if (PreySense.Helpers.DeviceHelper.ReadNvidiaDisplayDisabled() == true)
            return LocalizationService.Get("Move_Off_Rtx_Asleep");

        bool? ecPowered = RtxPowerSensor.ReadPowered();
        bool awake = false;
        if (ecPowered != false)
        {
            PreySense.Helpers.DeviceHelper.InvalidateDisplayDevicePowerStateCache();
            awake = PreySense.Helpers.DeviceHelper.GetDisplayDevicePowerState("VEN_10DE") == 1;
        }
        if (!awake) return LocalizationService.Get("Move_Off_Rtx_Asleep");
        if (ScreenOnRtx()) return LocalizationService.Get("Move_Off_Rtx_Screen");

        // Don't run at the same time as the guard's own check.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Interlocked.Exchange(ref _rtxGuardChecking, 1) != 0)
        {
            if (DateTime.UtcNow > deadline) return LocalizationService.Get("Move_Off_Rtx_Failed");
            Thread.Sleep(100);
        }
        try
        {
            var luids = RtxGuard.NvidiaAdapterLuids();
            var pids = luids.Count == 0 ? null : RtxGuard.ProcessesOnAdapters(luids);
            if (pids is null || pids.Count == 0) return LocalizationService.Get("Move_Off_Rtx_Nothing");

            var (moved, leftAlone) = MoveAppsToIntegrated(pids, overrideHighPerformance: true);
            // Apps already on Power saving that still run on the RTX started before that was set: restart them too.
            var restart = moved.Concat(leftAlone.Where(RtxGuard.IsSetToPowerSaving)).ToList();
            var (restarted, stillRunning) = restart.Count == 0 ? new AppRestarter.Result(new(), new()) : AppRestarter.Restart(restart);
            var leftOn = leftAlone.Where(entry => !restart.Contains(entry, StringComparer.OrdinalIgnoreCase)).ToList();

            var parts = new List<string>();
            if (restarted.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_Restarted_0", string.Join(", ", restarted.Distinct(StringComparer.OrdinalIgnoreCase))));
            if (stillRunning.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_StillOpen_0", string.Join(", ", stillRunning.Distinct(StringComparer.OrdinalIgnoreCase))));
            if (leftOn.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_AlreadySet_0", Names(leftOn)));
            if (parts.Count == 0) return LocalizationService.Get("Move_Off_Rtx_Nothing");

            AppLogger.Log($"[Move off RTX] moved {moved.Count}, restarted {restarted.Count}, still open {stillRunning.Count}.");
            return string.Join(" ", parts);
        }
        finally
        {
            Interlocked.Exchange(ref _rtxGuardChecking, 0);
        }

        static string Names(IEnumerable<string> entries) =>
            string.Join(", ", entries.Select(ShortAppName).Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
