using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PreySense.Helpers;

namespace PreySense.Rgb
{
    /// <summary>Windows Settings → Personalization → Dynamic Lighting effect (HKCU\Software\Microsoft\Lighting\EffectType).</summary>
    public enum WindowsLightingEffect
    {
        Solid = 0,
        Breathing = 1,
        Rainbow = 2,
        Wave = 4,
        Wheel = 5,
        Gradient = 6
    }

    /// <summary>The user's global Dynamic Lighting choices, as Settings stores them.</summary>
    public sealed record WindowsDynamicLightingState(
        bool Enabled, WindowsLightingEffect Effect, Color Color, Color Color2, int Brightness, int Speed)
    {
        /// <summary>
        /// The keyboard has no HID LampArray interface, so Windows cannot drive it directly.
        /// These are the global Settings values PreySense mirrors onto the keyboard.
        /// </summary>
        public static WindowsDynamicLightingState Read()
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsDynamicLightingWatcher.LightingKeyPath);
            if (key == null)
                return new(false, WindowsLightingEffect.Solid, Color.White, Color.White, 100, 5);

            bool enabled = ReadInt(key, "AmbientLightingEnabled", 1) != 0;
            int effectValue = ReadInt(key, "EffectType", 0);
            var effect = Enum.IsDefined(typeof(WindowsLightingEffect), effectValue)
                ? (WindowsLightingEffect)effectValue : WindowsLightingEffect.Solid;
            bool useAccent = ReadInt(key, "UseSystemAccentColor", 1) != 0;
            Color color = useAccent && TryReadAccentColor(out var accent)
                ? accent : FromAbgr(ReadInt(key, "Color", unchecked((int)0xFFD47800)));
            Color color2 = FromAbgr(ReadInt(key, "Color2", unchecked((int)0xFFFFFFFF)));
            int brightness = Math.Clamp(ReadInt(key, "Brightness", 100), 0, 100);
            int speed = Math.Clamp(ReadInt(key, "Speed", 5), 1, 10);
            return new(enabled, effect, color, color2, brightness, speed);
        }

        /// <summary>
        /// Fork: sets the brightness Settings stores (0–100). Settings greys its Dynamic Lighting page out on this laptop
        /// (no LampArray device), so the keyboard's Fn keys change it instead.
        /// </summary>
        public static bool TryWriteBrightness(int brightness) => TryWrite("Brightness", Math.Clamp(brightness, 0, 100));

        /// <summary>
        /// Fork: writes one of the values Settings stores for Dynamic Lighting (EffectType, Color, Color2,
        /// UseSystemAccentColor, Brightness, Speed), for PreySense's own Dynamic Lighting controls.
        /// </summary>
        public static bool TryWrite(string name, int value)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(WindowsDynamicLightingWatcher.LightingKeyPath, writable: true);
                key.SetValue(name, value, RegistryValueKind.DWord);
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"[Lighting] Could not set the Dynamic Lighting {name}: " + ex.Message);
                return false;
            }
        }

        /// <summary>Fork: one stored value as Settings saved it (no accent color substituted), or the fallback.</summary>
        public static int ReadStored(string name, int fallback)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(WindowsDynamicLightingWatcher.LightingKeyPath);
                return key is null ? fallback : ReadInt(key, name, fallback);
            }
            catch { return fallback; }
        }

        /// <summary>Fork: a color in the 0xAABBGGRR form Settings stores (fully opaque).</summary>
        public static int ToAbgr(Color color) =>
            unchecked((int)(0xFF000000u | ((uint)color.B << 16) | ((uint)color.G << 8) | color.R));

        /// <summary>Settings stores colors as 0xAABBGGRR, like the DWM accent.</summary>
        public static Color FromAbgr(int abgr)
        {
            uint v = unchecked((uint)abgr);
            return Color.FromArgb((int)(v & 0xFF), (int)((v >> 8) & 0xFF), (int)((v >> 16) & 0xFF));
        }

        private static bool TryReadAccentColor(out Color color)
        {
            color = default;
            try
            {
                using var dwm = Registry.CurrentUser.OpenSubKey(WindowsDynamicLightingWatcher.AccentKeyPath);
                if (dwm?.GetValue("AccentColor") is int abgr)
                {
                    color = FromAbgr(abgr);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static int ReadInt(RegistryKey key, string name, int fallback) =>
            key.GetValue(name) is int value ? value : fallback;

        /// <summary>Four left-to-right zone colors for a two-color gradient.</summary>
        public Color[] GradientZones()
        {
            var zones = new Color[4];
            for (int i = 0; i < 4; i++)
            {
                double t = i / 3.0;
                zones[i] = Color.FromArgb(
                    (int)Math.Round(Color.R + (Color2.R - Color.R) * t),
                    (int)Math.Round(Color.G + (Color2.G - Color.G) * t),
                    (int)Math.Round(Color.B + (Color2.B - Color.B) * t));
            }
            return zones;
        }
    }

    /// <summary>Raises <see cref="Changed"/> when Dynamic Lighting or the accent color changes.</summary>
    public sealed class WindowsDynamicLightingWatcher : IDisposable
    {
        internal const string LightingKeyPath = @"Software\Microsoft\Lighting";
        internal const string AccentKeyPath = @"Software\Microsoft\Windows\DWM";
        private const int RegNotifyName = 0x1, RegNotifyLastSet = 0x4;

        private readonly ManualResetEvent _stop = new(false);
        private Thread? _thread;
        public event Action? Changed;

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "Windows Dynamic Lighting watcher" };
            _thread.Start();
        }

        private void Run()
        {
            using var lightingChanged = new AutoResetEvent(false);
            using var accentChanged = new AutoResetEvent(false);
            RegistryKey? lighting = null, accent = null;
            try
            {
                while (true)
                {
                    // Notifications are one-shot and belong to this thread; re-arm after each.
                    lighting ??= Registry.CurrentUser.OpenSubKey(LightingKeyPath);
                    accent ??= Registry.CurrentUser.OpenSubKey(AccentKeyPath);
                    Arm(lighting, lightingChanged);
                    Arm(accent, accentChanged);

                    // A missing Lighting key (Dynamic Lighting never opened) is re-checked periodically.
                    int timeout = lighting == null ? 5000 : Timeout.Infinite;
                    int signaled = WaitHandle.WaitAny(new WaitHandle[] { _stop, lightingChanged, accentChanged }, timeout);
                    if (signaled == 0) return;
                    if (signaled == WaitHandle.WaitTimeout)
                    {
                        if (Registry.CurrentUser.OpenSubKey(LightingKeyPath) is not { } appeared) continue;
                        appeared.Dispose();
                    }
                    // Settings writes several values per change; coalesce them.
                    if (_stop.WaitOne(200)) return;
                    try { Changed?.Invoke(); }
                    catch (Exception ex) { AppLogger.Log($"Dynamic Lighting change handler failed: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Dynamic Lighting watcher stopped: {ex.Message}");
            }
            finally
            {
                lighting?.Dispose();
                accent?.Dispose();
            }
        }

        private static void Arm(RegistryKey? key, AutoResetEvent signal)
        {
            if (key == null) return;
            int result = RegNotifyChangeKeyValue(key.Handle, true, RegNotifyName | RegNotifyLastSet,
                signal.SafeWaitHandle, true);
            if (result != 0) AppLogger.Log($"Dynamic Lighting watcher: RegNotifyChangeKeyValue failed ({result}).");
        }

        public void Dispose()
        {
            _stop.Set();
            _thread?.Join(1000);
            _thread = null;
            _stop.Dispose();
        }

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool watchSubtree,
            int notifyFilter, SafeWaitHandle hEvent, bool asynchronous);
    }
}
