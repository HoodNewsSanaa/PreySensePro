using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace PreySense.Helpers
{
    /// <summary>
    /// Fork: switches the screens off without sleeping, like Windows' "turn off my screen after" timeout.
    /// Apps, downloads and audio keep running; any mouse, touchpad or key input turns the screens back on.
    /// On an OLED panel the pixels go fully dark.
    /// </summary>
    public static class ScreenPower
    {
        private const uint WM_SYSCOMMAND = 0x0112;
        private const int SC_MONITORPOWER = 0xF170;
        private const int MonitorOff = 2;
        private static readonly IntPtr HwndBroadcast = new(0xFFFF);

        /// <summary>
        /// Input in this window would turn the screen straight back on (the key or click that asked for it is
        /// still settling), so the screen is switched off this long after the request.
        /// </summary>
        public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);

        /// <summary>Test seam: replaces the Windows call.</summary>
        internal static Func<bool>? SwitchOffOverride { get; set; }

        /// <summary>Waits <see cref="SettleDelay"/>, then switches the screens off. Returns false when Windows refused.</summary>
        public static async Task<bool> TurnOffAfterSettleAsync()
        {
            await Task.Delay(SettleDelay).ConfigureAwait(false);
            return TurnOff();
        }

        public static bool TurnOff()
        {
            if (SwitchOffOverride is { } fake) return fake();
            try
            {
                // Posted, not sent: a broadcast SendMessage would wait on every window, including hung ones.
                bool ok = PostMessage(HwndBroadcast, WM_SYSCOMMAND, (IntPtr)SC_MONITORPOWER, (IntPtr)MonitorOff);
                if (!ok) AppLogger.Log($"Screen off failed: Win32 error {Marshal.GetLastWin32Error()}");
                return ok;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Screen off failed: {ex.Message}");
                return false;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
