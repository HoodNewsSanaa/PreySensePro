using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PreySense.Frontend.Views
{
    /// <summary>
    /// Fork: covers every screen with pure black until the next key, touchpad or mouse input. On an OLED panel
    /// black pixels are off, so this saves power and avoids burn-in like switching the screen off, but without
    /// the side effect of switching it off for real: on Modern Standby laptops a display-off request makes
    /// Windows enter standby and ask for sign-in on wake. Here apps, downloads and audio keep running.
    /// </summary>
    internal sealed class ScreenBlackoutWindow : Window
    {
        /// <summary>The key press that asked for the blackout is still settling; any input before this would end it at once.</summary>
        internal static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan InputPollInterval = TimeSpan.FromMilliseconds(100);

        private static ScreenBlackoutWindow? _current;
        private readonly DispatcherTimer _inputWatch;
        private uint _inputTickAtShow;

        private ScreenBlackoutWindow()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = true;
            Topmost = true;
            Background = Brushes.Black;
            Cursor = Cursors.None;
            Title = "PreySense screen off";
            _inputWatch = new DispatcherTimer(DispatcherPriority.Input) { Interval = InputPollInterval };
            _inputWatch.Tick += (_, _) => { if (InputSinceShow()) Close(); };
            SourceInitialized += (_, _) => CoverAllScreens();
            Closed += (_, _) => { _inputWatch.Stop(); if (_current == this) _current = null; };
        }

        /// <summary>Shows the blackout after <see cref="SettleDelay"/>. Must be called on the UI thread.</summary>
        internal static void ShowAfterSettle()
        {
            var timer = new DispatcherTimer { Interval = SettleDelay };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    if (_current != null) return;
                    _current = new ScreenBlackoutWindow();
                    _current.Show();
                    _current.Activate();
                    _current._inputTickAtShow = LastInputTick();
                    _current._inputWatch.Start();
                }
                catch (Exception ex)
                {
                    PreySense.AppLogger.Error($"Screen blackout failed: {ex.Message}");
                    _current = null;
                }
            };
            timer.Start();
        }

        /// <summary>
        /// Any input anywhere ends the blackout, also when another window kept the keyboard focus, so it can never
        /// leave the user typing blind. Windows tracks the last input time for the whole session.
        /// </summary>
        private bool InputSinceShow() => LastInputTick() != _inputTickAtShow;

        private void CoverAllScreens()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            // Square, borderless edges: no DWM rounding or outline on the black surface.
            int squareCorners = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref squareCorners, sizeof(int));
            int noBorder = unchecked((int)0xFFFFFFFE);
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref noBorder, sizeof(int));
            // Physical pixels across every monitor, whatever their DPI.
            int x = GetSystemMetrics(SmXVirtualScreen), y = GetSystemMetrics(SmYVirtualScreen);
            int w = GetSystemMetrics(SmCxVirtualScreen), h = GetSystemMetrics(SmCyVirtualScreen);
            _ = SetWindowPos(hwnd, HwndTopmost, x, y, w, h, SwpShowWindow);
        }

        private static uint LastInputTick()
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            return GetLastInputInfo(ref info) ? info.dwTime : 0;
        }

        private const int SmXVirtualScreen = 76, SmYVirtualScreen = 77, SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;
        private const int DwmwaWindowCornerPreference = 33, DwmwaBorderColor = 34;
        private const uint SwpShowWindow = 0x0040;
        private static readonly IntPtr HwndTopmost = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
