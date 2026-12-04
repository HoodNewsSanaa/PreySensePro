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
        RefreshWindowsLightingControls();
    }

    // Fork: Dynamic Lighting's own controls in PreySense. Windows greys its Dynamic Lighting page out on this laptop
    // (the keyboard isn't a LampArray device Windows can drive), so these write the same values Settings would; the
    // watcher then applies them to the keyboard and lid logo.

    /// <summary>The effects in the order the Effect list shows them.</summary>
    internal static readonly WindowsLightingEffect[] WindowsLightingEffects =
    {
        WindowsLightingEffect.Solid, WindowsLightingEffect.Breathing, WindowsLightingEffect.Rainbow,
        WindowsLightingEffect.Wave, WindowsLightingEffect.Wheel, WindowsLightingEffect.Gradient,
    };

    internal static int WindowsLightingEffectIndex(int effectType)
    {
        int index = Array.IndexOf(WindowsLightingEffects, (WindowsLightingEffect)effectType);
        return index < 0 ? 0 : index;
    }

    /// <summary>Effects drawn in colors of their own (Rainbow, Wave, Wheel) take no color.</summary>
    internal static bool WindowsLightingEffectUsesColor(WindowsLightingEffect effect) =>
        effect is WindowsLightingEffect.Solid or WindowsLightingEffect.Breathing or WindowsLightingEffect.Gradient;

    internal static bool WindowsLightingEffectMoves(WindowsLightingEffect effect) =>
        effect is not (WindowsLightingEffect.Solid or WindowsLightingEffect.Gradient);

    private int _windowsLightingEffectIndex;
    private bool _windowsLightingUseAccent = true;
    private string _windowsLightingColorHex = "#0078D4";
    private string _windowsLightingColor2Hex = "#FFFFFF";
    private int _windowsLightingBrightness = 100;
    private int _windowsLightingSpeed = 5;
    private bool _refreshingWindowsLighting;

    private WindowsLightingEffect SelectedWindowsLightingEffect => WindowsLightingEffects[_windowsLightingEffectIndex];

    public int WindowsLightingEffectSelectedIndex
    {
        get => _windowsLightingEffectIndex;
        set
        {
            int index = Math.Clamp(value, 0, WindowsLightingEffects.Length - 1);
            if (!SetProperty(ref _windowsLightingEffectIndex, index)) return;
            OnWindowsLightingEffectChanged();
            if (!_refreshingWindowsLighting)
                WindowsDynamicLightingState.TryWrite("EffectType", (int)WindowsLightingEffects[index]);
        }
    }

    public bool WindowsLightingUseAccentColor
    {
        get => _windowsLightingUseAccent;
        set
        {
            if (!SetProperty(ref _windowsLightingUseAccent, value)) return;
            OnPropertyChanged(nameof(ShowWindowsLightingColor));
            if (!_refreshingWindowsLighting) WindowsDynamicLightingState.TryWrite("UseSystemAccentColor", value ? 1 : 0);
        }
    }

    public string WindowsLightingColorHex
    {
        get => _windowsLightingColorHex;
        set => SetWindowsLightingColor(ref _windowsLightingColorHex, value, "Color");
    }

    public string WindowsLightingColor2Hex
    {
        get => _windowsLightingColor2Hex;
        set => SetWindowsLightingColor(ref _windowsLightingColor2Hex, value, "Color2");
    }

    public int WindowsLightingBrightness
    {
        get => _windowsLightingBrightness;
        set
        {
            if (!SetProperty(ref _windowsLightingBrightness, Math.Clamp(value, 0, 100))) return;
            if (!_refreshingWindowsLighting) WindowsDynamicLightingState.TryWriteBrightness(_windowsLightingBrightness);
        }
    }

    public int WindowsLightingSpeed
    {
        get => _windowsLightingSpeed;
        set
        {
            if (!SetProperty(ref _windowsLightingSpeed, Math.Clamp(value, 1, 10))) return;
            if (!_refreshingWindowsLighting) WindowsDynamicLightingState.TryWrite("Speed", _windowsLightingSpeed);
        }
    }

    /// <summary>The color picker: for effects drawn in a chosen color, unless the Windows accent color is used.</summary>
    public bool ShowWindowsLightingColor => WindowsLightingEffectUsesColor(SelectedWindowsLightingEffect) && !_windowsLightingUseAccent;
    public bool ShowWindowsLightingAccentSwitch => WindowsLightingEffectUsesColor(SelectedWindowsLightingEffect);
    public bool ShowWindowsLightingColor2 => SelectedWindowsLightingEffect == WindowsLightingEffect.Gradient;
    public bool ShowWindowsLightingSpeed => WindowsLightingEffectMoves(SelectedWindowsLightingEffect);

    private void OnWindowsLightingEffectChanged()
    {
        OnPropertyChanged(nameof(ShowWindowsLightingColor));
        OnPropertyChanged(nameof(ShowWindowsLightingAccentSwitch));
        OnPropertyChanged(nameof(ShowWindowsLightingColor2));
        OnPropertyChanged(nameof(ShowWindowsLightingSpeed));
    }

    private void SetWindowsLightingColor(ref string field, string? value, string registryName,
        [System.Runtime.CompilerServices.CallerMemberName] string? property = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        System.Drawing.Color color;
        try { color = System.Drawing.ColorTranslator.FromHtml(value.StartsWith('#') ? value : "#" + value); }
        catch { return; }
        string hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        if (string.Equals(field, hex, StringComparison.OrdinalIgnoreCase)) return;
        field = hex;
        OnPropertyChanged(property);
        if (!_refreshingWindowsLighting) WindowsDynamicLightingState.TryWrite(registryName, WindowsDynamicLightingState.ToAbgr(color));
    }

    /// <summary>Reads the stored Dynamic Lighting values into the controls (at start and whenever they change).</summary>
    private void RefreshWindowsLightingControls()
    {
        _refreshingWindowsLighting = true;
        try
        {
            WindowsLightingEffectSelectedIndex = WindowsLightingEffectIndex(WindowsDynamicLightingState.ReadStored("EffectType", 0));
            WindowsLightingUseAccentColor = WindowsDynamicLightingState.ReadStored("UseSystemAccentColor", 1) != 0;
            var c1 = WindowsDynamicLightingState.FromAbgr(WindowsDynamicLightingState.ReadStored("Color", unchecked((int)0xFFD47800)));
            var c2 = WindowsDynamicLightingState.FromAbgr(WindowsDynamicLightingState.ReadStored("Color2", unchecked((int)0xFFFFFFFF)));
            WindowsLightingColorHex = $"#{c1.R:X2}{c1.G:X2}{c1.B:X2}";
            WindowsLightingColor2Hex = $"#{c2.R:X2}{c2.G:X2}{c2.B:X2}";
            WindowsLightingBrightness = WindowsDynamicLightingState.ReadStored("Brightness", 100);
            WindowsLightingSpeed = WindowsDynamicLightingState.ReadStored("Speed", 5);
        }
        catch (Exception ex) { AppLogger.Log("Reading Dynamic Lighting settings failed: " + ex.Message); }
        finally { _refreshingWindowsLighting = false; }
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
        {
            _ = QueueLighting(LightingWork.Keyboard | LightingWork.Cover);
            // Fork: keep PreySense's Dynamic Lighting controls showing the stored values (Fn brightness steps too).
            _dispatcher?.InvokeAsync(() => { if (!_disposed) RefreshWindowsLightingControls(); });
        }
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
