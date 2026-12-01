using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PreySense.Frontend.Views
{
    /// <summary>
    /// Fork: covers every screen with pure black until the next key press, click, scroll or real mouse movement. On an
    /// OLED panel black pixels are off, so this saves power and avoids burn-in like switching the screen off, but
    /// without the side effect of switching it off for real: on Modern Standby laptops a display-off request makes
    /// Windows enter standby and ask for sign-in on wake. Here apps, downloads and audio keep running.
    /// </summary>
    internal sealed class ScreenBlackoutWindow : Window
    {
        /// <summary>
        /// Fork: how far the pointer must travel (physical pixels, added up) before it ends the black screen, so a
        /// nudged desk or a resting finger on the touchpad doesn't. Clicks, scrolls and key presses end it at once.
        /// </summary>
        internal const int MouseWakeDistance = 12;

        /// <summary>Fork: the Predator key's scan code. It's still held when the black screen appears, so its own
        /// repeats and release are ignored until it has been let go once; after that it wakes like any key.</summary>
        private const uint PredatorScanCode = 0x75;

        /// <summary>If the input hooks can't be set, Windows' last-input time is watched instead (after this settle).</summary>
        private static readonly TimeSpan FallbackSettleDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan InputPollInterval = TimeSpan.FromMilliseconds(100);

        private static ScreenBlackoutWindow? _current;
        private readonly DispatcherTimer _inputWatch;
        private uint _inputTickAtShow;
        private bool _closing;

        private readonly HookProc _keyboardProc, _mouseProc;
        private IntPtr _keyboardHook, _mouseHook;
        private bool _predatorReleased;
        private bool _hasLastPoint;
        private int _lastX, _lastY;
        private long _travelled;

        private ScreenBlackoutWindow()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = true;
            Topmost = true;
            Background = Brushes.Black;
            Cursor = Cursors.None;
            Title = "PreySense Pro screen off";
            _keyboardProc = KeyboardCallback;
            _mouseProc = MouseCallback;
            _inputWatch = new DispatcherTimer(DispatcherPriority.Input) { Interval = InputPollInterval };
            _inputWatch.Tick += (_, _) => { if (LastInputTick() != _inputTickAtShow) Wake(); };
            SourceInitialized += (_, _) => CoverAllScreens();
            Closed += (_, _) =>
            {
                _inputWatch.Stop();
                RemoveHooks();
                ReleaseKeepAwake();
                if (_current == this) _current = null;
            };
        }

        private DispatcherTimer? _keepAwakeTimer;
        private bool _keepingAwake;

        /// <summary>
        /// Fork: keeps the laptop and its (black) screen from sleeping for the chosen minutes. On a Modern Standby
        /// laptop the screen turning off for idleness is what sends it to standby, so the display is kept on too.
        /// Afterwards, or as soon as the black screen ends, Windows' own timers apply again.
        /// </summary>
        private void KeepAwakeFor(int minutes)
        {
            if (minutes <= 0) return;
            if (SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired) == 0)
            {
                PreySense.AppLogger.Error("Screen blackout: keep-awake request failed.");
                return;
            }
            _keepingAwake = true;
            _keepAwakeTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(Math.Min(minutes, 60)) };
            _keepAwakeTimer.Tick += (_, _) => ReleaseKeepAwake();
            _keepAwakeTimer.Start();
        }

        private void ReleaseKeepAwake()
        {
            _keepAwakeTimer?.Stop();
            _keepAwakeTimer = null;
            if (!_keepingAwake) return;
            _keepingAwake = false;
            SetThreadExecutionState(EsContinuous);
        }

        /// <summary>
        /// Shows the black screen right away, while the Predator key may still be held (its release doesn't end it).
        /// Must be called on the UI thread.
        /// </summary>
        /// <param name="keepAwakeMinutes">Keep the laptop awake this long while it's shown (0 = Windows decides).</param>
        internal static void ShowNow(int keepAwakeMinutes = 0)
        {
            try
            {
                if (_current != null) return;
                var window = new ScreenBlackoutWindow();
                _current = window;
                window.Show();
                window.Activate();
                if (!window.InstallHooks())
                {
                    // No hooks: any input ends it, once the key press that asked for it has settled.
                    var settle = new DispatcherTimer { Interval = FallbackSettleDelay };
                    settle.Tick += (_, _) =>
                    {
                        settle.Stop();
                        if (window._closing) return;
                        window._inputTickAtShow = LastInputTick();
                        window._inputWatch.Start();
                    };
                    settle.Start();
                }
                window.KeepAwakeFor(keepAwakeMinutes);
            }
            catch (Exception ex)
            {
                PreySense.AppLogger.Error($"Screen blackout failed: {ex.Message}");
                _current = null;
            }
        }

        private void Wake()
        {
            if (_closing) return;
            _closing = true;
            Dispatcher.BeginInvoke(Close);
        }

        /// <summary>
        /// Low-level hooks see input anywhere, also when another window kept the keyboard focus, so the black screen
        /// can never leave the user typing blind.
        /// </summary>
        private bool InstallHooks()
        {
            IntPtr module = GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName);
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
            if (_keyboardHook == IntPtr.Zero) _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, IntPtr.Zero, 0);
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
            if (_mouseHook == IntPtr.Zero) _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, IntPtr.Zero, 0);
            if (_keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero) return true;
            PreySense.AppLogger.Error("Screen blackout: input hooks unavailable; any input will end it.");
            RemoveHooks();
            return false;
        }

        private void RemoveHooks()
        {
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        }

        private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int message = wParam.ToInt32();
                uint scanCode = (uint)Marshal.ReadInt32(lParam, 4);
                bool down = message is WmKeyDown or WmSysKeyDown;
                if (scanCode == PredatorScanCode && !_predatorReleased)
                {
                    if (!down) _predatorReleased = true; // the press that asked for the black screen is over
                }
                else if (down)
                {
                    Wake(); // any key press; releases of keys held from before don't count
                }
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int message = wParam.ToInt32();
                if (message == WmMouseMove)
                {
                    int x = Marshal.ReadInt32(lParam, 0), y = Marshal.ReadInt32(lParam, 4);
                    if (_hasLastPoint && IsRealMouseMovement(ref _travelled, _lastX, _lastY, x, y)) Wake();
                    _lastX = x;
                    _lastY = y;
                    _hasLastPoint = true;
                }
                else
                {
                    Wake(); // clicks and scrolls
                }
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        /// <summary>Adds one pointer step to the distance travelled; true once it passes <see cref="MouseWakeDistance"/>.</summary>
        internal static bool IsRealMouseMovement(ref long travelled, int fromX, int fromY, int toX, int toY)
        {
            travelled += Math.Abs(toX - fromX) + Math.Abs(toY - fromY);
            return travelled > MouseWakeDistance;
        }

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

        private const int WhKeyboardLl = 13, WhMouseLl = 14;
        private const int WmKeyDown = 0x0100, WmSysKeyDown = 0x0104, WmMouseMove = 0x0200;
        private const int SmXVirtualScreen = 76, SmYVirtualScreen = 77, SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;
        private const int DwmwaWindowCornerPreference = 33, DwmwaBorderColor = 34;
        private const uint SwpShowWindow = 0x0040;
        private static readonly IntPtr HwndTopmost = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;
        [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
