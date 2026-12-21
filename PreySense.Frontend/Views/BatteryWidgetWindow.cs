using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PreySense.Battery;
using PreySense.Core.Configuration;
using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Helpers;

namespace PreySense.Frontend.Views;

/// <summary>
/// A small always-on-top battery readout: drain now and as a rolling average, percent and time left, what this
/// battery session has used since unplugging, CPU package power, whether the RTX is awake, and battery health.
/// Drag to move, double-click for more or less detail, right-click for options. Opened from Settings; it reopens
/// with PreySense when it was left open.
/// </summary>
public sealed class BatteryWidgetWindow : Window
{
    private const string NvidiaHardwareId = "VEN_10DE";
    private static readonly int[] AverageChoices = [30, 60, 300, 900, 1800];
    private static readonly double[] OpacityChoices = [1.0, 0.85, 0.7, 0.55];
    private static readonly Brush Text = Brushes.White;
    private static readonly Brush Dim = Frozen(Color.FromRgb(0xA8, 0xAE, 0xB8));
    private static readonly Brush Warm = Frozen(Color.FromRgb(0xFF, 0xB0, 0x40));
    private static readonly Brush Good = Frozen(Color.FromRgb(0x6C, 0xD4, 0x8A));
    private static readonly Brush Low = Frozen(Color.FromRgb(0xFF, 0x6B, 0x6B));

    private static BatteryWidgetWindow? _current;

    private enum RtxState { Unknown, Awake, Asleep, AsleepPowered, PoweredOff, Off }

    private readonly BatteryWidgetReader _battery = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Queue<(DateTime Time, double Watts)> _history = new();
    private double _historySum;
    private bool _reading;
    private int _gpuTick;
    private bool? _hasNvidia;
    private RtxState _rtx = RtxState.Unknown;
    private volatile float _cpuPowerWatts = float.NaN;
    private bool _closingForExit;

    private int _averageSeconds;
    private bool _showDetails;

    // Battery session: from unplugging (or from opening the widget on battery) until plugging in.
    private DateTime? _sessionStart;
    private double? _sessionStartWh;
    private double? _sessionStartPercent;
    private double _sessionPeakWatts;

    private readonly TextBlock _main = Line(16, FontWeights.SemiBold);
    private readonly TextBlock _percent = Line(13, FontWeights.Normal);
    private readonly TextBlock _session = Line(12, FontWeights.Normal);
    private readonly TextBlock _cpu = Line(12, FontWeights.Normal);
    private readonly TextBlock _gpu = Line(12, FontWeights.Normal);
    private readonly TextBlock _health = Line(11, FontWeights.Normal);

    /// <summary>Opens the widget, or closes it when it is already open; remembers which for the next start.</summary>
    public static void Toggle()
    {
        if (_current is { IsLoaded: true } open)
        {
            open.Close();
            return;
        }
        ShowWidget();
    }

    /// <summary>Opens the widget at startup when it was left open last time.</summary>
    public static void ShowIfRemembered()
    {
        if (Settings().WidgetOpen)
            ShowWidget();
    }

    /// <summary>Closes the widget as PreySense exits, keeping "open" remembered for the next start.</summary>
    public static void CloseForExit()
    {
        if (_current is { } open)
        {
            open._closingForExit = true;
            open.Close();
        }
    }

    private static void ShowWidget()
    {
        try
        {
            _current = new BatteryWidgetWindow();
            _current.Show();
            SaveSettings(b => b.WidgetOpen = true);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Battery widget failed to open: {ex.Message}");
        }
    }

    private BatteryWidgetWindow()
    {
        var settings = Settings();
        Title = LocalizationService.Get("Battery_Widget");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Opacity = Math.Clamp(settings.WidgetOpacity, 0.3, 1.0);
        _averageSeconds = AverageChoices.Contains(settings.WidgetAverageSeconds) ? settings.WidgetAverageSeconds : 300;
        _showDetails = settings.WidgetShowDetails;
        ToolTip = LocalizationService.Get("Battery_Widget_Tooltip");

        var panel = new StackPanel { Margin = new Thickness(12, 8, 14, 9), MinWidth = 190 };
        panel.Children.Add(_main);
        panel.Children.Add(_percent);
        panel.Children.Add(_session);
        panel.Children.Add(_cpu);
        panel.Children.Add(_gpu);
        panel.Children.Add(_health);
        Content = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = Frozen(Color.FromArgb(0xE6, 0x14, 0x15, 0x1A)),
            BorderBrush = Frozen(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = panel
        };
        _main.Text = LocalizationService.Get("Battery_Widget_Reading");
        _cpu.Visibility = Visibility.Collapsed;
        _gpu.Visibility = Visibility.Collapsed;
        ApplyDetailVisibility();

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount >= 2)
            {
                SetShowDetails(!_showDetails);
                return;
            }
            try { DragMove(); } catch (InvalidOperationException) { }
            SavePosition();
        };
        MouseRightButtonUp += (_, e) => { e.Handled = true; ShowMenu(); };

        SourceInitialized += (_, _) => HideFromAltTab();
        Loaded += (_, _) =>
        {
            PlaceOnScreen();
            TelemetryCoordinator.SnapshotAvailable += OnTelemetrySnapshot;
            TelemetryCoordinator.SetDemand(TelemetryDemand.BatteryWidget, true);
            Sample();
            _timer.Start();
        };
        _timer.Tick += (_, _) => Sample();
        // Something else (a full-screen app, the taskbar) can push the widget down: take the top spot back.
        Deactivated += (_, _) => { Topmost = false; Topmost = true; };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += (_, _) =>
        {
            _timer.Stop();
            TelemetryCoordinator.SnapshotAvailable -= OnTelemetrySnapshot;
            TelemetryCoordinator.SetDemand(TelemetryDemand.BatteryWidget, false);
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SavePosition();
            if (!_closingForExit)
                SaveSettings(b => b.WidgetOpen = false);
            _battery.Dispose();
            if (ReferenceEquals(_current, this))
                _current = null;
        };
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(PlaceOnScreen);

    private void OnTelemetrySnapshot(TelemetrySnapshot snapshot)
    {
        if (snapshot.IsValid && snapshot.CpuPkgPowerWatts is float watts && float.IsFinite(watts) && watts > 0f)
            _cpuPowerWatts = watts;
    }

    private static BatteryConfig Settings()
    {
        try { return ConfigurationService.Instance.GetCurrent().Battery; }
        catch { return new BatteryConfig(); }
    }

    private static void SaveSettings(Action<BatteryConfig> change)
    {
        try { ConfigurationService.Instance.Update(cfg => change(cfg.Battery)); }
        catch (Exception ex) { AppLogger.Error($"Battery widget could not save its settings: {ex.Message}"); }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static TextBlock Line(double size, FontWeight weight) => new()
    {
        FontSize = size,
        FontWeight = weight,
        Foreground = Text,
        Margin = new Thickness(0, 1, 0, 1),
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
    };

    private void SetShowDetails(bool show)
    {
        _showDetails = show;
        ApplyDetailVisibility();
        SaveSettings(b => b.WidgetShowDetails = show);
    }

    private void ApplyDetailVisibility()
    {
        var v = _showDetails ? Visibility.Visible : Visibility.Collapsed;
        _session.Visibility = v;
        _health.Visibility = v;
    }

    /// <summary>Puts the widget where it was last time, or top-right; pulls it back if that spot is now off-screen.</summary>
    private void PlaceOnScreen()
    {
        var settings = Settings();
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var area = SystemParameters.WorkArea;
        double left = settings.WidgetLeft ?? area.Right - ActualWidth - 16;
        double top = settings.WidgetTop ?? area.Top + 16;
        if (left < screen.Left || left + 40 > screen.Right || top < screen.Top || top + 20 > screen.Bottom)
        {
            left = area.Right - ActualWidth - 16;
            top = area.Top + 16;
        }
        Left = left;
        Top = top;
    }

    private void SavePosition()
    {
        double left = Left, top = Top;
        if (double.IsNaN(left) || double.IsNaN(top))
            return;
        SaveSettings(b => { b.WidgetLeft = left; b.WidgetTop = top; });
    }

    private void ShowMenu()
    {
        var menu = new ContextMenu { PlacementTarget = this };

        var average = new MenuItem { Header = LocalizationService.Get("Battery_Widget_Average_Over") };
        foreach (int seconds in AverageChoices)
        {
            int choice = seconds;
            var item = new MenuItem { Header = AverageLabel(choice), IsCheckable = true, IsChecked = choice == _averageSeconds };
            item.Click += (_, _) =>
            {
                _averageSeconds = choice;
                SaveSettings(b => b.WidgetAverageSeconds = choice);
                TrimHistory(DateTime.UtcNow);
            };
            average.Items.Add(item);
        }
        menu.Items.Add(average);

        var opacity = new MenuItem { Header = LocalizationService.Get("Battery_Widget_Opacity") };
        foreach (double value in OpacityChoices)
        {
            double choice = value;
            var item = new MenuItem
            {
                Header = $"{(choice * 100).ToString("0", CultureInfo.CurrentCulture)}%",
                IsCheckable = true,
                IsChecked = Math.Abs(choice - Opacity) < 0.01
            };
            item.Click += (_, _) =>
            {
                Opacity = choice;
                SaveSettings(b => b.WidgetOpacity = choice);
            };
            opacity.Items.Add(item);
        }
        menu.Items.Add(opacity);

        var details = new MenuItem { Header = LocalizationService.Get("Battery_Widget_Show_Details"), IsCheckable = true, IsChecked = _showDetails };
        details.Click += (_, _) => SetShowDetails(details.IsChecked);
        menu.Items.Add(details);

        var reset = new MenuItem { Header = LocalizationService.Get("Battery_Widget_Restart_Session"), IsEnabled = _sessionStart is not null };
        reset.Click += (_, _) => { _sessionStart = null; _history.Clear(); _historySum = 0; };
        menu.Items.Add(reset);

        menu.Items.Add(new Separator());
        var close = new MenuItem { Header = LocalizationService.Get("Close") };
        close.Click += (_, _) => Close();
        menu.Items.Add(close);
        menu.IsOpen = true;
    }

    private static string AverageLabel(int seconds) => seconds < 60
        ? LocalizationService.Format("Battery_Widget_Seconds", seconds)
        : LocalizationService.Format("Battery_Widget_Minutes", seconds / 60);

    private void TrimHistory(DateTime now)
    {
        var window = TimeSpan.FromSeconds(_averageSeconds);
        while (_history.Count > 0 && now - _history.Peek().Time > window)
            _historySum -= _history.Dequeue().Watts;
        if (_history.Count == 0) _historySum = 0;
    }

    private async void Sample()
    {
        if (_reading) return;
        _reading = true;
        try
        {
            // The RTX is read from Windows' own device records (CM_POWER_DATA, problem code), never from the
            // NVIDIA driver, so watching it doesn't wake it. Every 2 s is plenty.
            bool readGpu = _hasNvidia != false && _gpuTick++ % 2 == 0;
            var (battery, hasNvidia, rtx) = await Task.Run(() =>
            {
                var reading = _battery.Read();
                if (!readGpu)
                    return (reading, _hasNvidia, (RtxState?)null);
                bool present = _hasNvidia ?? DeviceHelper.HasSingleNvidiaDisplayAdapter();
                return (reading, (bool?)present, present ? ReadRtx() : (RtxState?)null);
            });
            _hasNvidia = hasNvidia;
            if (rtx is { } state) _rtx = state;
            Render(battery);
        }
        catch (Exception ex)
        {
            AppLogger.Debug(() => $"Battery widget sample failed: {ex.Message}");
        }
        finally { _reading = false; }
    }

    private static RtxState ReadRtx()
    {
        if (DeviceHelper.ReadNvidiaDisplayDisabled() == true)
            return RtxState.Off;
        // On laptops where PreySense can read the EC's own RTX power flag (without touching the RTX), asleep is
        // split into really powered off and asleep with its power still on.
        bool? ecPowered = Services.RtxPowerSensor.ReadPowered();
        var state = DeviceHelper.GetDisplayDevicePowerState(NvidiaHardwareId) switch
        {
            1 => RtxState.Awake,
            2 or 3 or 4 => RtxState.Asleep,
            _ => RtxState.Unknown
        };
        return (state, ecPowered) switch
        {
            (RtxState.Awake, _) => RtxState.Awake,
            (_, false) => RtxState.PoweredOff,
            (RtxState.Asleep, true) => RtxState.AsleepPowered,
            _ => state
        };
    }

    private void Render(BatteryWidgetReading? reading)
    {
        var c = CultureInfo.CurrentCulture;

        // CPU package power comes from the shared demand-driven telemetry snapshot.
        float cpuWatts = _cpuPowerWatts;
        bool cpuAvailable = float.IsFinite(cpuWatts) && cpuWatts > 0f;
        _cpu.Visibility = Visibility.Visible;
        _cpu.Text = LocalizationService.Format("Battery_Widget_Cpu",
            cpuAvailable ? $"{cpuWatts.ToString("0.0", c)} W" : "—");
        _cpu.Foreground = cpuAvailable ? Text : Dim;

        if (reading is not { } r)
        {
            _main.Text = LocalizationService.Get("Battery_Widget_No_Battery");
            _main.Foreground = Dim;
            return;
        }

        DateTime now = DateTime.UtcNow;
        double drain = r.RateWatts is < 0 and double rate ? -rate : 0;
        bool onBattery = !r.OnAc && drain > 0.05;

        if (onBattery)
        {
            _history.Enqueue((now, drain));
            _historySum += drain;
            if (_sessionStart is null)
            {
                _sessionStart = DateTime.Now;
                _sessionStartWh = r.RemainingWh;
                _sessionStartPercent = r.Percent;
                _sessionPeakWatts = 0;
            }
            _sessionPeakWatts = Math.Max(_sessionPeakWatts, drain);
        }
        else if (r.OnAc)
        {
            _history.Clear();
            _historySum = 0;
            _sessionStart = null;
        }
        TrimHistory(now);
        double? average = _history.Count > 0 ? _historySum / _history.Count : null;

        // Line 1: power.
        if (onBattery)
        {
            _main.Text = LocalizationService.Format("Battery_Widget_Now_Avg", drain.ToString("0.0", c), (average ?? drain).ToString("0.0", c));
            _main.Foreground = Text;
        }
        else if (r.RateWatts is > 0.05 and double charge)
        {
            _main.Text = LocalizationService.Format("Battery_Widget_Charging", charge.ToString("0.0", c));
            _main.Foreground = Good;
        }
        else
        {
            _main.Text = LocalizationService.Get(r.OnAc ? "Battery_Widget_Plugged_In" : "Battery_Widget_Idle");
            _main.Foreground = Text;
        }

        // Line 2: percent and time.
        string percent = r.Percent is double p ? $"{p.ToString("0", c)}%" : "—";
        string time = string.Empty;
        if (onBattery && r.RemainingWh is > 0 and double wh && average is > 0.5 and double avg)
            time = " · " + LocalizationService.Format("Battery_Widget_Time_Left", FormatHours(wh / avg), AverageLabel(_averageSeconds));
        else if (r.RateWatts is > 0.5 and double inW && r.RemainingWh is double have && r.FullWh is double full && full > have)
            time = " · " + LocalizationService.Format("Battery_Widget_Time_To_Full", FormatHours((full - have) / inW));
        _percent.Text = percent + time;
        _percent.Foreground = r.Percent is < 15 && !r.OnAc ? Low : Text;

        // Line 3: this battery session.
        if (_sessionStart is { } started && !r.OnAc)
        {
            TimeSpan elapsed = DateTime.Now - started;
            string used = _sessionStartWh is double startWh && r.RemainingWh is double nowWh
                ? Math.Max(0, startWh - nowWh).ToString("0.0", c)
                : "—";
            string usedPct = _sessionStartPercent is double sp && r.Percent is double np
                ? $"{Math.Max(0, sp - np).ToString("0", c)}%"
                : "—";
            _session.Text = LocalizationService.Format("Battery_Widget_Session",
                FormatDuration(elapsed), usedPct, used, _sessionPeakWatts.ToString("0", c));
        }
        else
        {
            _session.Text = LocalizationService.Get("Battery_Widget_Session_Pending");
        }
        _session.Foreground = Dim;

        // Line 5: RTX.
        if (_hasNvidia != true)
        {
            _gpu.Visibility = Visibility.Collapsed;
        }
        else
        {
            _gpu.Visibility = Visibility.Visible;
            (_gpu.Text, _gpu.Foreground) = _rtx switch
            {
                RtxState.Awake => (LocalizationService.Get("Battery_Widget_Rtx_Awake"), Warm),
                RtxState.Asleep => (LocalizationService.Get("Battery_Widget_Rtx_Asleep"), Good),
                RtxState.PoweredOff => (LocalizationService.Get("Battery_Widget_Rtx_PoweredOff"), Good),
                RtxState.AsleepPowered => (LocalizationService.Get("Battery_Widget_Rtx_AsleepPowered"), Warm),
                RtxState.Off => (LocalizationService.Get("Battery_Widget_Rtx_Off"), Dim),
                _ => (LocalizationService.Get("Battery_Widget_Rtx_Unknown"), Dim)
            };
        }

        // Line 6: battery health.
        if (r.FullWh is double fullWh)
        {
            string cycles = r.Cycles is int n ? " · " + LocalizationService.Format("Battery_Widget_Cycles", n) : string.Empty;
            _health.Text = (r.DesignWh is > 0 and double design
                ? LocalizationService.Format("Battery_Widget_Capacity_Of_Design",
                    fullWh.ToString("0.0", c), design.ToString("0", c), (fullWh / design * 100).ToString("0", c))
                : LocalizationService.Format("Battery_Widget_Capacity", fullWh.ToString("0.0", c))) + cycles;
            _health.Foreground = Dim;
        }
        else
        {
            _health.Text = string.Empty;
        }
    }

    private static string FormatHours(double hours)
    {
        if (double.IsNaN(hours) || double.IsInfinity(hours) || hours <= 0) return "—";
        return FormatDuration(TimeSpan.FromHours(Math.Min(hours, 99)));
    }

    private static string FormatDuration(TimeSpan t)
    {
        int h = (int)t.TotalHours;
        int m = t.Minutes;
        return h > 0 ? $"{h}h {m:00}m" : $"{Math.Max(m, 0)}m";
    }

    /// <summary>Keeps the widget out of Alt+Tab (a tool window).</summary>
    private void HideFromAltTab()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        const int GwlExStyle = -20, WsExToolWindow = 0x80, WsExAppWindow = 0x40000;
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        style = (style | WsExToolWindow) & ~WsExAppWindow;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
