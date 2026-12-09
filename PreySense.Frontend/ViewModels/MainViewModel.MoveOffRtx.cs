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
/// awake, so pressing it while the RTX sleeps doesn't wake it. Apps the user set to High performance are left alone
/// unless RTX Guard is on for this mode. Windows applies the change when each app next starts.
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

            var (moved, leftAlone) = MoveAppsToIntegrated(pids);
            var highPerformance = leftAlone.Count == 0
                ? new Dictionary<string, string>()
                : RtxGuard.HighPerformanceApps();
            var kept = leftAlone.Where(highPerformance.ContainsKey).ToList();
            var alreadySet = leftAlone.Except(kept).ToList();

            var parts = new List<string>();
            if (moved.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_Moved_0", Names(moved)));
            if (alreadySet.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_AlreadySet_0", Names(alreadySet)));
            if (kept.Count > 0)
                parts.Add(LocalizationService.Format("Move_Off_Rtx_HighPerformance_0", Names(kept)));
            if (parts.Count == 0) return LocalizationService.Get("Move_Off_Rtx_Nothing");

            AppLogger.Log($"[Move off RTX] moved {moved.Count}, already Power saving {alreadySet.Count}, High performance {kept.Count}.");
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
