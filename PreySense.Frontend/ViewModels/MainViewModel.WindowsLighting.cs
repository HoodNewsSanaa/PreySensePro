using PreySense.Core.Configuration;
using PreySense.Rgb;

namespace PreySense.Frontend.ViewModels;

public partial class MainViewModel
{
    // Read by the lighting worker; written on the dispatcher.
    private volatile bool _followWindowsLighting;
    private WindowsDynamicLightingWatcher? _windowsLightingWatcher;

    /// <summary>
    /// Keyboard follows Windows Settings → Dynamic Lighting. The keyboard is not a HID LampArray,
    /// so Windows cannot drive it; PreySense mirrors the global Settings choice instead.
    /// </summary>
    public bool IsKeyboardFollowingWindowsLighting
    {
        get => _followWindowsLighting;
        set
        {
            if (_followWindowsLighting == value) return;
            _followWindowsLighting = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsLegacyKeyboardEditorShown));
            OnPropertyChanged(nameof(IsLegacyCoverEditorShown));
            UpdateWindowsLightingWatcher();
            try { ConfigurationService.Instance.Update(cfg => cfg.Lighting.FollowWindowsDynamicLighting = value); }
            catch (Exception ex) { AppLogger.Log($"Saving Dynamic Lighting preference failed: {ex.Message}"); }
            // Turning it off restores the PreySense editor's lighting.
            _ = QueueLighting(LightingWork.Keyboard | LightingWork.Cover);
        }
    }

    /// <summary>The switch sits on both the Keyboard and Logo tabs.</summary>
    public bool ShowWindowsLightingSwitch => IsLegacyKeyboardEditorVisible || IsLegacyCoverEditorVisible;
    /// <summary>The keyboard and logo editors are hidden while Windows controls them.</summary>
    public bool IsLegacyKeyboardEditorShown => IsLegacyKeyboardEditorVisible && !_followWindowsLighting;
    public bool IsLegacyCoverEditorShown => IsLegacyCoverEditorVisible && !_followWindowsLighting;

    private void LoadWindowsLightingPreference(PreySenseConfig? cfg)
    {
        _followWindowsLighting = cfg?.Lighting.FollowWindowsDynamicLighting == true;
        UpdateWindowsLightingWatcher();
    }

    private void UpdateWindowsLightingWatcher()
    {
        if (_followWindowsLighting && !_disposed)
        {
            if (_windowsLightingWatcher != null) return;
            _windowsLightingWatcher = new WindowsDynamicLightingWatcher();
            _windowsLightingWatcher.Changed += OnWindowsLightingChanged;
            _windowsLightingWatcher.Start();
        }
        else StopWindowsLightingWatcher();
    }

    private void StopWindowsLightingWatcher()
    {
        if (_windowsLightingWatcher == null) return;
        _windowsLightingWatcher.Changed -= OnWindowsLightingChanged;
        _windowsLightingWatcher.Dispose();
        _windowsLightingWatcher = null;
    }

    private void OnWindowsLightingChanged()
    {
        if (_followWindowsLighting && !_disposed)
            _ = QueueLighting(LightingWork.Keyboard | LightingWork.Cover);
    }

    /// <summary>
    /// The Windows Dynamic Lighting choice when PreySense follows it, or null when following is
    /// off or Dynamic Lighting is switched off in Windows (the PreySense editor applies instead).
    /// </summary>
    private WindowsDynamicLightingState? ReadFollowedWindowsLighting()
    {
        if (!_followWindowsLighting) return null;
        try
        {
            var state = WindowsDynamicLightingState.Read();
            return state.Enabled ? state : null;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Reading Dynamic Lighting settings failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>The lid logo only has Static, Breathing and Neon; moving effects map to Neon.</summary>
    private void ApplyWindowsLightingToCover(WindowsDynamicLightingState state)
    {
        int mode = state.Effect switch
        {
            WindowsLightingEffect.Breathing => 2,
            WindowsLightingEffect.Rainbow or WindowsLightingEffect.Wave or WindowsLightingEffect.Wheel => 3,
            _ => 1
        };
        bool on = state.Brightness > 0;
        // Settings speed 1–10 → logo speed 1–5.
        byte speed = (byte)Math.Clamp((state.Speed + 1) / 2, 1, 5);
        _hw.SetCoverLogoLighting(on ? mode : 0, state.Color, (byte)state.Brightness, speed, on);
    }

    private void ApplyWindowsLightingToKeyboard(WindowsDynamicLightingState state)
    {
        byte brightness = (byte)state.Brightness;
        byte speed = (byte)state.Speed; // Settings 1–10 matches the HID keyboard speed range.
        var c = state.Color;
        switch (state.Effect)
        {
            case WindowsLightingEffect.Breathing:
                _hw.SetRgbHardwareEffect(1, c.R, c.G, c.B, brightness, speed, 1);
                break;
            case WindowsLightingEffect.Rainbow:
                // Neon cycles every zone through the spectrum together.
                _hw.SetRgbHardwareEffect(2, c.R, c.G, c.B, brightness, speed, 1);
                break;
            case WindowsLightingEffect.Wave:
            case WindowsLightingEffect.Wheel:
                // The controller has no wheel; its rainbow wave is the closest moving effect.
                _hw.SetRgbHardwareEffect(3, c.R, c.G, c.B, brightness, speed, 1);
                break;
            case WindowsLightingEffect.Gradient:
                var z = state.GradientZones();
                _hw.SetRgbAllZones(z[0], z[1], z[2], z[3], brightness);
                break;
            default:
                _hw.SetRgbAllZones(c, c, c, c, brightness);
                break;
        }
    }
}
