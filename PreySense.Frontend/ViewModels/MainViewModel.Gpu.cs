using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PreySense.Core.Driver;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Gpu;
using PreySense.Helpers;

namespace PreySense.Frontend.ViewModels
{
    public partial class MainViewModel
    {
        private int _gpuSwitchInProgress;
        private int _gpuDisplayRevision;

        // GPU Power Target & Driver Hardware Controls
        [ObservableProperty] private int? _gpuBasePowerWatts;



        [ObservableProperty] private string _gpuStateDescription = "—";
        [ObservableProperty] private string _activeGpuPowerCeiling = "—";
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGpuOptimusActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAutoActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuNvidiaOnlyActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuEnduranceActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuStandardActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuUltimateActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAdvancedOptimusActive))]
        private int _activeGpuMuxMode = -1; // 0 = Optimus (iGPU), 1 = Automatic (Auto DDS), 2 = NVIDIA GPU Only (dGPU)
        [ObservableProperty] private string _gpuMuxModeName = "—";
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGpuEnduranceActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuStandardActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuUltimateActive))]
        [NotifyPropertyChangedFor(nameof(GpuModeTileColumns))]
        [NotifyPropertyChangedFor(nameof(IsGpuOptimusActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAutoActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuNvidiaOnlyActive))]
        [NotifyPropertyChangedFor(nameof(IsGpuAdvancedOptimusActive))]
        [NotifyPropertyChangedFor(nameof(ShowDdsGpuTiles))]
        private bool _isBiosDiscreteGpuActive;

        public bool ShowDdsGpuTiles => !IsBiosDiscreteGpuActive;
        public int GpuModeTileColumns => IsBiosDiscreteGpuActive ? 2 : 4;

        // GPU selection flags (0=Optimus, 1=Automatic, 2=NVIDIA Only)
        public bool IsGpuEnduranceActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 0;
        public bool IsGpuStandardActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 1;
        public bool IsGpuUltimateActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 2;
        public bool IsGpuOptimusActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 0;
        public bool IsGpuAutoActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 1;
        public bool IsGpuNvidiaOnlyActive => !IsBiosDiscreteGpuActive && ActiveGpuMuxMode == 2;
        public bool IsGpuAdvancedOptimusActive => ActiveGpuMuxMode == 2 && !IsBiosDiscreteGpuActive;
        partial void OnIsBiosDiscreteGpuActiveChanged(bool value)
        {
            if (value)
                GpuMuxModeName = "dGPU Only";
        }

        private (bool biosDiscrete, DdsStatus? dds) ReadGpuDisplayState(bool onlyIfScreenOnRtx = false)
        {
            try
            {
                if (_hw.IsBiosDiscreteGpuActive) return (true, null);
            }
            catch (Exception ex) { AppLogger.Error($"GPU topology read failed: {ex.Message}"); }

            // Fork: NVIDIA's display-switch API wakes the RTX. An RTX that is asleep or switched off can't be
            // driving the screen (and firmware dGPU Only keeps it awake), so it isn't asked.
            if (IsRtxAsleepOrOff()) return (false, null);
            // Nor, on display changes, while the laptop screen is on Intel: the GPU mode only changes through
            // PreySense (which reads it after each switch) or by the RTX taking over the screen. Display changes
            // happen often (dwm, refresh rate, brightness), and each read kept an awake RTX up for seconds more.
            if (onlyIfScreenOnRtx && _hw is ProductionHardwareService)
            {
                bool? screenOnRtx = null;
                try { screenOnRtx = PreySense.Helpers.DeviceHelper.IsDesktopScreenOnAdapter("NVIDIA"); } catch { }
                if (screenOnRtx == false) return (false, null);
            }

            DdsStatus? dds = ReadLiveDdsStatus();
            return (!HasKnownDdsSelection(dds) && ReadFirmwareDiscrete(), dds);
        }

        private DdsStatus? ReadLiveDdsStatus()
        {
            try { return _hw.IsDdsAvailable ? _hw.GetDdsStatus() : null; }
            catch (Exception ex)
            {
                AppLogger.Error($"GPU display status read failed: {ex.Message}");
                return null;
            }
        }

        // A firmware setting can be staged for the next boot. A known live
        // DDS selection takes precedence over it.
        private static bool HasKnownDdsSelection(DdsStatus? dds) => dds is
            { IsSupported: true, KmdResponse: 0, IsAutomatic: true } or
            { IsSupported: true, KmdResponse: 0, ActiveMux: DdsActiveMux.Optimus or DdsActiveMux.dGPU };

        private bool ReadFirmwareDiscrete()
        {
            try { return _hw.GetGpuMuxMode() == AcerWmi.GpuMux.Discrete; }
            catch (Exception ex)
            {
                AppLogger.Error($"Firmware GPU MUX read failed: {ex.Message}");
                return false;
            }
        }

        private void NotifyGpuSelectionsChanged()
        {
            OnPropertyChanged(nameof(ShowDdsGpuTiles));
            OnPropertyChanged(nameof(GpuModeTileColumns));
            OnPropertyChanged(nameof(IsGpuEnduranceActive));
            OnPropertyChanged(nameof(IsGpuStandardActive));
            OnPropertyChanged(nameof(IsGpuUltimateActive));
            OnPropertyChanged(nameof(IsGpuOptimusActive));
            OnPropertyChanged(nameof(IsGpuAutoActive));
            OnPropertyChanged(nameof(IsGpuNvidiaOnlyActive));
            OnPropertyChanged(nameof(IsGpuAdvancedOptimusActive));
        }

        private void ApplyDdsStatus(DdsStatus? status)
        {
            if (IsBiosDiscreteGpuActive) return;
            ActiveGpuMuxMode = status switch
            {
                { IsSupported: true, KmdResponse: 0, IsAutomatic: true } => 1,
                { IsSupported: true, KmdResponse: 0, ActiveMux: DdsActiveMux.dGPU } => 2,
                { IsSupported: true, KmdResponse: 0, ActiveMux: DdsActiveMux.Optimus } => 0,
                _ => -1
            };
            GpuMuxModeName = GetGpuModeName(ActiveGpuMuxMode);
        }

        private static string GetGpuModeName(int mode) => mode switch
        {
            2 => "NVIDIA GPU Only",
            1 => "Automatic",
            0 => "Optimus",
            _ => "—"
        };

        private static void SaveGpuModePreference(int mode)
        {
            try
            {
                PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg =>
                {
                    cfg.Session.GpuModePreference = Math.Clamp(mode, 0, 2);
                });
            }
            catch { }
        }

        [RelayCommand]
        public async Task SetGpuMuxModeAsync(object? muxParam)
        {
            int muxVal = muxParam switch
            {
                int i => i,
                byte b => (int)b,
                string s when int.TryParse(s, out int parsed) => parsed,
                _ => -1
            };
            if (muxVal < 0 || muxVal > 2) return;
            ForgetGpuRestoreForHandPick(muxVal); // Fork

            if (IsBiosDiscreteGpuActive)
            {
                if (muxVal == 1)
                    await RestoreBiosAutomaticAsync();
                return;
            }

            // Fork: moving the screen to the RTX. Hand back the per-app choices that keep apps on Intel first (Power
            // saving, High performance overrides, the Vulkan hide): they are Windows settings only, so apps started
            // from now on use the RTX. Nothing that talks to NVIDIA's driver or the PCIe link runs here: the clock
            // cap, PCIe link saving and the preferred GPU follow once the switch has settled (OnGpuModeSwitched),
            // because driver work next to a display switch was followed by full lockups.
            bool toRtx = muxVal == (int)DdsDisplayMode.NvidiaGpuOnly && !ScreenOnRtxSelected();
            if (toRtx)
            {
                _screenMovingToRtx = true;
                byte mode = ActivePowerMode;
                await Task.Run(() => ApplyRtxGuardForMode(mode));
            }
            try
            {
                // NVIDIA's display-switch API needs the RTX enabled in Windows.
                await EnsureDiscreteGpuEnabledAsync("mode", restoreGpuMode: false);
                await ApplyGpuMuxModeCoreAsync(muxVal, persistPreference: true);
            }
            finally
            {
                if (toRtx)
                {
                    _screenMovingToRtx = false;
                    if (!ScreenOnRtxSelected())
                    {
                        // The switch didn't happen: put the per-app choices back (Windows settings only).
                        byte mode = ActivePowerMode;
                        await Task.Run(() => ApplyRtxGuardForMode(mode));
                    }
                }
            }
        }

        private async Task ApplyGpuMuxModeCoreAsync(int muxVal, bool persistPreference)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _gpuSwitchInProgress, 1, 0) != 0)
            {
                DiagnosticMessage = "GPU mode switch already in progress.";
                return;
            }
            System.Threading.Interlocked.Increment(ref _gpuDisplayRevision);
            DiagnosticMessage = $"Switching GPU mode to {GetGpuModeName(muxVal)}...";
            IsBusy = true;
            bool resumedDisplayService = false;
            try
            {
                using var hardwareLease = await HardwareOperationGate.EnterDisplaySwitchAsync();
                // Fork: the RTX guard may have stopped the NVIDIA service display switching needs.
                if (_hw is ProductionHardwareService)
                    resumedDisplayService = await Task.Run(ResumeNvidiaDisplayServiceForSwitch);
                // Fork: NVIDIA's display-switch API fails while the RTX is asleep, so wake it first
                // (and again before each retry: it can fall back asleep within seconds).
                DdsStatus? current = null;
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    await Task.Run(_hw.WakeDiscreteGpu);
                    current = await Task.Run(ReadLiveDdsStatus);
                    if (current?.IsSupported == true) break;
                    await Task.Delay(500);
                }
                if (!HasKnownDdsSelection(current) && await Task.Run(ReadFirmwareDiscrete))
                {
                    IsBiosDiscreteGpuActive = true;
                    if (muxVal == (int)DdsDisplayMode.Automatic)
                        await RestoreBiosAutomaticAsync();
                    else
                        DiagnosticMessage = "Select Auto and restart to leave firmware dGPU Only mode.";
                    return;
                }
                if (current?.IsSupported != true)
                {
                    // After a restart of the RTX, NVIDIA's display switching API keeps failing until Windows restarts.
                    DiagnosticMessage = await Task.Run(RtxGuard.RtxRestartedSinceBoot)
                        ? "NVIDIA Advanced Optimus is not available until Windows restarts (the RTX was restarted)."
                        : "NVIDIA Advanced Optimus is not available.";
                    return;
                }
                var targetDdsMode = (DdsDisplayMode)muxVal;
                if (current.Matches(targetDdsMode))
                {
                    // Auto may currently route through either GPU. Do not reset its MUX
                    // to the Optimus base or COMMIT an unchanged live driver preference.
                    ApplyDdsStatus(current);
                    if (persistPreference) SaveGpuModePreference(muxVal);
                    DiagnosticMessage = $"GPU mode already set to {GetGpuModeName(muxVal)}.";
                    return;
                }
                var prevRenderMode = System.Windows.Media.RenderOptions.ProcessRenderMode;
                try
                {
                    System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    if (System.Windows.Application.Current != null)
                        await _dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    if (_hw is ProductionHardwareService) await Task.Run(NvmlHelper.Shutdown);
                    var (ok, msg) = await Task.Run(() => _hw.SetDdsMode(targetDdsMode));
                    if (!ok)
                    {
                        ApplyDdsStatus(await Task.Run(() => _hw.GetDdsStatus()));
                        DiagnosticMessage = $"Could not switch GPU mode: {msg}";
                        return;
                    }
                    DdsStatus? confirmed = null;
                    for (int attempt = 0; attempt < 20; attempt++)
                    {
                        confirmed = await Task.Run(() => _hw.GetDdsStatus());
                        if (confirmed?.Matches(targetDdsMode) == true) break;
                        if (attempt < 19) await Task.Delay(250);
                    }
                    ApplyDdsStatus(confirmed);
                    if (confirmed?.Matches(targetDdsMode) != true)
                    {
                        bool blocked = await Task.Run(() => _hw.HasDdsBlockers());
                        DiagnosticMessage = blocked
                            ? "GPU switch blocked by an app. Close it and try again."
                            : "GPU mode change was not confirmed.";
                        return;
                    }
                    // Adapter handles acquired before re-enable may still be invalid.
                    await Task.Run(_hw.RefreshGpuAdapter);
                    if (persistPreference)
                        SaveGpuModePreference(muxVal);
                    DiagnosticMessage = $"GPU mode set to {GetGpuModeName(muxVal)}.";
                    OnGpuModeSwitched(); // Fork: everything follows the new GPU
                    var display = await Task.Run(() => (_hw.GetSupportedRefreshRates(), _hw.GetDisplayRefreshRate()));
                    ApplyRefreshRateOptions(display.Item1, display.Item2);
                }
                finally { System.Windows.Media.RenderOptions.ProcessRenderMode = prevRenderMode; }
            }
            catch (Exception ex) { DiagnosticMessage = $"GPU mode error: {ex.Message}"; }
            finally
            {
                IsBusy = false;
                // Fork: GPU switches are rare, so every outcome goes in the log (a failed switch left no trace before).
                AppLogger.Error($"[GPU mode] To {GetGpuModeName(muxVal)}: {DiagnosticMessage}");
                MarkGpuSwitchEnded();
                System.Threading.Volatile.Write(ref _gpuSwitchInProgress, 0);
                if (resumedDisplayService)
                    _ = Task.Run(() => PauseNvidiaDisplayServiceAfterSwitch(true));
            }
        }

        [RelayCommand]
        public async Task SetBiosDiscreteGpuAsync()
        {
            if (IsBiosDiscreteGpuActive)
                return;

            await SetBiosGpuModeAsync(
                PreySense.Helpers.AcerWmi.GpuMux.Discrete,
                "Would you like to switch to dGPU Only mode and restart now?",
                "PreySense Pro • Hardware Discrete GPU",
                " • Hardware Display MUX");
        }

        private Task RestoreBiosAutomaticAsync() => SetBiosGpuModeAsync(
            AcerWmi.GpuMux.Automatic, "Would you like to switch to Auto and restart now?",
            "PreySense Pro • Auto", " • Auto");

        private async Task SetBiosGpuModeAsync(int muxMode, string message, string title, string subtitle)
        {
            if (!ConfirmGpuRestart(message, title, subtitle))
                return;

            IsBusy = true;
            try
            {
                // The panel may be wired to the NVIDIA GPU after the restart: it must not be left disabled.
                await EnsureDiscreteGpuEnabledAsync("bios", restoreGpuMode: false);
                if (await Task.Run(() => _hw.IsDiscreteGpuDisabled()) == true)
                {
                    DiagnosticMessage = "Could not switch the RTX back on, so the GPU mode was not changed.";
                    return;
                }
                bool ok = await Task.Run(() => _hw.SetGpuMuxMode(muxMode));
                if (ok)
                {
                    IsBiosDiscreteGpuActive = muxMode == PreySense.Helpers.AcerWmi.GpuMux.Discrete;
                    NotifyGpuSelectionsChanged();
                    DiagnosticMessage = "Restarting to apply the GPU mode...";
                    RestartToApplyGpuMode();
                }
                else
                {
                    DiagnosticMessage = "Could not set the GPU mode.";
                }
            }
            catch (Exception ex)
            {
                DiagnosticMessage = $"GPU mode error: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        private static bool ConfirmGpuRestart(string message, string title, string subtitle)
        {
            if (System.Windows.Application.Current?.Dispatcher == null)
                return false;

            bool? dialogResult = false;
            void Show()
            {
                bool previousAutoHideSuppression = App.SuppressAutoHide;
                App.SuppressAutoHide = true;
                try
                {
                    var dialog = new Views.CustomModalDialog
                    {
                        Owner = System.Windows.Application.Current?.MainWindow,
                        Title = title,
                        HeaderSubtitle = subtitle,
                        Message = message,
                        ConfirmText = "Apply & Restart Now"
                    };
                    dialogResult = dialog.ShowDialog();
                }
                finally
                {
                    App.SuppressAutoHide = previousAutoHideSuppression;
                }
            }

            if (System.Windows.Application.Current.Dispatcher.CheckAccess())
                Show();
            else
                System.Windows.Application.Current.Dispatcher.Invoke(Show);

            return dialogResult == true;
        }

        private static void RestartToApplyGpuMode()
        {
            // /t 0 and no comment. A delayed shutdown with /c opens a second Windows dialog.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/r /t 0 /f",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }


    }
}
