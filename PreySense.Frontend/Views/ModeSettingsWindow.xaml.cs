using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using PreySense.Core.Configuration;
using PreySense.Core.Driver;
using PreySense.Frontend.Controls;
using PreySense.Frontend.ViewModels;
using PreySense.Helpers;

namespace PreySense.Frontend.Views
{
    public partial class ModeSettingsWindow : Window
    {
        private int _selectedModeIndex = 2; // 0=Eco, 1=Quiet, 2=Balanced, 3=Perf, 4=Turbo, 5=Battery Max
        private bool _isUpdatingUi;
        private readonly Dictionary<int, ModeTuningConfig> _drafts = new();
        private ModeTuningConfig Draft => _drafts[_selectedModeIndex];
        private readonly System.Windows.Threading.DispatcherTimer _verificationTimer = new()
        {
            Interval = TimeSpan.FromSeconds(3)
        };

        public ModeSettingsWindow()
        {
            InitializeComponent();

            SliderTau.PreviewMouseLeftButtonUp += (_, _) => CommitSlider(SliderTau);
            _verificationTimer.Tick += (_, _) =>
            {
                _verificationTimer.Stop();
                SetVerificationText(string.Empty);
            };
            MaxHeight = SystemParameters.WorkArea.Height - 40;
            Loaded += ModeSettingsWindow_Loaded;
            foreach (string name in MainViewModel.CpuBoostModeNames)
                DropdownCpuBoost.Items.Add(name);
            DropdownCpuBoost.SelectionChanged += CpuBoostDropdown_Changed;
            DropdownModeCpuCap.SelectionChanged += ModeCpuCapDropdown_Changed;
            DropdownModeGpuClock.SelectionChanged += ModeGpuClockDropdown_Changed;
            DropdownModePcie.SelectionChanged += ModePcieDropdown_Changed;
            DropdownModeCpuStateP.SelectionChanged += ModeCpuStateDropdown_Changed;
            DropdownModeCpuStateE.SelectionChanged += ModeCpuStateDropdown_Changed;
            DropdownModePreferredGpu.SelectionChanged += ModePreferredGpuDropdown_Changed;
            DropdownModePhysx.SelectionChanged += ModePhysxDropdown_Changed;
            DropdownModeEpp.SelectionChanged += ModeEppDropdown_Changed;
            DropdownModeScheduling.SelectionChanged += ModeSchedulingDropdown_Changed;
            DropdownModeCoreParking.SelectionChanged += ModeCoreParkingDropdown_Changed;
            DropdownModeKeyboardLighting.SelectionChanged += ModeKeyboardLightingDropdown_Changed;
            DropdownModeRtxGuard.SelectionChanged += ModeRtxGuardDropdown_Changed;
            DropdownModeAutoMoveApps.SelectionChanged += ModeAutoMoveAppsDropdown_Changed;
            Closed += (_, _) =>
            {
                DropdownModeCpuCap.SelectionChanged -= ModeCpuCapDropdown_Changed;
                DropdownModeGpuClock.SelectionChanged -= ModeGpuClockDropdown_Changed;
                DropdownModePcie.SelectionChanged -= ModePcieDropdown_Changed;
                DropdownModeCpuStateP.SelectionChanged -= ModeCpuStateDropdown_Changed;
                DropdownModeCpuStateE.SelectionChanged -= ModeCpuStateDropdown_Changed;
                DropdownModePreferredGpu.SelectionChanged -= ModePreferredGpuDropdown_Changed;
                DropdownModePhysx.SelectionChanged -= ModePhysxDropdown_Changed;
                DropdownModeEpp.SelectionChanged -= ModeEppDropdown_Changed;
                DropdownModeScheduling.SelectionChanged -= ModeSchedulingDropdown_Changed;
                DropdownModeCoreParking.SelectionChanged -= ModeCoreParkingDropdown_Changed;
                DropdownModeKeyboardLighting.SelectionChanged -= ModeKeyboardLightingDropdown_Changed;
                DropdownModeRtxGuard.SelectionChanged -= ModeRtxGuardDropdown_Changed;
                DropdownModeAutoMoveApps.SelectionChanged -= ModeAutoMoveAppsDropdown_Changed;
                _verificationTimer.Stop();
                if (DataContext is MainViewModel vm)
                    vm.PropertyChanged -= OnTuningVmPropertyChanged;
                DropdownCpuBoost.SelectionChanged -= CpuBoostDropdown_Changed;
            };
        }

        private void SetVerificationText(string text, Brush? foreground = null)
        {
            bool hasText = !string.IsNullOrWhiteSpace(text);
            TuningVerificationText.Text = hasText ? text : string.Empty;
            if (foreground is not null)
                TuningVerificationText.Foreground = foreground;
            TuningVerificationText.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            TuningVerificationText.Margin = hasText ? new Thickness(14, 8, 14, 4) : new Thickness(14, 0, 14, 0);
        }

        private async void ModeSettingsWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                SyncFromViewModel();
                if (DataContext is MainViewModel vm)
                {
                    vm.PropertyChanged -= OnTuningVmPropertyChanged;
                    vm.PropertyChanged += OnTuningVmPropertyChanged;
                    await vm.RefreshGpuPowerCapAsync();
                    if (IsLoaded)
                    {
                        UpdateApplyLimitPanels();
                        UpdateActionButtonsEnabled();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"ModeSettingsWindow_Loaded: {ex}");
            }
        }

        private void OnTuningVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.IsHardwareTuningEnabled) && IsLoaded)
                LoadModeData();
            else if ((e.PropertyName is nameof(MainViewModel.GpuBasePowerWatts)
                or nameof(MainViewModel.GpuPowerCapState)
                or nameof(MainViewModel.IsModeGpuPowerTuningAvailable)) && IsLoaded && sender is MainViewModel vm)
            {
                LoadGpuPowerRows(vm);
                UpdateApplyLimitPanels();
                UpdateActionButtonsEnabled();
            }
            else if (e.PropertyName is nameof(MainViewModel.EnableCpuPowerLimitControl)
                or nameof(MainViewModel.EnableGpuPowerLimitControl)
                or nameof(MainViewModel.EnableCpuBoostTuningControl))
            {
                UpdateTuningSectionsVisibility();
                UpdateActionButtonsEnabled();
            }

        }

        internal void SyncFromViewModel()
        {
            if (DataContext is MainViewModel vm)
            {
                _selectedModeIndex = vm.ActivePowerMode switch
                {
                    0x06 => 0,
                    0x00 => 1,
                    0x04 => 3,
                    0x05 => 4,
                    PreySense.Mode.ProfileManager.BatteryMax => 5,
                    _ => 2
                };
            }

            LoadModeData();
        }

        private void ComboModeSelect_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (ComboModeSelect == null || _isUpdatingUi || !IsLoaded || ComboModeSelect.SelectedIndex < 0) return;
            _selectedModeIndex = ComboModeSelect.SelectedIndex;
            LoadModeData();
        }

        private static string FormatTau(int seconds)
        {
            string text = CpuPowerLimitConfiguration.FormatTauSelection(seconds);
            return text is "Off" ? Services.LocalizationService.Translate(text) : text;
        }

        private int ReadTauSeconds() =>
            CpuPowerLimitConfiguration.TauSecondsForIndex((int)Math.Round(SliderTau?.Value ?? 0));

        private string GetSelectedModeName() => _selectedModeIndex switch
        {
            0 => "Eco",
            1 => "Quiet",
            2 => "Balanced",
            3 => "Performance",
            4 => "Turbo",
            5 => "Battery Max",
            _ => "Custom"
        };

        private void LoadModeData()
        {
            if (DataContext is not MainViewModel vm) return;
            _isUpdatingUi = true;
            if (!_drafts.ContainsKey(_selectedModeIndex)) _drafts[_selectedModeIndex] = vm.TuningEditorMode(_selectedModeIndex);
            SetVerificationText(string.Empty);

            if (ComboModeSelect != null && ComboModeSelect.SelectedIndex != _selectedModeIndex)
            {
                ComboModeSelect.SelectedIndex = _selectedModeIndex;
            }

            int pl1 = Draft.CpuPl1Watts ?? 0;
            int pl2 = Draft.CpuPl2Watts ?? 0;
            int limitedPl1 = vm.LimitPl1ToPlatform(pl1);
            WriteClampedLimitsToEditor(limitedPl1, vm.LimitPl2(limitedPl1, pl2));

            if (SliderTau != null)
            {
                int tau = CpuPowerLimitConfiguration.SnapTauSelection(Draft.TauSeconds ?? 0);
                SliderTau.Maximum = CpuPowerLimitConfiguration.TauSliderMaximum;
                SliderTau.Value = CpuPowerLimitConfiguration.TauStepIndex(tau);
                if (LabelTau != null) LabelTau.Text = FormatTau(tau);
            }

            if (DropdownCpuBoost != null)
                DropdownCpuBoost.SelectedIndex = Math.Clamp(Draft.EffectiveCpuBoostMode ?? vm.CpuBoostForModeIndex(_selectedModeIndex), 0, 6);
            if (SwitchApplyCpuBoost != null)
                SwitchApplyCpuBoost.IsChecked = Draft.ApplyCpuBoost;

            UpdateTuningSectionsVisibility();

            LoadGpuPowerRows(vm);

            if (!Draft.CpuPl1Watts.HasValue) RowPl1.Value = double.NaN;
            if (!Draft.CpuPl2Watts.HasValue) RowPl2.Value = double.NaN;
            if (!Draft.TauSeconds.HasValue && LabelTau is not null) LabelTau.Text = string.Empty;
            if (SwitchApplyCpuLimits != null)
                SwitchApplyCpuLimits.IsChecked = Draft.ApplyCpuLimits;

            LoadModeExtras(vm);
            UpdateApplyLimitPanels();
            UpdateActionButtonsEnabled();
            _isUpdatingUi = false;
        }

        private void ApplyLimitsToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || !_drafts.ContainsKey(_selectedModeIndex)) return;
            Draft.ApplyCpuBoost = SwitchApplyCpuBoost?.IsChecked == true;
            Draft.ApplyCpuLimits = SwitchApplyCpuLimits?.IsChecked == true;
            Draft.ApplyGpuLimits = SwitchApplyGpuLimits?.IsChecked == true;
            UpdateApplyLimitPanels();
            UpdateActionButtonsEnabled();
        }

        private void UpdateTuningSectionsVisibility()
        {
            if (DataContext is not MainViewModel vm) return;

            if (BorderCpuLimits != null)
                BorderCpuLimits.Visibility = vm.EnableCpuPowerLimitControl ? Visibility.Visible : Visibility.Collapsed;


            if (BorderGpuPowerLimit != null)
            {
                bool showGpuLimit = vm.EnableGpuPowerLimitControl;
                BorderGpuPowerLimit.Visibility = showGpuLimit ? Visibility.Visible : Visibility.Collapsed;
            }

            UpdateApplyLimitPanels();
        }

        private void UpdateApplyLimitPanels()
        {
            if (CpuBoostPanel != null)
                CpuBoostPanel.IsEnabled = SwitchApplyCpuBoost?.IsChecked == true;
            if (CpuLimitsPanel != null)
                CpuLimitsPanel.IsEnabled = SwitchApplyCpuLimits?.IsChecked == true;
            if (DataContext is not MainViewModel vm || !_drafts.ContainsKey(_selectedModeIndex)) return;
            if (RowGpuPowerCap != null)
                RowGpuPowerCap.IsEnabled = SwitchApplyGpuLimits?.IsChecked == true && vm.GpuPowerCapState is not null;
        }

        private void UpdateActionButtonsEnabled()
        {
            if (DataContext is not MainViewModel vm) return;
            bool hasDraft = _drafts.TryGetValue(_selectedModeIndex, out var draft);
            bool cpuActive = vm.EnableCpuPowerLimitControl && SwitchApplyCpuLimits?.IsChecked == true;
            bool gpuPowerActive = vm.EnableGpuPowerLimitControl && vm.GpuPowerCapState is not null && hasDraft && draft!.ApplyGpuLimits;
            bool cpuBoostActive = vm.EnableCpuBoostTuningControl && SwitchApplyCpuBoost?.IsChecked == true;
            bool canAct = cpuActive || gpuPowerActive || cpuBoostActive;
            if (BtnApply != null) BtnApply.IsEnabled = canAct;
            if (BtnSave != null) BtnSave.IsEnabled = true;
            if (BtnReset != null) BtnReset.IsEnabled = canAct;
        }

        private void CommitSlider(System.Windows.Controls.Slider slider)
        {
            if (_isUpdatingUi || !_drafts.ContainsKey(_selectedModeIndex)) return;
            if (ReferenceEquals(slider, SliderTau))
            {
                Draft.TauSeconds = ReadTauSeconds(); LabelTau.Text = FormatTau(Draft.TauSeconds.Value);
            }
        }

        private void LoadGpuPowerRows(MainViewModel vm)
        {
            if (!_drafts.ContainsKey(_selectedModeIndex)) return;
            bool wasUpdating = _isUpdatingUi;
            _isUpdatingUi = true;
            try
            {
                var state = vm.GpuPowerCapState;
                SwitchApplyGpuLimits.IsChecked = Draft.ApplyGpuLimits;
                SwitchApplyGpuLimits.IsEnabled = state is not null;
                GpuCapPanel.ToolTip = state is null
                    ? Services.LocalizationService.Translate("GPU power limit control is unavailable.")
                    : null;

                RowGpuPowerCap.Minimum = state?.MinimumWatts ?? 5;
                int? target = vm.ResolveDefaultGpuPowerCapTarget(_selectedModeIndex, Draft.GpuPowerCapWatts);
                RowGpuPowerCap.Maximum = state?.MaximumWatts ?? Math.Max(5, Draft.GpuPowerCapWatts ?? 5);
                RowGpuPowerCap.Value = MainViewModel.SnapToFiveWatts(target ?? 5, (int)RowGpuPowerCap.Minimum, (int)RowGpuPowerCap.Maximum);
                RowGpuPowerCap.ValueText = target.HasValue && (state is not null || Draft.GpuPowerCapWatts.HasValue)
                    ? $"{RowGpuPowerCap.Value:0} W" : "—";
            }
            finally
            {
                _isUpdatingUi = wasUpdating;
            }
        }

        private void GpuPowerCap_DraftValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isUpdatingUi)
            {
                int watts = MainViewModel.SnapToFiveWatts(e.NewValue, (int)RowGpuPowerCap.Minimum, (int)RowGpuPowerCap.Maximum);
                RowGpuPowerCap.ValueText = $"{watts} W";
            }
        }

        private void GpuPowerCap_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingUi || !_drafts.ContainsKey(_selectedModeIndex)) return;
            int watts = MainViewModel.SnapToFiveWatts(e.NewValue, (int)RowGpuPowerCap.Minimum, (int)RowGpuPowerCap.Maximum);
            Draft.GpuPowerCapWatts = watts;
            RowGpuPowerCap.ValueText = $"{watts} W";
        }

        private (int pl1, int pl2) ReadClampedLimits(bool preferPl2)
        {
            if (DataContext is not MainViewModel vm)
                return (10, 10);

            double rawPl1 = RowPl1 is { } r1 && double.IsFinite(r1.Value) ? r1.Value : (Draft.CpuPl1Watts ?? 10);
            int pl1 = vm.LimitPl1ToPlatform((int)Math.Round(rawPl1));
            double rawPl2 = RowPl2 is { } r2 && double.IsFinite(r2.Value) ? r2.Value : (Draft.CpuPl2Watts ?? pl1);
            int pl2 = (int)Math.Round(rawPl2);
            if (preferPl2 && pl2 < pl1)
                pl1 = vm.LimitPl1ToPlatform(pl2);
            pl2 = vm.LimitPl2(pl1, pl2);
            return (pl1, pl2);
        }

        private void WriteClampedLimitsToEditor(int pl1, int pl2)
        {
            bool wasUpdating = _isUpdatingUi;
            _isUpdatingUi = true;
            if (RowPl1 != null) RowPl1.Value = pl1;
            if (RowPl2 != null) RowPl2.Value = pl2;
            _isUpdatingUi = wasUpdating;
        }

        private void StoreModeLimits(int pl1, int pl2)
        {
            if (DataContext is not MainViewModel vm) return;
            switch (_selectedModeIndex)
            {
                case 0: vm.CustomEcoPl1 = pl1; vm.CustomEcoPl2 = pl2; break;
                case 1: vm.CustomQuietPl1 = pl1; vm.CustomQuietPl2 = pl2; break;
                case 2: vm.CustomBalancedPl1 = pl1; vm.CustomBalancedPl2 = pl2; break;
                case 3: vm.CustomPerfPl1 = pl1; vm.CustomPerfPl2 = pl2; break;
                case 4: vm.CustomTurboPl1 = pl1; vm.CustomTurboPl2 = pl2; break;
                case 5: vm.CustomBatteryMaxPl1 = pl1; vm.CustomBatteryMaxPl2 = pl2; break;
            }
        }

        private void RowPl1_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || !vm.IsHardwareTuningEnabled) return;
            Draft.CpuPl1Watts = double.IsFinite(RowPl1.Value) ? (int)RowPl1.Value : null;
            Draft.CpuPl2Watts = double.IsFinite(RowPl2.Value) ? (int)RowPl2.Value : null;
            if (!Draft.CpuPl1Watts.HasValue || !Draft.CpuPl2Watts.HasValue) return;
            var (pl1, pl2) = ReadClampedLimits(preferPl2: false);
            WriteClampedLimitsToEditor(pl1, pl2);
            StoreModeLimits(pl1, pl2);
            Draft.CpuPl1Watts = pl1; Draft.CpuPl2Watts = pl2;
        }

        private void RowPl2_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || !vm.IsHardwareTuningEnabled) return;
            Draft.CpuPl1Watts = double.IsFinite(RowPl1.Value) ? (int)RowPl1.Value : null;
            Draft.CpuPl2Watts = double.IsFinite(RowPl2.Value) ? (int)RowPl2.Value : null;
            if (!Draft.CpuPl1Watts.HasValue || !Draft.CpuPl2Watts.HasValue) return;
            var (pl1, pl2) = ReadClampedLimits(preferPl2: true);
            WriteClampedLimitsToEditor(pl1, pl2);
            StoreModeLimits(pl1, pl2);
            Draft.CpuPl1Watts = pl1; Draft.CpuPl2Watts = pl2;
        }

        private void SliderTau_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SliderTau == null || LabelTau == null) return;
            int val = ReadTauSeconds();
            LabelTau.Text = FormatTau(val);

            if (!_isUpdatingUi && DataContext is MainViewModel vm && vm.IsHardwareTuningEnabled)
            {
                Draft.TauSeconds = val;
                vm.SetTauForModeIndex(_selectedModeIndex, val);
            }
        }

        private async void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            if (!vm.IsHardwareTuningEnabled || vm.IsBusy)
            {
                SetVerificationText(
                    vm.IsBusy
                        ? Services.LocalizationService.Translate("Tuning is busy. Try again in a moment.")
                        : Services.LocalizationService.Translate("Tuning is unavailable until factory defaults are ready."),
                    TryFindResource("WarningTextBrush") as Brush);
                return;
            }

            string modeName = Services.LocalizationService.Translate(GetSelectedModeName());
            var confirmation = new CustomModalDialog
            {
                Owner = this,
                Title = "PreySense Pro \u2022 Reset Mode",
                HeaderSubtitle = " \u2022 Reset Mode",
                Message = Services.LocalizationService.Format("Reset {0} to factory power settings and apply them now?", modeName),
                ConfirmText = "Reset & Apply",
                CancelText = "Cancel",
                ShowCancelButton = true
            };
            if (confirmation.ShowDialog() != true)
                return;

            bool resetGpuCap = vm.GpuPowerCapState is not null || Draft.GpuPowerCapWatts.HasValue;
            _isUpdatingUi = true;
            vm.ResetModeToCapturedFactoryDefaults(_selectedModeIndex);
            _drafts[_selectedModeIndex] = vm.FactoryTuningMode(_selectedModeIndex) ?? new();
            Draft.ApplyCpuLimits = false;
            Draft.ApplyCpuBoost = false;
            Draft.ApplyGpuLimits = false;
            _isUpdatingUi = false;
            LoadModeData();

            // Write factory CPU/GPU once, then persist with every apply switch off.
            SetVerificationText(string.Empty);
            var (pl1, pl2, tau) = StoreEditorSettings(vm, updateActiveValues: true);
            byte mode = ModeIndexToByte(_selectedModeIndex);
            BtnApply.IsEnabled = BtnSave.IsEnabled = BtnReset.IsEnabled = false;
            ComboModeSelect.IsEnabled = TuningScroll.IsEnabled = false;
            try
            {
                bool verified = await vm.ApplyTuningProfileAsync(mode, pl1, pl2, tau,
                    persist: true,
                    applyCpuLimits: true, persistApplySwitches: false, restoreMsrToStaticFloor: true,
                    manageGpuPowerCap: resetGpuCap);
                Draft.ApplyCpuLimits = false;
                LoadModeData();
                string message = verified
                    ? Services.LocalizationService.Translate("Applied and read back successfully.")
                    : (string.IsNullOrWhiteSpace(vm.DiagnosticMessage)
                        ? Services.LocalizationService.Translate("Could not apply.")
                        : vm.DiagnosticMessage);
                SetVerificationText(message, TryFindResource(verified ? "SuccessTextBrush" : "WarningTextBrush") as Brush);
                _verificationTimer.Stop();
                if (IsLoaded) _verificationTimer.Start();
            }
            catch (Exception ex)
            {
                AppLogger.Error($"ResetButton_Click: {ex}");
                SetVerificationText(ex.Message, TryFindResource("WarningTextBrush") as Brush);
            }
            finally
            {
                UpdateActionButtonsEnabled();
                ComboModeSelect.IsEnabled = TuningScroll.IsEnabled = true;
            }
        }

        private async void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            await ApplySelectedModeAsync();
        }

        private async System.Threading.Tasks.Task ApplySelectedModeAsync(bool persist = false)
        {
            if (DataContext is not MainViewModel vm) return;
            if (!vm.IsHardwareTuningEnabled || vm.IsBusy)
            {
                SetVerificationText(
                    vm.IsBusy
                        ? Services.LocalizationService.Translate("Tuning is busy. Try again in a moment.")
                        : Services.LocalizationService.Translate("Tuning is unavailable until factory defaults are ready."),
                    TryFindResource("WarningTextBrush") as Brush);
                return;
            }
            SetVerificationText(string.Empty);
            RowPl1.CommitText(notify: false); RowPl2.CommitText(notify: false);
            bool applyCpuLimits = vm.EnableCpuPowerLimitControl && SwitchApplyCpuLimits?.IsChecked == true;
            bool applyCpuBoost = vm.EnableCpuBoostTuningControl && SwitchApplyCpuBoost?.IsChecked == true;
            Draft.ApplyCpuBoost = SwitchApplyCpuBoost?.IsChecked == true;
            Draft.ApplyCpuLimits = SwitchApplyCpuLimits?.IsChecked == true;
            Draft.CpuPl1Watts = double.IsFinite(RowPl1.Value) ? (int)RowPl1.Value : null;
            Draft.CpuPl2Watts = double.IsFinite(RowPl2.Value) ? (int)RowPl2.Value : null;
            Draft.TauSeconds = ReadTauSeconds();

            bool manageGpuCap = vm.EnableGpuPowerLimitControl && vm.GpuPowerCapState is not null;
            Draft.ApplyGpuLimits = SwitchApplyGpuLimits.IsChecked == true;
            bool applyGpuPower = vm.EnableGpuPowerLimitControl && Draft.ApplyGpuLimits;
            int? gpuPowerCapWatts = manageGpuCap && applyGpuPower ? (int)RowGpuPowerCap.Value : null;
            if (!persist && !applyCpuLimits && gpuPowerCapWatts is null && !applyCpuBoost)
            {
                SetVerificationText(Services.LocalizationService.Translate("Turn on CPU limits, GPU limits, or CPU boost first."),
                    TryFindResource("WarningTextBrush") as Brush);
                return;
            }
            if (applyCpuLimits && !Draft.HasCpuLimitValues)
            {
                SetVerificationText(Services.LocalizationService.Translate("Set CPU limits and time limit before applying."),
                    TryFindResource("WarningTextBrush") as Brush);
                return;
            }
            var (pl1, pl2, tau) = StoreEditorSettings(vm, updateActiveValues: true);
            byte mode = ModeIndexToByte(_selectedModeIndex);
            BtnApply.IsEnabled = BtnSave.IsEnabled = BtnReset.IsEnabled = false;
            ComboModeSelect.IsEnabled = TuningScroll.IsEnabled = false;
            try
            {
                bool verified = await vm.ApplyTuningProfileAsync(mode, pl1, pl2, tau,
                    persist,
                    applyCpuLimits,
                    applyCpuBoost: applyCpuBoost,
                    gpuPowerCapWatts: gpuPowerCapWatts, manageGpuPowerCap: manageGpuCap);
                string message = verified
                    ? Services.LocalizationService.Translate(!applyCpuLimits && gpuPowerCapWatts is null && !applyCpuBoost
                        ? "Saved. Disabled tuning sections were skipped." : "Applied and read back successfully.")
                    : (string.IsNullOrWhiteSpace(vm.DiagnosticMessage)
                        ? Services.LocalizationService.Translate("Could not apply.")
                        : vm.DiagnosticMessage);
                SetVerificationText(message, TryFindResource(verified ? "SuccessTextBrush" : "WarningTextBrush") as Brush);

                _verificationTimer.Stop();
                if (IsLoaded) _verificationTimer.Start();
            }
            catch (Exception ex)
            {
                AppLogger.Error($"ApplySelectedModeAsync: {ex}");
                SetVerificationText(ex.Message, TryFindResource("WarningTextBrush") as Brush);
            }
            finally
            {
                UpdateActionButtonsEnabled();
                ComboModeSelect.IsEnabled = TuningScroll.IsEnabled = true;
            }
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            await ApplySelectedModeAsync(persist: true);
        }

        private (int Pl1, int Pl2, int Tau) StoreEditorSettings(MainViewModel vm, bool updateActiveValues)
        {
            var (pl1, pl2) = ReadClampedLimits(preferPl2: false);
            int tau = ReadTauSeconds();
            WriteClampedLimitsToEditor(pl1, pl2);
            StoreModeLimits(pl1, pl2);
            vm.SetTauForModeIndex(_selectedModeIndex, tau);
            StoreCpuBoost(vm);
            Draft.CpuBoostMode = vm.CpuBoostForModeIndex(_selectedModeIndex);
            Draft.CpuBoost = Draft.CpuBoostMode > 0;
            if (updateActiveValues)
            {
                vm.Pl1Watts = pl1;
                vm.Pl2Watts = pl2;
            }
            return (pl1, pl2, tau);
        }

        private void StoreCpuBoost(MainViewModel vm)
        {
            int boost = Math.Clamp(DropdownCpuBoost?.SelectedIndex ?? 1, 0, 6);
            vm.SetCpuBoostForModeIndex(_selectedModeIndex, boost);
            Draft.CpuBoostMode = boost;
            Draft.CpuBoost = boost > 0;
        }

        private void CpuBoostDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm)
                return;
            int boost = Math.Clamp(DropdownCpuBoost.SelectedIndex, 0, 6);
            vm.SetCpuBoostForModeIndex(_selectedModeIndex, boost);
            Draft.CpuBoostMode = boost;
            Draft.CpuBoost = boost > 0;
        }

        private static byte ModeIndexToByte(int modeIndex) => MainViewModel.ModeIndexToByte(modeIndex);

        // ── Fork: per-mode extras ──

        /// <summary>Choices for the frequency cap, in MHz; 0 = no cap.</summary>
        internal static readonly int[] ModeCpuCapChoicesMhz =
            { 0, 1600, 1800, 2000, 2200, 2400, 2600, 2800, 3000, 3200, 3400, 3600, 3800, 4000, 4200, 4400, 4600, 4800 };

        private void LoadModeExtras(MainViewModel vm)
        {
            _customCapMhz = null;
            DropdownModeCpuCap.Items.Clear();
            {
                foreach (int mhz in ModeCpuCapChoicesMhz)
                    DropdownModeCpuCap.Items.Add(mhz == 0
                        ? Services.LocalizationService.Translate("No cap")
                        : Services.LocalizationService.Format("{0} GHz", (mhz / 1000.0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture)));
            }

            int? cap = vm.CpuFrequencyCapForModeIndex(_selectedModeIndex);
            int capIndex = Array.IndexOf(ModeCpuCapChoicesMhz, cap ?? 0);
            if (capIndex < 0 && cap is int custom)
            {
                // A value set by editing the config file: show it as its own entry.
                DropdownModeCpuCap.Items.Add(Services.LocalizationService.Format("{0} GHz", (custom / 1000.0).ToString("0.0##", System.Globalization.CultureInfo.CurrentCulture)));
                capIndex = DropdownModeCpuCap.Items.Count - 1;
                _customCapMhz = custom;
            }
            DropdownModeCpuCap.SelectedIndex = Math.Max(0, capIndex);

            DropdownModeGpuClock.Items.Clear();
            foreach (int mhz in ModeGpuClockChoicesMhz)
                DropdownModeGpuClock.Items.Add(mhz == 0
                    ? Services.LocalizationService.Translate("No limit")
                    : Services.LocalizationService.Format("{0} MHz", mhz));
            int? gpuLimit = vm.GpuClockLimitForModeIndex(_selectedModeIndex);
            int gpuIndex = Array.IndexOf(ModeGpuClockChoicesMhz, gpuLimit ?? 0);
            _customGpuClockMhz = null;
            if (gpuIndex < 0 && gpuLimit is int customGpu)
            {
                DropdownModeGpuClock.Items.Add(Services.LocalizationService.Format("{0} MHz", customGpu));
                gpuIndex = DropdownModeGpuClock.Items.Count - 1;
                _customGpuClockMhz = customGpu;
            }
            DropdownModeGpuClock.SelectedIndex = Math.Max(0, gpuIndex);

            if (DropdownModePcie.Items.Count == 0)
            {
                // Index 0 = leave Windows' setting; 1..3 = Off, Moderate, Maximum (stored as 0..2).
                DropdownModePcie.Items.Add(Services.LocalizationService.Translate("Windows default"));
                DropdownModePcie.Items.Add(Services.LocalizationService.Translate("Off"));
                DropdownModePcie.Items.Add(Services.LocalizationService.Translate("Moderate"));
                DropdownModePcie.Items.Add(Services.LocalizationService.Translate("Maximum savings"));
            }
            int? pcie = vm.PcieLinkPowerSavingForModeIndex(_selectedModeIndex);
            DropdownModePcie.SelectedIndex = pcie is >= 0 and <= 2 ? pcie.Value + 1 : 0;

            FillCpuStateDropdown(DropdownModeCpuStateP, vm.CpuMaxStateForModeIndex(_selectedModeIndex, efficientCores: false));
            FillCpuStateDropdown(DropdownModeCpuStateE, vm.CpuMaxStateForModeIndex(_selectedModeIndex, efficientCores: true));

            if (DropdownModePreferredGpu.Items.Count == 0)
            {
                DropdownModePreferredGpu.Items.Add(Services.LocalizationService.Translate("NVIDIA default"));
                DropdownModePreferredGpu.Items.Add(Services.LocalizationService.Translate("Integrated graphics"));
                DropdownModePreferredGpu.Items.Add(Services.LocalizationService.Translate("Auto-select"));
                DropdownModePreferredGpu.Items.Add(Services.LocalizationService.Translate("NVIDIA processor"));
            }
            int preferred = Array.IndexOf(ModePreferredGpuChoices, vm.PreferredGpuForModeIndex(_selectedModeIndex) ?? -1);
            DropdownModePreferredGpu.SelectedIndex = Math.Max(0, preferred);

            if (DropdownModePhysx.Items.Count == 0)
            {
                // Index 0 = leave NVIDIA's setting; 1 = CPU (stored as 0).
                DropdownModePhysx.Items.Add(Services.LocalizationService.Translate("NVIDIA default"));
                DropdownModePhysx.Items.Add(Services.LocalizationService.Translate("CPU"));
            }
            DropdownModePhysx.SelectedIndex = vm.PhysxProcessorForModeIndex(_selectedModeIndex) == PreySense.Gpu.NvidiaPhysx.Cpu ? 1 : 0;

            DropdownModeEpp.Items.Clear();
            foreach (int percent in ModeEppChoices)
                DropdownModeEpp.Items.Add(percent switch
                {
                    -1 => Services.LocalizationService.Translate("Windows default"),
                    0 => Services.LocalizationService.Format("{0}% (max performance)", percent),
                    100 => Services.LocalizationService.Format("{0}% (max efficiency)", percent),
                    _ => Services.LocalizationService.Format("{0}%", percent)
                });
            int? epp = vm.EppForModeIndex(_selectedModeIndex);
            int eppIndex = Array.IndexOf(ModeEppChoices, epp ?? -1);
            DropdownModeEpp.Tag = null;
            if (eppIndex < 0 && epp is int customEpp)
            {
                DropdownModeEpp.Items.Add(Services.LocalizationService.Format("{0}%", customEpp));
                eppIndex = DropdownModeEpp.Items.Count - 1;
                DropdownModeEpp.Tag = customEpp;
            }
            DropdownModeEpp.SelectedIndex = Math.Max(0, eppIndex);

            if (DropdownModeScheduling.Items.Count == 0)
            {
                DropdownModeScheduling.Items.Add(Services.LocalizationService.Translate("Windows default"));
                DropdownModeScheduling.Items.Add(Services.LocalizationService.Translate("Prefer E-cores"));
                DropdownModeScheduling.Items.Add(Services.LocalizationService.Translate("E-cores only"));
            }
            DropdownModeScheduling.SelectedIndex = vm.CoreSchedulingForModeIndex(_selectedModeIndex) switch
            {
                PreySense.Mode.ProcessorPolicySettings.SchedulingPreferEfficient => 1,
                PreySense.Mode.ProcessorPolicySettings.SchedulingEfficientOnly => 2,
                _ => 0
            };

            if (DropdownModeKeyboardLighting.Items.Count == 0)
            {
                DropdownModeKeyboardLighting.Items.Add(Services.LocalizationService.Translate("Your lighting"));
                DropdownModeKeyboardLighting.Items.Add(Services.LocalizationService.Translate("Off"));
            }
            DropdownModeKeyboardLighting.SelectedIndex = vm.KeyboardLightingOffForModeIndex(_selectedModeIndex) ? 1 : 0;

            if (DropdownModeRtxGuard.Items.Count == 0)
            {
                DropdownModeRtxGuard.Items.Add(Services.LocalizationService.Translate("Off"));
                DropdownModeRtxGuard.Items.Add(Services.LocalizationService.Translate("On: keep the RTX asleep"));
            }
            DropdownModeRtxGuard.SelectedIndex = vm.RtxGuardForModeIndex(_selectedModeIndex) ? 1 : 0;

            if (DropdownModeCoreParking.Items.Count == 0)
            {
                DropdownModeCoreParking.Items.Add(Services.LocalizationService.Translate("Windows decides"));
                DropdownModeCoreParking.Items.Add(Services.LocalizationService.Translate("Keep all cores unparked"));
            }
            DropdownModeCoreParking.SelectedIndex = vm.KeepAllCoresUnparkedForModeIndex(_selectedModeIndex) ? 1 : 0;

            if (DropdownModeAutoMoveApps.Items.Count == 0)
            {
                DropdownModeAutoMoveApps.Items.Add(Services.LocalizationService.Translate("Ask first"));
                DropdownModeAutoMoveApps.Items.Add(Services.LocalizationService.Translate("Automatically: restart them on Intel"));
            }
            DropdownModeAutoMoveApps.SelectedIndex = vm.AutoMoveAppsOffRtxForModeIndex(_selectedModeIndex) ? 1 : 0;
        }

        private void ModeAutoMoveAppsDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeAutoMoveApps.SelectedIndex < 0) return;
            vm.SetAutoMoveAppsOffRtxForModeIndex(_selectedModeIndex, DropdownModeAutoMoveApps.SelectedIndex == 1);
        }

        private void ModeRtxGuardDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeRtxGuard.SelectedIndex < 0) return;
            vm.SetRtxGuardForModeIndex(_selectedModeIndex, DropdownModeRtxGuard.SelectedIndex == 1);
        }

        /// <summary>EPP choices in percent; -1 = leave Windows' setting.</summary>
        internal static readonly int[] ModeEppChoices = { -1, 0, 25, 33, 50, 60, 70, 80, 85, 90, 100 };

        private async void ModeEppDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeEpp.SelectedIndex < 0) return;
            int index = DropdownModeEpp.SelectedIndex;
            int? percent = index < ModeEppChoices.Length ? ModeEppChoices[index] : DropdownModeEpp.Tag as int?;
            await vm.SetEppForModeIndexAsync(_selectedModeIndex, percent is >= 0 ? percent : null);
        }

        private async void ModeSchedulingDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeScheduling.SelectedIndex < 0) return;
            int? policy = DropdownModeScheduling.SelectedIndex switch
            {
                1 => PreySense.Mode.ProcessorPolicySettings.SchedulingPreferEfficient,
                2 => PreySense.Mode.ProcessorPolicySettings.SchedulingEfficientOnly,
                _ => null
            };
            await vm.SetCoreSchedulingForModeIndexAsync(_selectedModeIndex, policy);
        }

        private async void ModeCoreParkingDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeCoreParking.SelectedIndex < 0) return;
            await vm.SetKeepAllCoresUnparkedForModeIndexAsync(_selectedModeIndex, DropdownModeCoreParking.SelectedIndex == 1);
        }

        private void ModeKeyboardLightingDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeKeyboardLighting.SelectedIndex < 0) return;
            vm.SetKeyboardLightingOffForModeIndex(_selectedModeIndex, DropdownModeKeyboardLighting.SelectedIndex == 1);
        }

        private async void ModePhysxDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModePhysx.SelectedIndex < 0) return;
            await vm.SetPhysxProcessorForModeIndexAsync(_selectedModeIndex,
                DropdownModePhysx.SelectedIndex == 1 ? PreySense.Gpu.NvidiaPhysx.Cpu : null);
        }

        /// <summary>Preferred GPU dropdown values in order; -1 = leave NVIDIA's setting alone.</summary>
        internal static readonly int[] ModePreferredGpuChoices =
        {
            -1, (int)PreySense.Gpu.NvidiaPreferredGpu.Integrated, (int)PreySense.Gpu.NvidiaPreferredGpu.AutoSelect,
            (int)PreySense.Gpu.NvidiaPreferredGpu.Nvidia
        };

        private async void ModePreferredGpuDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModePreferredGpu.SelectedIndex < 0) return;
            int value = ModePreferredGpuChoices[Math.Min(DropdownModePreferredGpu.SelectedIndex, ModePreferredGpuChoices.Length - 1)];
            await vm.SetPreferredGpuForModeIndexAsync(_selectedModeIndex, value < 0 ? null : value);
        }

        /// <summary>Choices for the maximum processor state, in percent; 0 = leave Windows' setting.</summary>
        internal static readonly int[] ModeCpuStateChoicesPercent = { 0, 100, 99, 90, 80, 70, 60, 50, 40, 30 };

        /// <summary>Fills a processor-state dropdown; a value set by editing the config file gets its own entry at the end.</summary>
        private static void FillCpuStateDropdown(SettingDropdownRow dropdown, int? percent)
        {
            dropdown.Items.Clear();
            foreach (int choice in ModeCpuStateChoicesPercent)
                dropdown.Items.Add(CpuStateLabel(choice));
            int index = Array.IndexOf(ModeCpuStateChoicesPercent, percent ?? 0);
            dropdown.Tag = null;
            if (index < 0 && percent is int custom)
            {
                dropdown.Items.Add(CpuStateLabel(custom));
                index = dropdown.Items.Count - 1;
                dropdown.Tag = custom;
            }
            dropdown.SelectedIndex = Math.Max(0, index);
        }

        private static string CpuStateLabel(int percent) => percent switch
        {
            0 => Services.LocalizationService.Translate("Windows default"),
            99 => Services.LocalizationService.Format("{0}% (Turbo off)", percent),
            _ => Services.LocalizationService.Format("{0}%", percent)
        };

        private async void ModeCpuStateDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || sender is not SettingDropdownRow dropdown || dropdown.SelectedIndex < 0) return;
            int index = dropdown.SelectedIndex;
            int? percent = index < ModeCpuStateChoicesPercent.Length ? ModeCpuStateChoicesPercent[index] : dropdown.Tag as int?;
            await vm.SetCpuMaxStateForModeIndexAsync(_selectedModeIndex, ReferenceEquals(dropdown, DropdownModeCpuStateE), percent is > 0 ? percent : null);
        }

        private async void ModePcieDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModePcie.SelectedIndex < 0) return;
            int index = DropdownModePcie.SelectedIndex;
            await vm.SetPcieLinkPowerSavingForModeIndexAsync(_selectedModeIndex, index == 0 ? null : index - 1);
        }

        /// <summary>Choices for the RTX clock limit, in MHz; 0 = no limit.</summary>
        internal static readonly int[] ModeGpuClockChoicesMhz =
            { 0, 1200, 1400, 1600, 1800, 1900, 2000, 2100, 2200, 2300, 2400, 2500, 2600, 2800 };

        private int? _customGpuClockMhz;

        private async void ModeGpuClockDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeGpuClock.SelectedIndex < 0) return;
            int index = DropdownModeGpuClock.SelectedIndex;
            int? mhz = index < ModeGpuClockChoicesMhz.Length ? ModeGpuClockChoicesMhz[index] : _customGpuClockMhz;
            await vm.SetGpuClockLimitForModeIndexAsync(_selectedModeIndex, mhz is > 0 ? mhz : null);
        }

        private int? _customCapMhz;

        private async void ModeCpuCapDropdown_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi || DataContext is not MainViewModel vm || DropdownModeCpuCap.SelectedIndex < 0) return;
            int index = DropdownModeCpuCap.SelectedIndex;
            int? mhz = index < ModeCpuCapChoicesMhz.Length ? ModeCpuCapChoicesMhz[index] : _customCapMhz;
            await vm.SetCpuFrequencyCapForModeIndexAsync(_selectedModeIndex, mhz is > 0 ? mhz : null);
        }
    }
}
