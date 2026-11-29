using System;
using System.Threading;
using System.Threading.Tasks;
using PreySense.Core.Configuration;
using PreySense.Core.Services;

namespace PreySense.Frontend.ViewModels
{
    /// <summary>
    /// Shared helpers for the fork's RTX features (Move apps off the RTX, RTX guard, RTX release).
    /// PreySense never leaves the RTX disabled: Move apps switches it off and straight back on.
    /// </summary>
    public partial class MainViewModel
    {
        private SemaphoreSlim? _rtxSwitchLock;
        /// <summary>Serializes switching the RTX off/on (Move apps, startup recovery).</summary>
        private SemaphoreSlim RtxSwitchLock => LazyInitializer.EnsureInitialized(ref _rtxSwitchLock, () => new SemaphoreSlim(1, 1));

        private static SessionConfig ReadSessionConfig()
        {
            try { return ConfigurationService.Instance.GetCurrent().Session; }
            catch { return new SessionConfig(); }
        }

        private async Task<bool> IsDiscreteGpuDrivingScreenAsync()
        {
            if (IsBiosDiscreteGpuActive) return true;
            return await Task.Run(() =>
            {
                try
                {
                    if (_hw.IsBiosDiscreteGpuActive) return true;
                    // Unknown counts as "yes": never risk switching off the GPU behind a screen.
                    return _hw.IsScreenOnDiscreteGpu() != false;
                }
                catch { return true; }
            });
        }

        /// <summary>
        /// Earlier builds had an "iGPU Only" mode that disabled the RTX in Windows, and a failed Move apps restart
        /// can leave it disabled too. If the RTX is disabled at startup or after sleep, switch it back on and
        /// return to the saved GPU mode. Never throws.
        /// </summary>
        internal async Task EnsureDiscreteGpuEnabledAsync(string reason, bool restoreGpuMode = true)
        {
            if (_disposed || _hw is null || _hw is MockHardwareService) return;
            if (_dispatcher != null && !_dispatcher.CheckAccess())
            {
                await _dispatcher.InvokeAsync<Task>(() => EnsureDiscreteGpuEnabledAsync(reason, restoreGpuMode)).Task.Unwrap();
                return;
            }
            if (!await RtxSwitchLock.WaitAsync(TimeSpan.FromSeconds(60))) return;
            bool markedBusy = false;
            try
            {
                if (_disposed || await Task.Run(() => _hw.IsDiscreteGpuDisabled()) != true) return;
                AppLogger.Log($"The RTX was left disabled in Windows; switching it back on ({reason}).");
                DiagnosticMessage = "Switching the RTX back on...";
                bool ok;
                using (await HardwareOperationGate.EnterDisplaySwitchAsync())
                {
                    if (!IsBusy) { IsBusy = true; markedBusy = true; }
                    ok = await Task.Run(() => _hw.SetDiscreteGpuEnabled(true));
                }
                if (markedBusy) { IsBusy = false; markedBusy = false; }
                if (!ok)
                {
                    DiagnosticMessage = "Could not switch the RTX on. Try again, or enable it in Device Manager.";
                    return;
                }
                // Wait (up to ~10 s) for NVIDIA's display-switch API; the fresh driver may put the idle RTX straight
                // back to sleep, and the API fails while it sleeps, so wake it before each try.
                for (int i = 0; i < 40; i++)
                {
                    await Task.Run(_hw.WakeDiscreteGpu);
                    var status = await Task.Run(() => _hw.IsDdsAvailable ? _hw.GetDdsStatus() : null);
                    if (status?.IsSupported == true) { ApplyDdsStatus(status); break; }
                    await Task.Delay(250);
                }
                try { await Task.Run(_hw.RefreshGpuAdapter); } catch { }
                DiagnosticMessage = "RTX switched back on.";
                int preference = Math.Clamp(ReadSessionConfig().GpuModePreference, 0, 2);
                if (restoreGpuMode && preference != 0)
                    await ApplyGpuMuxModeCoreAsync(preference, persistPreference: false);
                byte activeMode = ActivePowerMode;
                // Give the freshly loaded driver time to settle before NVIDIA's settings are written.
                _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(10)); ApplyPreferredGpuForMode(activeMode); });
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Could not check or re-enable the RTX ({reason}): {ex.Message}");
            }
            finally
            {
                if (markedBusy) IsBusy = false;
                RtxSwitchLock.Release();
            }
        }

        /// <summary>
        /// At Quit and at Windows sign-out/shutdown: if the RTX is disabled (for example Quit during a Move apps
        /// restart), switch it back on so Windows never starts with it disabled.
        /// </summary>
        private void EnableDiscreteGpuForExit(string why)
        {
            if (_hw is null || _hw is MockHardwareService) return;
            try
            {
                if (_hw.IsDiscreteGpuDisabled() != true) return;
                AppLogger.Log($"Switching the RTX back on ({why}).");
                // Bounded wait: the enable request is issued immediately; only the confirmation is waited on.
                Task.Run(() => _hw.SetDiscreteGpuEnabled(true)).Wait(TimeSpan.FromSeconds(why == "shutdown" ? 4 : 12));
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Could not switch the RTX back on ({why}): {ex.Message}");
            }
        }
    }
}
