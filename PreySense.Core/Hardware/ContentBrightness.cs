using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PreySense.Helpers;

/// <summary>
/// Fork: Windows' "Change brightness based on content" (Settings → Display → Brightness). On this laptop's OLED panel
/// it dims the corners and edges. The panel keeps the last state Windows sent, and after a GPU or power-mode switch
/// it can stay dimmed while plugged in with the setting on "On battery only"; only choosing an option in Settings
/// again cleared it. This chooses another option and then the user's own again, through the same code the Settings
/// page uses (so it applies at once, needs no admin rights, and the user's choice is kept), and the panel gets the
/// right state for the power source again.
/// </summary>
public static class ContentBrightness
{
    private const string SettingId = "SystemSettings_Display_CABCOptions";
    private static readonly object Gate = new();
    private static int _pending;

    /// <summary>
    /// The option to pass through on the way back to the user's own: the first one (Off), or the second when Off is
    /// the user's choice; -1 when there is no other option.
    /// </summary>
    internal static int OtherOptionIndex(int count, int currentIndex) =>
        count < 2 ? -1 : currentIndex == 0 ? 1 : 0;

    /// <summary>Re-sends the setting a moment later (several calls close together are sent once).</summary>
    public static void ReapplySoon(string reason, int delayMs = 2000)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        var thread = new Thread(() =>
        {
            try
            {
                Thread.Sleep(delayMs);
                Interlocked.Exchange(ref _pending, 0);
                Reapply(reason);
            }
            catch (Exception ex) { AppLogger.Error("[Content brightness] " + ex.Message); }
        }) { IsBackground = true, Name = "Content brightness" };
        thread.Start();
    }

    /// <summary>Chooses another option and then the user's own again. False when the setting isn't offered now.</summary>
    public static bool Reapply(string reason)
    {
        lock (Gate)
        {
            if (RoInitialize(1) is int init && init < 0 && init != RpcEChangedMode) return false; // multithreaded
            IntPtr module = LoadLibraryExW("SettingsHandlers_PCDisplay.dll", IntPtr.Zero, LoadLibrarySearchSystem32);
            if (module == IntPtr.Zero) return false;
            IntPtr proc = GetProcAddress(module, "GetSetting");
            if (proc == IntPtr.Zero) return false;
            var getSetting = Marshal.GetDelegateForFunctionPointer<GetSettingFn>(proc);
            IntPtr item = IntPtr.Zero, current = IntPtr.Zero, options = IntPtr.Zero, vector = IntPtr.Zero, other = IntPtr.Zero;
            try
            {
                using (var id = new HString(SettingId))
                    if (getSetting(id.Handle, out item) < 0 || item == IntPtr.Zero) return false;
                // ISettingItem: get_IsApplicable (slot 10): false while the RTX drives the screen.
                if (Slot<GetBool>(item, 10)(item, out byte applicable) < 0 || applicable == 0) return false;
                using (var value = new HString("Value"))
                    if (Slot<GetObj>(item, 13)(item, value.Handle, out current) < 0 || current == IntPtr.Zero) return false;
                using (var possible = new HString("PossibleValues"))
                    if (Slot<GetObj>(item, 13)(item, possible.Handle, out options) < 0 || options == IntPtr.Zero) return false;
                if (Marshal.QueryInterface(options, in IVectorOfObject, out vector) < 0) return false;
                if (Slot<GetUInt>(vector, 7)(vector, out uint count) < 0) return false; // get_Size
                string? currentText = StringOf(current);
                int currentIndex = -1;
                for (uint i = 0; i < count && currentIndex < 0; i++)
                {
                    if (Slot<GetAt>(vector, 6)(vector, i, out IntPtr option) < 0) continue;
                    try { if (StringOf(option) == currentText) currentIndex = (int)i; }
                    finally { Marshal.Release(option); }
                }
                int otherIndex = OtherOptionIndex((int)count, currentIndex);
                if (currentIndex < 0 || otherIndex < 0) return false;
                if (Slot<GetAt>(vector, 6)(vector, (uint)otherIndex, out other) < 0) return false;
                using (var value = new HString("Value"))
                {
                    if (Slot<SetObj>(item, 14)(item, value.Handle, other) < 0) return false;
                    Thread.Sleep(300);
                    int hr = Slot<SetObj>(item, 14)(item, value.Handle, current);
                    if (hr < 0)
                    {
                        AppLogger.Error($"[Content brightness] Could not put \"{currentText}\" back (0x{hr:X8}).");
                        return false;
                    }
                }
                AppLogger.Log($"[Content brightness] {reason}: \"{currentText}\" sent to the screen again.");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Content brightness] " + ex.Message);
                return false;
            }
            finally
            {
                foreach (IntPtr p in new[] { other, vector, options, current, item })
                    if (p != IntPtr.Zero) Marshal.Release(p);
            }
        }
    }

    /// <summary>The text of a boxed string (IPropertyValue of type String), else null.</summary>
    private static string? StringOf(IntPtr inspectable)
    {
        if (Marshal.QueryInterface(inspectable, in IPropertyValue, out IntPtr value) < 0) return null;
        try
        {
            if (Slot<GetUInt>(value, 6)(value, out uint type) < 0 || type != 12) return null; // PropertyType.String
            if (Slot<GetHString>(value, 19)(value, out IntPtr handle) < 0) return null;    // GetString
            try { return HString.Text(handle); }
            finally { WindowsDeleteString(handle); }
        }
        finally { Marshal.Release(value); }
    }

    private static T Slot<T>(IntPtr obj, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size));

    private sealed class HString : IDisposable
    {
        public readonly IntPtr Handle;
        public HString(string text) => Marshal.ThrowExceptionForHR(WindowsCreateString(text, (uint)text.Length, out Handle));
        public void Dispose() => WindowsDeleteString(Handle);
        public static string Text(IntPtr handle) =>
            handle == IntPtr.Zero ? "" : Marshal.PtrToStringUni(WindowsGetStringRawBuffer(handle, out uint length), (int)length);
    }

    private static readonly Guid IPropertyValue = new("4BD682DD-7554-40E9-9A9B-82654EDE7E62");
    private static readonly Guid IVectorOfObject = new("B32BDCA4-5E52-5B27-BC5D-D66A1A268C2A"); // IVector<Object>
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const uint LoadLibrarySearchSystem32 = 0x800;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSettingFn(IntPtr id, out IntPtr item);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBool(IntPtr self, out byte value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetUInt(IntPtr self, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetHString(IntPtr self, out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetObj(IntPtr self, IntPtr name, out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetObj(IntPtr self, IntPtr name, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAt(IntPtr self, uint index, out IntPtr value);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("combase.dll")] private static extern int RoInitialize(int type);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, uint length, out IntPtr handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr handle);
    [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr handle, out uint length);
}
