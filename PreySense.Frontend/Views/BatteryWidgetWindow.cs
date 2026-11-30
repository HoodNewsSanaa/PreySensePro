using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PreySense.Core.Hardware;
using PreySense.Frontend.Services;

namespace PreySense.Frontend.Views
{
    /// <summary>
    /// Fork (temporary): a small always-on-top battery readout. Shows the drain now and as a rolling average (5
    /// minutes by default; right-click to pick 30 seconds to 30 minutes), battery percent and estimated time left,
    /// CPU package power and whether the RTX is awake. Reads every second while open (the battery driver's own rate),
    /// nothing while closed; reading never wakes the RTX. Drag to move; double-click to close.
    /// </summary>
    public sealed class BatteryWidgetWindow : Window
    {
        private static BatteryWidgetWindow? _current;

        /// <summary>Rolling-average lengths offered, in seconds.</summary>
        internal static readonly int[] AverageChoices = { 30, 60, 300, 900, 1800 };
        internal const int DefaultAverageSeconds = 300;

        internal static int NormalizeAverageSeconds(int seconds) =>
            Array.IndexOf(AverageChoices, seconds) >= 0 ? seconds : DefaultAverageSeconds;

        /// <summary>"30 s", "1 min", "5 min"...</summary>
        internal static string AverageLabel(int seconds) => seconds < 60
            ? LocalizationService.Format("{0} s", seconds)
            : LocalizationService.Format("{0} min", seconds / 60);

        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Queue<(DateTime Time, double Watts)> _history = new();
        private double _historySum;
        private int _averageSeconds = NormalizeAverageSeconds(
            PreySense.Core.Configuration.ConfigurationService.Instance.GetCurrent().Battery?.WidgetAverageSeconds ?? DefaultAverageSeconds);
        private readonly TextBlock _line1 = Line(15, FontWeights.SemiBold);
        private readonly TextBlock _line2 = Line(12, FontWeights.Normal);
        private readonly TextBlock _line3 = Line(12, FontWeights.Normal);
        private PowerDiagnosticsSampler? _sampler;
        private bool _sampling;
        private bool _closed;

        public static bool IsOpen => _current is { IsVisible: true };

        /// <summary>Opens the widget, or closes it when it is already open.</summary>
        public static void Toggle()
        {
            if (_current is { } open) { open.Close(); return; }
            _current = new BatteryWidgetWindow();
            _current.Show();
        }

        private BatteryWidgetWindow()
        {
            Title = "PreySense Pro battery";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ToolTip = LocalizationService.Translate("Drag to move. Double-click to close. Right-click for the average.");

            var panel = new StackPanel { Margin = new Thickness(12, 8, 12, 8) };
            panel.Children.Add(_line1);
            panel.Children.Add(_line2);
            panel.Children.Add(_line3);
            Content = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x14, 0x14, 0x18)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                Child = panel
            };
            _line1.Text = LocalizationService.Translate("Reading battery...");

            MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount >= 2) { Close(); return; }
                try { DragMove(); } catch (InvalidOperationException) { }
            };
            MouseRightButtonUp += (_, e) => { e.Handled = true; ShowMenu(); };

            _timer.Tick += async (_, _) => await SampleAsync();
            Loaded += async (_, _) =>
            {
                var area = SystemParameters.WorkArea;
                Left = area.Right - ActualWidth - 16;
                Top = area.Top + 16;
                await SampleAsync();
                if (!_closed) _timer.Start();
            };
            Closed += (_, _) =>
            {
                _closed = true;
                _timer.Stop();
                if (ReferenceEquals(_current, this)) _current = null;
            };
        }

        /// <summary>Right-click menu: how far back the average reaches, and Close.</summary>
        private void ShowMenu()
        {
            var menu = new ContextMenu { PlacementTarget = this };
            var header = new MenuItem { Header = LocalizationService.Translate("Average over"), IsEnabled = false };
            menu.Items.Add(header);
            foreach (int seconds in AverageChoices)
            {
                int choice = seconds;
                var item = new MenuItem
                {
                    Header = AverageLabel(choice),
                    IsCheckable = true,
                    IsChecked = choice == _averageSeconds
                };
                item.Click += (_, _) => SetAverageSeconds(choice);
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var close = new MenuItem { Header = LocalizationService.Translate("Close") };
            close.Click += (_, _) => Close();
            menu.Items.Add(close);
            menu.IsOpen = true;
        }

        private void SetAverageSeconds(int seconds)
        {
            _averageSeconds = NormalizeAverageSeconds(seconds);
            PreySense.Core.Configuration.ConfigurationService.Instance.Update(cfg => cfg.Battery.WidgetAverageSeconds = _averageSeconds);
            TrimHistory(DateTime.UtcNow);
        }

        /// <summary>Drops samples older than the chosen average, keeping the running sum in step.</summary>
        private void TrimHistory(DateTime now)
        {
            var window = TimeSpan.FromSeconds(_averageSeconds);
            while (_history.Count > 0 && now - _history.Peek().Time > window)
                _historySum -= _history.Dequeue().Watts;
            if (_history.Count == 0) _historySum = 0;
        }

        private static TextBlock Line(double size, FontWeight weight) => new()
        {
            FontSize = size,
            FontWeight = weight,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 1, 0, 1)
        };

        private async Task SampleAsync()
        {
            if (_sampling || _closed) return;
            _sampling = true;
            try
            {
                var snapshot = await Task.Run(() =>
                {
                    _sampler ??= new PowerDiagnosticsSampler(CpuDriverRuntime.Backend);
                    return _sampler.Sample(includeDetail: false);
                });
                if (!_closed) Render(snapshot, snapshot.BatteryRemainingWh);
            }
            catch (Exception ex)
            {
                AppLogger.Error("[Battery widget] " + ex.Message);
            }
            finally { _sampling = false; }
        }

        private void Render(PowerDiagnosticsSnapshot s, double? remainingWh)
        {
            var culture = CultureInfo.CurrentCulture;
            DateTime now = DateTime.UtcNow;
            bool onBattery = s.OnAcPower == false && s.BatteryDischargeWatts is > 0.05;
            if (onBattery)
            {
                _history.Enqueue((now, s.BatteryDischargeWatts!.Value));
                _historySum += s.BatteryDischargeWatts.Value;
            }
            else
            {
                _history.Clear();
                _historySum = 0;
            }
            TrimHistory(now);
            double? average = _history.Count > 0 ? _historySum / _history.Count : null;

            if (onBattery)
            {
                _line1.Text = LocalizationService.Format("{0} W now · {1} W avg ({2})",
                    s.BatteryDischargeWatts!.Value.ToString("0.0", culture),
                    (average ?? s.BatteryDischargeWatts.Value).ToString("0.0", culture),
                    AverageLabel(_averageSeconds));
            }
            else if (s.BatteryChargeWatts is > 0.05 and double charge)
            {
                _line1.Text = LocalizationService.Format("Charging {0}", charge.ToString("0.0", culture) + " W");
            }
            else
            {
                _line1.Text = LocalizationService.Translate("Plugged in");
            }

            string percent = s.BatteryPercent is int p ? p + "%" : "—";
            string left = onBattery && remainingWh is > 0 and double wh && average is > 0.5 and double avg
                ? " · " + LocalizationService.Format("~{0} left", FormatHours(wh / avg))
                : string.Empty;
            _line2.Text = percent + left;

            string cpu = s.CpuPackageWatts is double c ? c.ToString("0.0", culture) + " W" : "—";
            string rtx = s.DiscreteGpuPowerState switch
            {
                1 => LocalizationService.Translate("awake"),
                2 or 3 or 4 => LocalizationService.Translate("asleep"),
                _ => s.DiscreteGpuDisabled == true ? LocalizationService.Translate("off") : "—"
            };
            _line3.Text = LocalizationService.Format("CPU {0} · RTX {1}", cpu, rtx);
            _line3.Foreground = s.DiscreteGpuPowerState == 1
                ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x40))
                : Brushes.White;
        }

        private static string FormatHours(double hours)
        {
            if (double.IsNaN(hours) || double.IsInfinity(hours) || hours <= 0) return "—";
            hours = Math.Min(hours, 99);
            int h = (int)hours;
            int m = (int)Math.Round((hours - h) * 60);
            if (m == 60) { h++; m = 0; }
            return h > 0 ? $"{h}h {m:00}m" : $"{m}m";
        }
    }
}
