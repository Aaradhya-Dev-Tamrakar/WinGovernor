using System;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using WinGovernor.Models;
using WinGovernor.Services;
using WinGovernor.Services.Storage;

namespace WinGovernor.Views
{
    public partial class SettingsView : UserControl
    {
        private readonly RamOptimizerService _ramOptimizer;
        private readonly CpuOptimizerService _cpuOptimizer;
        private readonly HungProcessWatchdogService _hungWatchdog;
        private readonly StartupManagerService _startupManager;
        private readonly AdvisorSecretStore _secretStore = new();
        private static readonly HttpClient SharedAdvisorHttpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
        private bool _isRefreshing = true;

        public event Action<string>? OnStatusNotification;
        public event Action<bool>? OnMinimizeToTrayChanged;
        public event Action<bool>? OnStartWithWindowsRequested;
        public event Action? OnJoinInsiderRequested;
        public event Action? OnLeaveInsiderRequested;

        public SettingsView(
            RamOptimizerService ramOptimizer,
            CpuOptimizerService cpuOptimizer,
            HungProcessWatchdogService hungWatchdog,
            StartupManagerService startupManager)
        {
            InitializeComponent();
            _ramOptimizer = ramOptimizer;
            _cpuOptimizer = cpuOptimizer;
            _hungWatchdog = hungWatchdog;
            _startupManager = startupManager;

            Loaded += (_, _) =>
            {
                ThemeService.ThemeChanged -= OnThemeChanged;
                ThemeService.ThemeChanged += OnThemeChanged;
                ThemeService.PaletteChanged -= OnPaletteChanged;
                ThemeService.PaletteChanged += OnPaletteChanged;
                Refresh();
            };
            Unloaded += (_, _) =>
            {
                ThemeService.ThemeChanged -= OnThemeChanged;
                ThemeService.PaletteChanged -= OnPaletteChanged;
            };

            Refresh();
        }

        private void OnThemeChanged(AppTheme _)
        {
            Dispatcher.Invoke(SyncThemeUi);
        }

        private void OnPaletteChanged(AppPalette _)
        {
            Dispatcher.Invoke(SyncThemeUi);
        }

        private void SyncThemeUi()
        {
            bool wasRefreshing = _isRefreshing;
            _isRefreshing = true;
            try
            {
                bool isDark = ThemeService.Current == AppTheme.Dark;
                ToggleDarkTheme.IsChecked = isDark;
                TxtThemeState.Text = isDark
                    ? "Dark appearance active (Ctrl+T to switch)."
                    : "Light appearance active (Ctrl+T to switch).";

                bool isBlue = ThemeService.CurrentPalette == AppPalette.Blue;
                RadPaletteClay.IsChecked = !isBlue;
                RadPaletteBlue.IsChecked = isBlue;
                TxtPaletteState.Text = isBlue
                    ? "Blue palette active (cool Windows 11 slate)."
                    : "Clay palette active (warm charcoal and ivory).";
            }
            finally
            {
                _isRefreshing = wasRefreshing;
            }
        }

        public void Refresh()
        {
            _isRefreshing = true;
            try
            {
                // General & Startup
                SyncThemeUi();

                ToggleMinimizeToTray.IsChecked = AppPreferences.MinimizeToTray;

                if (App.IsPortableSession)
                {
                    ToggleStartWithWindows.IsEnabled = false;
                    ToggleStartWithWindows.IsChecked = false;
                    TxtStartupNote.Text = "Install WinGovernor in Program Files to start it with Windows.";
                }
                else
                {
                    ToggleStartWithWindows.IsEnabled = true;
                    ToggleStartWithWindows.IsChecked = _startupManager.IsGovernorStartupEnabled();
                    TxtStartupNote.Text = "Launch silently in the tray when you sign in to Windows.";
                }

                bool isInsider = TelemetryService.Current.Insider;
                if (App.IsPortableSession)
                {
                    ToggleAutoUpdate.IsEnabled = false;
                    ToggleAutoUpdate.IsChecked = false;
                    TxtAutoUpdateNote.Text = "Install WinGovernor in Program Files to enable automatic updates.";
                }
                else if (isInsider)
                {
                    ToggleAutoUpdate.IsEnabled = false;
                    ToggleAutoUpdate.IsChecked = false;
                    TxtAutoUpdateNote.Text = "Automatic updates apply only to verified Stable releases. Return to Stable to re-enable.";
                }
                else
                {
                    ToggleAutoUpdate.IsEnabled = true;
                    ToggleAutoUpdate.IsChecked = AppPreferences.AutoUpdate;
                    TxtAutoUpdateNote.Text = "Silently installs verified Stable releases while idle in the tray.";
                }

                TxtUpdateChannel.Text = isInsider ? "Insider" : "Stable";
                TxtUpdateChannelNote.Text = isInsider
                    ? "Receiving nightly Insider builds."
                    : "Receiving verified Stable releases.";
                BtnJoinInsider.Visibility = Visibility.Visible;
                BtnJoinInsider.Content = isInsider ? "Return to Stable" : "Join Insider";
                System.Windows.Automation.AutomationProperties.SetName(
                    BtnJoinInsider,
                    isInsider ? "Return to Stable update channel" : "Join Insider update channel");

                // Automation & Watchdogs
                ToggleAutoCleanRam.IsChecked = _ramOptimizer.AutoCleanEnabled;
                ToggleAutoTameCpu.IsChecked = _cpuOptimizer.AutoTameEnabled;
                ToggleAutoKillHung.IsChecked = _hungWatchdog.AutoKillEnabled;

                int hungTimeout = Math.Clamp(_hungWatchdog.AutoKillTimeoutSeconds, 5, 300);
                SliderAutoKillTimeout.Value = hungTimeout;
                SliderAutoKillTimeout.IsEnabled = _hungWatchdog.AutoKillEnabled;
                TxtAutoKillTimeout.Text = $"{hungTimeout} s";

                // Storage Scanner
                SliderMaxWorkers.Minimum = StorageScanOptions.MinWorkers;
                SliderMaxWorkers.Maximum = StorageScanOptions.MaxSupportedWorkers;
                int workers = AppPreferences.StorageMaxWorkers;
                SliderMaxWorkers.Value = workers;
                TxtMaxWorkers.Text = FormatWorkers(workers);

                int workerTimeout = AppPreferences.StorageWorkerTimeoutSeconds;
                SliderWorkerTimeout.Value = workerTimeout;
                TxtWorkerTimeout.Text = FormatTimeout(workerTimeout);

                // AI Advisor (optional, off by default)
                bool advisorEnabled = AppPreferences.AdvisorEnabled;
                ToggleAdvisorEnabled.IsChecked = advisorEnabled;
                TxtAdvisorBadge.Text = advisorEnabled ? "Enabled" : "Off by default";
                TxtAdvisorDisclosure.Text = StorageAdvisorConstants.ConsentDisclosure;
                ChkAdvisorConsent.IsChecked = AppPreferences.AdvisorConsentAccepted;
                TxtAdvisorBaseUrl.Text = AppPreferences.AdvisorBaseUrl;
                TxtAdvisorModel.Text = AppPreferences.AdvisorModel;

                int maxGroups = AppPreferences.AdvisorMaxGroupsPerRequest;
                SliderAdvisorMaxGroups.Value = maxGroups;
                TxtAdvisorMaxGroups.Text = maxGroups == 1 ? "1 group" : $"{maxGroups} groups";

                UpdateAdvisorKeyState();
                if (!advisorEnabled)
                    TxtAdvisorStatus.Text = "Advisor is disabled — zero network calls will be made.";

                // Local CLI & MCP Interface
                bool localIpcControlEnabled = AppPreferences.LocalIpcControlEnabled;
                ToggleLocalIpcControl.IsChecked = localIpcControlEnabled;
                TxtLocalIpcBadge.Text = localIpcControlEnabled ? "Enabled" : "Off by default";
            }
            finally
            {
                _isRefreshing = false;
            }
        }

        internal static string FormatWorkers(int workers) =>
            workers == 1 ? "1 worker" : $"{workers} workers";

        internal static string FormatTimeout(int seconds) =>
            $"{seconds} s ({seconds / 60.0:F1} min)";

        private void ToggleDarkTheme_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            AppTheme target = e.NewValue ? AppTheme.Dark : AppTheme.Light;
            if (ThemeService.Current != target)
            {
                ThemeService.Toggle();
                OnStatusNotification?.Invoke(target == AppTheme.Dark ? "Dark theme enabled." : "Light theme enabled.");
            }
        }

        private void RadPalette_Checked(object sender, RoutedEventArgs e)
        {
            if (_isRefreshing) return;
            AppPalette target = sender == RadPaletteBlue ? AppPalette.Blue : AppPalette.Clay;
            if (ThemeService.CurrentPalette != target)
            {
                ThemeService.SetPalette(target, persist: true);
                OnStatusNotification?.Invoke(target == AppPalette.Blue
                    ? "Blue color palette enabled."
                    : "Clay color palette enabled.");
            }
        }

        private void ToggleMinimizeToTray_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            if (!AppPreferences.TrySetMinimizeToTray(Microsoft.Win32.Registry.CurrentUser, AppPreferences.DefaultKeyPath, e.NewValue))
            {
                _isRefreshing = true;
                ToggleMinimizeToTray.IsChecked = !e.NewValue;
                _isRefreshing = false;
                OnStatusNotification?.Invoke("▲ Could not save Minimize to tray preference to the registry.");
                return;
            }
            OnMinimizeToTrayChanged?.Invoke(e.NewValue);
            OnStatusNotification?.Invoke(e.NewValue
                ? "Window will minimize to the system tray."
                : "Closing the window will exit WinGovernor.");
        }

        private void ToggleStartWithWindows_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing || App.IsPortableSession) return;
            OnStartWithWindowsRequested?.Invoke(e.NewValue);
            Refresh();
        }

        private void ToggleAutoUpdate_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing || App.IsPortableSession || TelemetryService.Current.Insider) return;
            if (!AppPreferences.TrySetAutoUpdate(Microsoft.Win32.Registry.CurrentUser, AppPreferences.DefaultKeyPath, e.NewValue))
            {
                _isRefreshing = true;
                ToggleAutoUpdate.IsChecked = !e.NewValue;
                _isRefreshing = false;
                OnStatusNotification?.Invoke("▲ Could not save Automatic updates preference to the registry.");
                return;
            }
            OnStatusNotification?.Invoke(e.NewValue
                ? "Automatic Stable updates enabled while idle in the tray."
                : "Automatic updates disabled. Use the title-bar button to update manually.");
        }

        private void BtnJoinInsider_Click(object sender, RoutedEventArgs e)
        {
            if (TelemetryService.Current.Insider)
            {
                OnLeaveInsiderRequested?.Invoke();
                return;
            }
            OnJoinInsiderRequested?.Invoke();
        }

        private void ToggleAutoCleanRam_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            _ramOptimizer.AutoCleanEnabled = e.NewValue;
            OnStatusNotification?.Invoke(e.NewValue
                ? "RAM auto-clean watchdog enabled."
                : "RAM auto-clean watchdog disabled.");
        }

        private void ToggleAutoTameCpu_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            _cpuOptimizer.AutoTameEnabled = e.NewValue;
            OnStatusNotification?.Invoke(e.NewValue
                ? "CPU EcoQoS auto-tame enabled."
                : "CPU EcoQoS auto-tame disabled.");
        }

        private void ToggleAutoKillHung_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            _hungWatchdog.AutoKillEnabled = e.NewValue;
            SliderAutoKillTimeout.IsEnabled = e.NewValue;
            OnStatusNotification?.Invoke(e.NewValue
                ? $"Auto-kill hung apps enabled ({_hungWatchdog.AutoKillTimeoutSeconds} s timeout)."
                : "Auto-kill hung apps disabled.");
        }

        private void SliderAutoKillTimeout_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtAutoKillTimeout == null) return;
            int seconds = Math.Clamp((int)Math.Round(e.NewValue), 5, 300);
            TxtAutoKillTimeout.Text = $"{seconds} s";
            if (_isRefreshing) return;
            _hungWatchdog.AutoKillTimeoutSeconds = seconds;
        }

        private void SliderMaxWorkers_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtMaxWorkers == null) return;
            int workers = Math.Clamp(
                (int)Math.Round(e.NewValue),
                StorageScanOptions.MinWorkers,
                StorageScanOptions.MaxSupportedWorkers);
            TxtMaxWorkers.Text = FormatWorkers(workers);
            if (_isRefreshing) return;
            AppPreferences.StorageMaxWorkers = workers;
        }

        private void SliderWorkerTimeout_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtWorkerTimeout == null) return;
            int seconds = Math.Clamp((int)Math.Round(e.NewValue), AppPreferences.MinTimeoutSeconds, AppPreferences.MaxTimeoutSeconds);
            TxtWorkerTimeout.Text = FormatTimeout(seconds);
            if (_isRefreshing) return;
            AppPreferences.StorageWorkerTimeoutSeconds = seconds;
        }

        private void ToggleAdvisorEnabled_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            AppPreferences.AdvisorEnabled = e.NewValue;
            TxtAdvisorBadge.Text = e.NewValue ? "Enabled" : "Off by default";
            TxtAdvisorStatus.Text = e.NewValue
                ? "Advisor enabled. Outbound calls occur only when you click Explain Unknown groups or Test connection."
                : "Advisor is disabled — zero network calls will be made.";
            OnStatusNotification?.Invoke(e.NewValue
                ? "Optional BYOK AI Advisor enabled."
                : "AI Advisor disabled (zero network calls).");
        }

        private void ChkAdvisorConsent_Changed(object sender, RoutedEventArgs e)
        {
            if (_isRefreshing) return;
            bool accepted = ChkAdvisorConsent.IsChecked == true;
            AppPreferences.AdvisorConsentAccepted = accepted;
        }

        private void TxtAdvisorEndpoint_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isRefreshing) return;
            AppPreferences.AdvisorBaseUrl = TxtAdvisorBaseUrl.Text;
            AppPreferences.AdvisorModel = TxtAdvisorModel.Text;
        }

        private void SliderAdvisorMaxGroups_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtAdvisorMaxGroups == null) return;
            int maxGroups = Math.Clamp(
                (int)Math.Round(e.NewValue),
                StorageAdvisorConstants.MinGroupsPerRequest,
                StorageAdvisorConstants.MaxGroupsPerRequest);
            TxtAdvisorMaxGroups.Text = maxGroups == 1 ? "1 group" : $"{maxGroups} groups";
            if (_isRefreshing) return;
            AppPreferences.AdvisorMaxGroupsPerRequest = maxGroups;
        }

        private void BtnSaveAdvisorKey_Click(object sender, RoutedEventArgs e)
        {
            string entered = PwdAdvisorApiKey.Password;
            if (string.IsNullOrWhiteSpace(entered))
            {
                TxtAdvisorStatus.Text = "Enter an API key before clicking Save key.";
                return;
            }

            try
            {
                _secretStore.SaveApiKey(entered);
                PwdAdvisorApiKey.Clear();
                UpdateAdvisorKeyState();
                TxtAdvisorStatus.Text = "API key encrypted with Windows DPAPI and saved.";
                OnStatusNotification?.Invoke("AI Advisor API key saved securely.");
            }
            catch (Exception ex)
            {
                TxtAdvisorStatus.Text = $"Unable to save API key ({ex.GetType().Name}).";
            }
        }

        private void BtnClearAdvisorKey_Click(object sender, RoutedEventArgs e)
        {
            _secretStore.ClearApiKey();
            PwdAdvisorApiKey.Clear();
            UpdateAdvisorKeyState();
            TxtAdvisorStatus.Text = "Saved API key cleared.";
            OnStatusNotification?.Invoke("AI Advisor API key cleared.");
        }

        private async void BtnTestAdvisorConnection_Click(object sender, RoutedEventArgs e)
        {
            AppPreferences.AdvisorBaseUrl = TxtAdvisorBaseUrl.Text;
            AppPreferences.AdvisorModel = TxtAdvisorModel.Text;

            var settings = new StorageAdvisorSettings(
                Enabled: AppPreferences.AdvisorEnabled,
                ConsentAccepted: ChkAdvisorConsent.IsChecked == true,
                BaseUrl: AppPreferences.AdvisorBaseUrl,
                Model: AppPreferences.AdvisorModel,
                MaxGroupsPerRequest: AppPreferences.AdvisorMaxGroupsPerRequest);

            string? keyOverride = string.IsNullOrWhiteSpace(PwdAdvisorApiKey.Password)
                ? null
                : PwdAdvisorApiKey.Password;

            BtnTestAdvisorConnection.IsEnabled = false;
            TxtAdvisorStatus.Text = "Testing connection...";
            try
            {
                var service = new StorageAiAdvisorService(SharedAdvisorHttpClient, _secretStore, () => settings);
                StorageAdvisorTestResult result = await service.TestConnectionAsync(settings, keyOverride);
                TxtAdvisorStatus.Text = result.Message;
                OnStatusNotification?.Invoke(result.Succeeded
                    ? "AI Advisor connection verified."
                    : $"AI Advisor test failed: {result.Message}");
            }
            finally
            {
                BtnTestAdvisorConnection.IsEnabled = true;
            }
        }

        private void UpdateAdvisorKeyState()
        {
            bool hasKey = _secretStore.HasApiKey();
            TxtAdvisorKeyState.Text = hasKey
                ? "API key stored (encrypted with Windows DPAPI, CurrentUser scope)."
                : "No API key stored.";
            BtnClearAdvisorKey.IsEnabled = hasKey;
        }

        private void ToggleLocalIpcControl_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isRefreshing) return;
            if (!AppPreferences.TrySetLocalIpcControlEnabled(
                    Microsoft.Win32.Registry.LocalMachine,
                    AppPreferences.MachineKeyPath,
                    e.NewValue))
            {
                _isRefreshing = true;
                ToggleLocalIpcControl.IsChecked = !e.NewValue;
                TxtLocalIpcBadge.Text = !e.NewValue ? "Enabled" : "Off by default";
                _isRefreshing = false;
                OnStatusNotification?.Invoke("▲ Could not save Local CLI & MCP control setting (administrator permissions required).");
                return;
            }

            TxtLocalIpcBadge.Text = e.NewValue ? "Enabled" : "Off by default";
            OnStatusNotification?.Invoke(e.NewValue
                ? "Local CLI & MCP runtime controls enabled."
                : "Local CLI & MCP runtime controls disabled (read-only telemetry remains active).");
        }
    }
}
