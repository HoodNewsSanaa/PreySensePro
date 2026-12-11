using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PreySense.Mode;

/// <summary>Windows' "Transparency effects" (Settings → Personalization → Colors) for the signed-in user.</summary>
public static class TransparencyEffects
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string Value = "EnableTransparency";

    /// <summary>True when on, false when off, null when Windows hasn't stored a choice.</summary>
    public static bool? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return key?.GetValue(Value) is int value ? value != 0 : null;
    }

    /// <summary>Switches it and tells open windows (the taskbar and Start among them) to redraw.</summary>
    public static bool Write(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            key.SetValue(Value, on ? 1 : 0, RegistryValueKind.DWord);
            SendMessageTimeout(HwndBroadcast, WmSettingChange, 0, "ImmersiveColorSet", AbortIfHung, 2000, out _);
            return true;
        }
        catch { return false; }
    }

    private static readonly nint HwndBroadcast = 0xFFFF;
    private const uint WmSettingChange = 0x001A;
    private const uint AbortIfHung = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeout(nint hwnd, uint message, nint wParam, string lParam, uint flags,
        uint timeoutMs, out nint result);
}
