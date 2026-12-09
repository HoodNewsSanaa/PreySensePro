using System.Runtime.ExceptionServices;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using PreySense.Frontend.Controls;
using PreySense.Frontend.Views;

namespace PreySense.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("UI")]
public class SettingsWindowInitializationTests
{
    [TestMethod]
    public void SettingsWindow_LoadsCompiledXamlAndUsbSliderEventHandlers()
    {
        // WPF Application is a process singleton that survives Shutdown. Isolate this
        // real-resource test so its dispatcher cannot leak into unrelated unit tests.
        if (Environment.GetEnvironmentVariable("PREYSENSE_SETTINGS_SMOKE_CHILD") != "1")
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("vstest");
            start.ArgumentList.Add(typeof(SettingsWindowInitializationTests).Assembly.Location);
            start.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName=" +
                typeof(SettingsWindowInitializationTests).FullName + "." + nameof(SettingsWindow_LoadsCompiledXamlAndUsbSliderEventHandlers));
            start.Environment["PREYSENSE_SETTINGS_SMOKE_CHILD"] = "1";
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("Isolated Settings window test timed out.");
            }
            Assert.AreEqual(0, process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
            return;
        }
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var app = new PreySense.Frontend.App { SuppressStartupForTests = true };
            try
            {
                // Load the real resource dictionaries without running application startup/hardware.
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                // Production App only skips Shutdown(1) on dispatcher failures after StartApplication
                // sets _startupCompleted. This smoke path skips full startup, so mark it complete
                // or any later DispatcherUnhandledException would tear down the Application.
                typeof(PreySense.Frontend.App)
                    .GetField("_startupCompleted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(app, true);
                PreySense.Frontend.Services.LocalizationService.SetLanguage("en-US", persist: false);
                var window = new SettingsWindow();
                try
                {
                    _ = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                    Assert.IsTrue(PreySense.Frontend.Services.UpdateCheckService.ShowUpdateWindow(window));
                    var updateWindow = app.Windows.OfType<UpdateWindow>().Single();
                    try
                    {
                        Assert.AreEqual("Settings.Window", System.Windows.Automation.AutomationProperties.GetAutomationId(window));
                        Assert.IsNull(window.FindName("PowerModeEco"));
                        var battery = new BatteryWindow();
                        try
                        {
                            Assert.AreEqual("Battery.Window", AutomationProperties.GetAutomationId(battery));
                            Assert.AreEqual(Visibility.Collapsed,
                                ((FrameworkElement)battery.FindName("LiveSection")).Visibility);
                        }
                        finally { battery.Close(); }
                        Assert.AreEqual("Update.Window", System.Windows.Automation.AutomationProperties.GetAutomationId(updateWindow));
                        Assert.IsNull(window.FindName("AutoCheckUpdatesSwitch"));
                        var updateButton = (System.Windows.Controls.Button)window.FindName("BtnCheckUpdates");
                        Assert.AreEqual("BtnCheckUpdates", System.Windows.Automation.AutomationProperties.GetAutomationId(updateButton));
                        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(updateButton);
                        Assert.IsNotNull(peer?.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke));
                        updateWindow.Hide();
                        updateWindow.WindowState = WindowState.Minimized;
                        Assert.IsFalse(PreySense.Frontend.Services.UpdateCheckService.ShowUpdateWindow(window));
                        Assert.AreSame(updateWindow, app.Windows.OfType<UpdateWindow>().Single());
                        Assert.IsTrue(updateWindow.IsVisible);
                        Assert.AreEqual(WindowState.Normal, updateWindow.WindowState);
                    }
                    finally { updateWindow.Close(); }
                    Assert.IsTrue(PreySense.Frontend.Services.UpdateCheckService.ShowUpdateWindow(window));
                    var reopened = app.Windows.OfType<UpdateWindow>().Single();
                    Assert.AreNotSame(updateWindow, reopened);
                    reopened.Close();

                    var slider = (SettingSliderRow)window.FindName("UsbChargingSlider");
                    Assert.AreEqual(0d, slider.Minimum);
                    Assert.AreEqual(30d, slider.Maximum);
                    Assert.AreEqual(10d, slider.TickFrequency);
                    Assert.IsTrue(slider.IsSnapToTickEnabled);
                    Assert.AreEqual("Disabled", slider.ValueText);
                    slider.Value = 20;
                    Assert.AreEqual("20%", slider.ValueText);
                    slider.Value = 0;
                    Assert.AreEqual("Disabled", slider.ValueText);
                    Assert.AreEqual(150d, ((SettingDropdownRow)window.FindName("LanguageSelector")).DropdownWidth);
                    var themes = (SettingDropdownRow)window.FindName("ThemeSelector");
                    Assert.AreEqual(145d, themes.DropdownMinWidth);
                    Assert.AreEqual(string.Empty, AutomationProperties.GetAutomationId(themes));
                    var themePeer = (ComboBoxAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(themes.ComboBox);
                    Assert.AreEqual("Settings.Theme", themePeer.GetAutomationId());
                    Assert.IsInstanceOfType<IExpandCollapseProvider>(themePeer.GetPattern(PatternInterface.ExpandCollapse));
                    Assert.IsInstanceOfType<ISelectionProvider>(themePeer.GetPattern(PatternInterface.Selection));
                    Assert.AreEqual(ThemeChoices.ApplicationThemeOrder.Length, themes.Items.Count);
                    Assert.AreEqual("Graphite", ((ThemeChoice)themes.Items[0]).Name);
                    Assert.AreEqual("Predator", ((ThemeChoice)themes.Items[themes.Items.Count - 1]).Name);
                    VerifyCenteredCompactSelection(app);
                    VerifySliderGeometry(app);
                    var metrics = new MetricsWindow();
                    try
                    {
                        Assert.IsNotNull(metrics.FindName("OverlayTabs"));
                        Assert.IsNotNull(metrics.FindName("PanelAppearanceLayout"));
                        var cpuMeter = (System.Windows.Controls.ProgressBar)metrics.FindName("LiveCpuBar");
                        Assert.AreSame(app.FindResource("ReadOnlySliderMeterStyle"), cpuMeter.Style);
                        Assert.IsFalse(cpuMeter.Focusable);
                        Assert.IsFalse(cpuMeter.IsHitTestVisible);
                        var scale = (SettingSliderRow)metrics.FindName("SliderHudScale");
                        Assert.AreEqual(5d, scale.SliderSnapStep);
                        var thumb = (System.Windows.Controls.Slider)scale.FindName("InnerSlider");
                        double savedScale = scale.Value;
                        foreach (double draft in new[] { 127d, 132d, 137d })
                            thumb.RaiseEvent(new RoutedPropertyChangedEventArgs<double>(savedScale, draft,
                                PreySense.Frontend.Services.SliderDebounce.DraftValueChangedEvent));
                        Assert.AreEqual("135%", scale.ValueText);
                        Assert.AreEqual("Overlay.SliderHudScale", AutomationProperties.GetAutomationId(thumb));
                        try
                        {
                            var footer = new System.Windows.Controls.Button
                            {
                                Style = (Style)app.FindResource("WindowFooterButtonStyle")
                            };
                            var pill = new System.Windows.Controls.Border
                            {
                                Style = (Style)app.FindResource("DashboardTelemetryPillStyle")
                            };
                            var panel = new System.Windows.Controls.StackPanel();
                            panel.Children.Add(footer);
                            panel.Children.Add(pill);
                            var dashboardControls = new Window { Content = panel };
                            _ = new System.Windows.Interop.WindowInteropHelper(dashboardControls).EnsureHandle();
                            try
                            {
                                foreach (var theme in Enum.GetValues<PreySense.Core.Configuration.ApplicationTheme>())
                                {
                                    PreySense.Frontend.Services.ThemeManager.Apply(theme, persist: false);
                                    var current = (System.Windows.Media.SolidColorBrush)app.FindResource("TextPrimaryBrush");
                                    Assert.AreEqual(current.Color, ((System.Windows.Media.SolidColorBrush)window.Foreground).Color, theme.ToString());
                                    Assert.AreEqual(current.Color, ((System.Windows.Media.SolidColorBrush)metrics.Foreground).Color, theme.ToString());
                                    footer.ApplyTemplate();
                                    var footerSurface = (System.Windows.Controls.Border)footer.Template.FindName("border", footer);
                                    var footerBrush = (System.Windows.Media.SolidColorBrush)app.FindResource("ButtonRaisedBgBrush");
                                    var pillBrush = (System.Windows.Media.SolidColorBrush)app.FindResource("ElevatedCardBgBrush");
                                    Assert.AreEqual(footerBrush.Color, ((System.Windows.Media.SolidColorBrush)footerSurface.Background).Color, theme.ToString());
                                    Assert.AreEqual(pillBrush.Color, ((System.Windows.Media.SolidColorBrush)pill.Background).Color, theme.ToString());
                                    if (theme is PreySense.Core.Configuration.ApplicationTheme.Light
                                        or PreySense.Core.Configuration.ApplicationTheme.Graphite)
                                    {
                                        var card = (System.Windows.Media.SolidColorBrush)app.FindResource("CardBgBrush");
                                        var shell = (System.Windows.Media.SolidColorBrush)app.FindResource("WindowShellBgBrush");
                                        Assert.AreNotEqual(card.Color, pillBrush.Color, theme.ToString());
                                        if (theme == PreySense.Core.Configuration.ApplicationTheme.Light)
                                            Assert.AreNotEqual(shell.Color, footerBrush.Color);
                                    }
                                    if (theme == PreySense.Core.Configuration.ApplicationTheme.Graphite)
                                    {
                                        // Control face (#2E2E2E), not the near-card Mix(surface, control, 0.45).
                                        Assert.AreEqual(
                                            ((System.Windows.Media.SolidColorBrush)app.FindResource("ButtonMainBrush")).Color,
                                            pillBrush.Color);
                                    }
                                }
                            }
                            finally { dashboardControls.Close(); }
                        }
                        finally
                        {
                            PreySense.Frontend.Services.ThemeManager.Apply(PreySense.Core.Configuration.ApplicationTheme.Dark, persist: false);
                        }
                    }
                    finally { metrics.Close(); }
                    var overlaySettings = new OverlaySettingsWindow();
                    try
                    {
                        var overlayThemes = (SettingDropdownRow)overlaySettings.FindName("DropdownOverlayTheme");
                        Assert.AreEqual(Enum.GetValues<PreySense.Core.Configuration.OverlayTheme>().Length, overlayThemes.Items.Count);
                        CollectionAssert.AreEqual(new[] { "Match Application", "Dark", "Light", "Grey" }, overlayThemes.Items
                            .Cast<ThemeChoice>().Take(4).Select(item => item.Name).ToArray());
                    }
                    finally { overlaySettings.Close(); }
                    var original = PreySense.Frontend.Services.ThemeManager.CurrentTheme;
                    try
                    {
                        PreySense.Frontend.Services.ThemeManager.Apply(PreySense.Core.Configuration.ApplicationTheme.Glass, persist: false);
                        var surface = (System.Windows.Media.SolidColorBrush)app.FindResource("WindowBgBrush");
                        if (PreySense.Frontend.Services.ThemeManager.IsGlassSupported)
                        {
                            Assert.IsLessThan((byte)255, surface.Color.A);
                            Assert.AreEqual(((System.Windows.Media.SolidColorBrush)app.FindResource("WindowBgBrush")).Color, surface.Color);
                            Assert.IsInstanceOfType<System.Windows.Media.SolidColorBrush>(app.FindResource("ButtonMainBrush"));
                            foreach (string key in new[] { "WindowShellBgBrush", "ButtonRaisedBgBrush", "SelectedTileGradientBrush", "ButtonHoverBrush", "CardBgBrush" })
                                Assert.IsInstanceOfType<System.Windows.Media.SolidColorBrush>(app.FindResource(key));
                            Assert.IsLessThan((byte)255, ((System.Windows.Media.SolidColorBrush)app.FindResource("SeparatorBrush")).Color.A);
                            Assert.IsLessThan((byte)255, ((System.Windows.Media.SolidColorBrush)app.FindResource("PopupBgBrush")).Color.A);
                            Assert.IsInstanceOfType<System.Windows.Media.SolidColorBrush>(app.FindResource("PerformanceModeActiveBrush"));
                        }
                        var toast = new ModeToastWindow();
                        try
                        {
                            var toastSurface = (System.Windows.Controls.Border)toast.Content;
                            Assert.AreEqual(new Thickness(0), toastSurface.BorderThickness);
                            Assert.IsNull(toastSurface.Effect, "A shadow applied to the translucent capsule produces a second silhouette.");
                        }
                        finally { toast.Close(); }
                        var tuning = new ModeSettingsWindow();
                        try
                        {
                            Assert.AreEqual(new CornerRadius(0), ((System.Windows.Controls.Border)tuning.Content).CornerRadius,
                                "Only DWM should round the outer window; a second shell radius creates a visible rim.");
                            Assert.IsNull(tuning.FindName("RowGpuCoreClock"));
                            Assert.IsNull(tuning.FindName("RowGpuMemoryClock"));
                            var cap = (SettingSliderRow)tuning.FindName("RowGpuPowerCap");
                            Assert.AreEqual(5d, cap.Minimum);
                            Assert.AreEqual(5d, cap.TickFrequency);
                            Assert.AreEqual(5d, cap.StepIncrement);
                            Assert.IsTrue(cap.ShowStepper);
                            Assert.IsTrue(cap.IsSnapToTickEnabled);
                            tuning.ShowActivated = false;
                            tuning.Show();
                            PreySense.Frontend.Services.ThemeManager.Apply(PreySense.Core.Configuration.ApplicationTheme.Dark, persist: false);
                            Assert.AreEqual(new Thickness(0, 0, 0, 1), System.Windows.Shell.WindowChrome.GetWindowChrome(tuning).GlassFrameThickness);
                            Assert.AreEqual((byte)255, ((System.Windows.Media.SolidColorBrush)app.FindResource("WindowBgBrush")).Color.A);
                            Assert.AreEqual((byte)255, ((System.Windows.Media.SolidColorBrush)app.FindResource("WindowShellBgBrush")).Color.A);
                            Assert.IsInstanceOfType<System.Windows.Media.SolidColorBrush>(app.FindResource("ButtonRaisedBgBrush"));
                        }
                        finally { tuning.Close(); }
                    }
                    finally { PreySense.Frontend.Services.ThemeManager.Apply(original, persist: false); }
                }
                finally { window.Close(); }
            }
            catch (Exception ex) { failure = ex; }
            finally { app.Shutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(20)), "Settings window initialization timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void VerifySliderGeometry(PreySense.Frontend.App app)
    {
        foreach (double scale in new[] { 1.0, 1.25, 1.5 })
        foreach (bool reversed in new[] { false, true })
        {
            var slider = new System.Windows.Controls.Slider
            {
                Width = 230, Minimum = 10, Maximum = 110, IsDirectionReversed = reversed,
                Style = (Style)app.FindResource("ReferenceBatterySliderStyle"),
                UseLayoutRounding = true
            };
            System.Windows.Media.VisualTreeHelper.SetRootDpi(slider, new DpiScale(scale, scale));
            var size = new Size(230, 30);
            foreach (double value in new[] { 10d, 75d, 110d })
            {
                slider.Value = value;
                slider.Measure(size);
                slider.Arrange(new Rect(size));
                slider.UpdateLayout();

                var rail = (System.Windows.Controls.Border)slider.Template.FindName("TrackRail", slider);
                var track = (System.Windows.Controls.Primitives.Track)slider.Template.FindName("PART_Track", slider);
                var fill = (System.Windows.Controls.Border)track.DecreaseRepeatButton.Template.FindName("DecreaseTrack", track.DecreaseRepeatButton);
                var thumb = track.Thumb;
                var body = (System.Windows.Shapes.Ellipse)thumb.Template.FindName("ThumbBody", thumb);
                var center = body.TranslatePoint(new Point(body.ActualWidth / 2, body.ActualHeight / 2), slider);
                double railLeft = rail.TranslatePoint(new Point(), slider).X;
                double railRight = railLeft + rail.ActualWidth;
                double fillLeft = fill.TranslatePoint(new Point(), slider).X;
                double fillRight = fillLeft + fill.ActualWidth;
                double tolerance = 1.0 / scale;
                Assert.AreEqual(5d, rail.Height);
                Assert.AreEqual(18d, body.Width);
                Assert.AreEqual(15d, center.Y, tolerance);
                Assert.AreEqual(reversed ? railRight : railLeft, reversed ? fillRight : fillLeft, tolerance);
                Assert.AreEqual(center.X, reversed ? fillLeft : fillRight, tolerance);
                if (value == slider.Minimum) Assert.AreEqual(0d, fill.ActualWidth, tolerance);
                if (value == slider.Maximum) Assert.AreEqual(rail.ActualWidth, fill.ActualWidth, tolerance);
            }
        }
    }

    private static void VerifyCenteredCompactSelection(PreySense.Frontend.App app)
    {
        var label = new System.Windows.Controls.TextBlock { Text = "Auto" };
        var button = new System.Windows.Controls.Button
        {
            Content = label,
            Style = (Style)app.FindResource("DashboardCompactSelectionButtonStyle"),
            Margin = new Thickness(0)
        };
        var size = new Size(120, 38);
        foreach (bool selected in new[] { false, true })
        {
            PreySense.Frontend.Services.Motion.SetSelectionVisible(button, selected);
            button.Measure(size);
            button.Arrange(new Rect(size));
            button.UpdateLayout();

            var underline = (System.Windows.Controls.Border)button.Template.FindName("SelectionUnderline", button);
            double labelTop = label.TranslatePoint(new Point(), button).Y;
            Assert.AreEqual(19d, labelTop + label.ActualHeight / 2, 0.5);
            Assert.AreEqual(22d, underline.ActualWidth);
            Assert.AreEqual(3d, underline.ActualHeight);
            Assert.AreEqual(selected ? 1d : 0d, underline.Opacity);
            Assert.IsGreaterThanOrEqualTo(labelTop + label.ActualHeight, underline.TranslatePoint(new Point(), button).Y);
        }
    }

}
