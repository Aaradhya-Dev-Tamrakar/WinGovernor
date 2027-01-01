using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WinGovernor.Controls;
using WinGovernor.Models;
using WinGovernor.Services;
using WinGovernor.Services.StartupOrchestration;

namespace WinGovernor.Views
{
    public sealed record StartupDecisionOption(StartupDecision Value, string Label);

    public sealed class StartupEntryRow : INotifyPropertyChanged
    {
        // Use List<T> (not C# 12 collection expressions): single-element <>z__ReadOnlySingleElementList<T>
        // throws InvalidCastException inside WPF Selector.FindItemWithValue's non-generic IList.IndexOf(object).
        public static readonly IReadOnlyList<StartupDecisionOption> EligibleOptions = new List<StartupDecisionOption>
        {
            new(StartupDecision.Undecided, "Undecided"),
            new(StartupDecision.StartAutomatically, "Keep (Auto Start)"),
            new(StartupDecision.LeaveUnderWindowsControl, "Defer (Windows Control)"),
            new(StartupDecision.OnDemand, "On-Demand (Disable Auto)"),
        };

        public static readonly IReadOnlyList<StartupDecisionOption> ProtectedOptions = new List<StartupDecisionOption>
        {
            new(StartupDecision.LeaveUnderWindowsControl, "Protected (Windows Control)"),
        };

        private StartupDecision _decision;

        public StartupEntryRow(StartupEntry entry, StartupDecision initialDecision)
        {
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
            _decision = entry.IsEligible ? initialDecision : StartupDecision.LeaveUnderWindowsControl;
        }

        public StartupEntry Entry { get; }
        public string EntryId => Entry.EntryId;
        public string DisplayName => Entry.DisplayName;
        public string Location => Entry.Location;
        public bool IsEditable => Entry.IsEligible;

        public string SourceLabel => Entry.Source switch
        {
            StartupEntrySource.WindowsService => "SERVICE",
            StartupEntrySource.RegistryRunCurrentUser => "HKCU RUN",
            StartupEntrySource.RegistryRunLocalMachine => "HKLM RUN",
            StartupEntrySource.StartupFolderCurrentUser => "USER FOLDER",
            StartupEntrySource.StartupFolderCommon => "COMMON FOLDER",
            StartupEntrySource.ScheduledTask => "TASK",
            StartupEntrySource.PackagedStartupTask => "PACKAGED",
            _ => "STARTUP",
        };

        public string EligibilityLabel => Entry.IsEligible
            ? "Eligible"
            : $"Protected: {Entry.ProtectionReason}";

        public IReadOnlyList<StartupDecisionOption> AvailableDecisions =>
            Entry.IsEligible ? EligibleOptions : ProtectedOptions;

        public StartupDecision Decision
        {
            get => _decision;
            set
            {
                if (!Entry.IsEligible) return;
                if (_decision == value) return;
                _decision = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanLaunchOnDemand));
            }
        }

        public Visibility CanLaunchOnDemand =>
            Entry.IsEligible && _decision == StartupDecision.OnDemand ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public partial class StartupAndTweaksView : UserControl
    {
        private readonly StartupManagerService _startupManager;
        private readonly SystemTweakService _systemTweaks;
        private readonly StartupInventoryService _inventoryService;
        private readonly StartupReviewGate _reviewGate;
        private readonly StartupSnapshotManager _snapshotManager;
        private readonly OnDemandDependencyLauncher _dependencyLauncher;
        private readonly Func<string, OnDemandLaunchProfile?> _profileResolver;

        private List<TweakItem> _tweaks = new();
        private StartupInventorySnapshot? _latestInventory;
        private readonly ObservableCollection<StartupEntryRow> _startupRows = new();
        private bool _isSyncingNovaToggle = false;
        private bool _isBindingTweaks = false;

        public event Action<string>? OnStatusNotification;

        public StartupAndTweaksView(StartupManagerService startupManager, SystemTweakService systemTweaks)
            : this(startupManager, systemTweaks, null, null, null, null, null)
        {
        }

        internal StartupAndTweaksView(
            StartupManagerService startupManager,
            SystemTweakService systemTweaks,
            StartupInventoryService? inventoryService,
            StartupReviewGate? reviewGate,
            StartupSnapshotManager? snapshotManager,
            OnDemandDependencyLauncher? dependencyLauncher,
            Func<string, OnDemandLaunchProfile?>? profileResolver = null)
        {
            InitializeComponent();
            _startupManager = startupManager;
            _systemTweaks = systemTweaks;
            _reviewGate = reviewGate ?? new StartupReviewGate();

            var snapshotStore = FileStartupSnapshotStore.CreateProtected(Program.DefaultStartupSnapshotPath);
            _snapshotManager = snapshotManager ?? new StartupSnapshotManager(
                snapshotStore,
                new Program.WindowsStartupStateMutator(),
                _reviewGate);
            _inventoryService = inventoryService ?? StartupInventoryService.CreateDefault(snapshotStore);
            _dependencyLauncher = dependencyLauncher ?? new OnDemandDependencyLauncher(
                new Program.WindowsServiceControlAdapter(),
                new Program.WindowsProcessLauncher(),
                snapshotStore);
            _profileResolver = profileResolver ?? (id => Program.ResolveDefaultProfile(id));

            IcStartupEntries.ItemsSource = _startupRows;

            _startupManager.OnGovernorStartupChanged += (enabled) =>
            {
                Dispatcher.Invoke(() =>
                {
                    _isSyncingNovaToggle = true;
                    ToggleGovernorStartup.IsChecked = enabled;
                    _isSyncingNovaToggle = false;
                });
            };

            LoadData();
            RefreshStartupSummary();
        }

        public void LoadData()
        {
            _isBindingTweaks = true;
            try
            {
                _tweaks = _systemTweaks.GetTweaks();
                IcTweaks.ItemsSource = _tweaks;
            }
            finally
            {
                _isBindingTweaks = false;
            }

            _isSyncingNovaToggle = true;
            ToggleGovernorStartup.IsChecked = _startupManager.IsGovernorStartupEnabled();
            _isSyncingNovaToggle = false;
        }

        private void TweakToggle_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isBindingTweaks) return;
            if (sender is ToggleSwitch ts && ts.IsLoaded && ts.Tag is string tweakId)
            {
                var item = _tweaks.Find(t => t.Id == tweakId);
                if (item != null && item.IsApplied == e.NewValue && e.OldValue == e.NewValue) return;
                if (!e.NewValue && !_systemTweaks.HasOriginals(tweakId) && !ConfirmRevertToDefaults(item?.Title ?? tweakId))
                {
                    ResetToggle(ts, true);
                    return;
                }

                var result = e.NewValue ? _systemTweaks.ApplyTweak(tweakId) : _systemTweaks.RevertTweak(tweakId);
                ReportTweak(tweakId, e.NewValue ? "apply" : "revert", result);
                if (result.Ok)
                {
                    OnStatusNotification?.Invoke(e.NewValue ? $"Applied: {item?.Title}" : $"Reverted: {item?.Title}");
                }
                else
                {
                    OnStatusNotification?.Invoke($"▲ Could not {(e.NewValue ? "apply" : "revert")} {item?.Title}: {result.Error}");
                    ResetToggle(ts, !e.NewValue);
                }
            }
        }

        /// <summary>The tweak id, action and success only. The error text can hold paths, so just its type is sent.</summary>
        private static void ReportTweak(string id, string action, TweakResult result)
        {
            TelemetryService.Current.Count($"tweak.{action}");
            TelemetryService.Current.Track("tweak", new() { ["id"] = id, ["action"] = action, ["ok"] = result.Ok, ["error"] = result.ErrorType });
        }

        /// <summary>Puts the switch back without treating that as another click.</summary>
        private void ResetToggle(ToggleSwitch ts, bool value)
        {
            _isBindingTweaks = true;
            try { ts.IsChecked = value; }
            finally { _isBindingTweaks = false; }
        }

        private static bool ConfirmRevertToDefaults(string title) => MessageBox.Show(
            $"\"{title}\" was already on before WinGovernor started saving original settings, so the earlier values are unknown.\n\nTurn it off using typical defaults?",
            "Original settings unknown", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        private void BtnApplyAll_Click(object sender, RoutedEventArgs e)
        {
            int applied = 0;
            var failed = new List<string>();
            _isBindingTweaks = true;
            try
            {
                foreach (var tweak in _tweaks)
                {
                    if (!tweak.IsApplied)
                    {
                        var result = _systemTweaks.ApplyTweak(tweak.Id);
                        ReportTweak(tweak.Id, "apply", result);
                        if (result.Ok)
                        {
                            tweak.IsApplied = true;
                            applied++;
                        }
                        else
                        {
                            failed.Add($"{tweak.Title}: {result.Error}");
                        }
                    }
                }
                IcTweaks.ItemsSource = null;
                IcTweaks.ItemsSource = _tweaks;
            }
            finally
            {
                _isBindingTweaks = false;
            }

            if (failed.Count > 0)
            {
                OnStatusNotification?.Invoke($"▲ Applied {applied} tweaks; {failed.Count} failed. {failed[0]}");
            }
            else
            {
                OnStatusNotification?.Invoke($"Applied {applied} recommended tweaks.");
            }
        }

        private void BtnRevertAll_Click(object sender, RoutedEventArgs e)
        {
            int reverted = 0;
            int skipped = 0;
            var failed = new List<string>();
            _isBindingTweaks = true;
            try
            {
                foreach (var tweak in _tweaks)
                {
                    if (!_systemTweaks.HasOriginals(tweak.Id))
                    {
                        if (tweak.IsApplied) skipped++;
                        continue;
                    }
                    var result = _systemTweaks.RevertTweak(tweak.Id);
                    ReportTweak(tweak.Id, "revert", result);
                    if (result.Ok) reverted++;
                    else failed.Add($"{tweak.Title}: {result.Error}");
                }
            }
            finally
            {
                _isBindingTweaks = false;
            }

            LoadData(); // an original value can itself count as applied, so re-read instead of assuming off

            string left = skipped > 0 ? $" {skipped} with no saved original left alone." : "";
            OnStatusNotification?.Invoke(failed.Count > 0
                ? $"▲ Reverted {reverted} tweaks; {failed.Count} failed. {failed[0]}"
                : $"Restored this PC's own settings for {reverted} tweaks.{left}");
        }

        private void ToggleGovernorStartup_CheckedChanged(object sender, RoutedPropertyChangedEventArgs<bool> e)
        {
            if (_isSyncingNovaToggle) return;
            if (_startupManager.IsGovernorStartupEnabled() != e.NewValue)
            {
                if (!_startupManager.SetGovernorStartup(e.NewValue))
                {
                    _isSyncingNovaToggle = true;
                    ToggleGovernorStartup.IsChecked = _startupManager.IsGovernorStartupEnabled();
                    _isSyncingNovaToggle = false;
                    OnStatusNotification?.Invoke(e.NewValue && !_startupManager.CanEnableGovernorStartup()
                        ? "Install WinGovernor in Program Files to start it with Windows."
                        : "WinGovernor could not change the Windows startup task.");
                    return;
                }
                OnStatusNotification?.Invoke(e.NewValue
                    ? "WinGovernor registered to start with Windows."
                    : "WinGovernor removed from Windows startup.");
            }
        }

        // ---------------------------------------------------------------------
        // Startup Orchestration (read-only scan, review gate, snapshot, launch)
        // ---------------------------------------------------------------------

        private async void BtnScanStartup_Click(object sender, RoutedEventArgs e)
        {
            BtnScanStartup.IsEnabled = false;
            TxtStartupSummary.Text = "Scanning Windows Services, Run keys, Startup folders, and Scheduled Tasks (read-only)...";
            try
            {
                var snapshot = await Task.Run(() => _inventoryService.CaptureReadOnlyInventory());
                var conflicts = _snapshotManager.DetectConflicts(
                    snapshot,
                    servicesIncludeTrackedManual: _inventoryService.TracksManagedManualServices);
                ApplyInventoryToRows(snapshot);
                ShowConflictBanner(conflicts);
                BorderStartupValidation.Visibility = Visibility.Collapsed;
                RefreshStartupSummary();
                OnStatusNotification?.Invoke($"Read-only startup scan found {snapshot.Entries.Count} entries.");
            }
            catch (Exception ex)
            {
                TxtStartupSummary.Text = $"Scan failed: {ex.Message}";
                OnStatusNotification?.Invoke($"▲ Startup scan failed: {ex.Message}");
            }
            finally
            {
                BtnScanStartup.IsEnabled = true;
            }
        }

        private void ApplyInventoryToRows(StartupInventorySnapshot snapshot)
        {
            _latestInventory = snapshot;
            var existingSnapshot = _snapshotManager.GetCurrentSnapshot();
            var appliedById = existingSnapshot?.AppliedEntries
                .ToDictionary(a => a.EntryId, a => a.Decision, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, StartupDecision>(StringComparer.OrdinalIgnoreCase);

            _startupRows.Clear();
            foreach (var entry in snapshot.Entries)
            {
                var initial = entry.IsEligible
                    ? (appliedById.TryGetValue(entry.EntryId, out var prev) ? prev : StartupDecision.Undecided)
                    : StartupDecision.LeaveUnderWindowsControl;
                _startupRows.Add(new StartupEntryRow(entry, initial));
            }
        }

        internal static StartupProfilePlan BuildProfilePlan(
            IEnumerable<StartupEntryRow> rows,
            string profileId = "user-reviewed",
            string name = "User Reviewed Startup Profile")
        {
            var decisions = new Dictionary<string, StartupDecision>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
                decisions[row.EntryId] = row.Entry.IsEligible
                    ? row.Decision
                    : StartupDecision.LeaveUnderWindowsControl;

            return new StartupProfilePlan(profileId, name, decisions);
        }

        private void BtnApplyStartupProfile_Click(object sender, RoutedEventArgs e)
        {
            if (_latestInventory == null)
            {
                ShowValidationBanner("Run Scan Inventory first before applying a startup profile.");
                OnStatusNotification?.Invoke("Run Scan Inventory first.");
                return;
            }

            var plan = BuildProfilePlan(_startupRows);
            var validation = _reviewGate.Validate(_latestInventory, plan);
            if (!validation.IsValid)
            {
                string summary = validation.Errors.Count <= 3
                    ? string.Join(" ", validation.Errors)
                    : $"{validation.UndecidedEntryIds.Count} eligible entry(ies) undecided, {validation.ProtectedOverrideEntryIds.Count} protected override(s). {validation.Errors[0]}";
                ShowValidationBanner(summary);
                OnStatusNotification?.Invoke($"▲ Review gate blocked apply: {validation.Errors.Count} issue(s).");
                return;
            }

            BorderStartupValidation.Visibility = Visibility.Collapsed;
            var result = _snapshotManager.ApplyProfile(_latestInventory, plan);
            if (result.Succeeded)
            {
                BorderStartupConflict.Visibility = Visibility.Collapsed;
                RefreshStartupSummary();
                OnStatusNotification?.Invoke($"Applied startup profile ({result.AppliedEntryIds.Count} managed changes). Original snapshot saved.");
            }
            else
            {
                ShowValidationBanner(result.ErrorMessage ?? "Profile apply failed.");
                RefreshStartupSummary();
                OnStatusNotification?.Invoke($"▲ Startup profile apply failed: {result.ErrorMessage}");
            }
        }

        private void BtnRestoreStartupSnapshot_Click(object sender, RoutedEventArgs e)
        {
            var recovery = _snapshotManager.RestoreOriginalStartup();
            if (recovery.Succeeded)
            {
                BorderStartupConflict.Visibility = Visibility.Collapsed;
                BorderStartupValidation.Visibility = Visibility.Collapsed;
                RefreshStartupSummary();
                OnStatusNotification?.Invoke(recovery.RestoredEntryIds.Count > 0
                    ? $"Restored {recovery.RestoredEntryIds.Count} original startup entries."
                    : "No active startup snapshot to restore.");
            }
            else
            {
                string detail = $"Restored {recovery.RestoredEntryIds.Count}, failed {recovery.FailedEntries.Count}. {recovery.RetainedRecordCount} recovery record(s) retained for retry.";
                ShowValidationBanner(detail);
                RefreshStartupSummary();
                OnStatusNotification?.Invoke($"▲ {detail}");
            }
        }

        private void BtnResolveConflicts_Click(object sender, RoutedEventArgs e)
        {
            _snapshotManager.ResolveConflicts();
            BorderStartupConflict.Visibility = Visibility.Collapsed;
            RefreshStartupSummary();
            OnStatusNotification?.Invoke("Startup conflicts acknowledged and paused launches cleared.");
        }

        private async void BtnLaunchManaged_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string entryId }) return;
            var profile = _profileResolver(entryId);
            if (profile == null)
            {
                OnStatusNotification?.Invoke($"No on-demand launch profile configured for '{entryId}'.");
                return;
            }

            var result = await _dependencyLauncher.LaunchAsync(profile);
            if (result.Succeeded)
                OnStatusNotification?.Invoke($"Launched '{profile.AppName}' (PID {result.ProcessId}).");
            else
                OnStatusNotification?.Invoke($"▲ Could not launch '{profile.AppName}': {result.ErrorMessage ?? result.FailureKind.ToString()}");
        }

        private void BtnCreateStartupShortcut_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string entryId }) return;

            var profile = _profileResolver(entryId);
            if (profile == null)
            {
                OnStatusNotification?.Invoke("No on-demand launch profile is configured for this entry.");
                return;
            }

            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                if (string.IsNullOrWhiteSpace(desktop))
                    throw new InvalidOperationException("Desktop folder is unavailable.");

                string safeName = string.Concat(profile.AppName.Select(character =>
                    Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim();
                if (string.IsNullOrWhiteSpace(safeName))
                    safeName = "On-demand app";

                string shortcutPath = Path.Combine(desktop, $"{safeName}.lnk");
                if (File.Exists(shortcutPath))
                {
                    var answer = MessageBox.Show(
                        $"A shortcut named '{safeName}.lnk' already exists on your Desktop.\n\nReplace it?",
                        "Replace existing shortcut",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question,
                        MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes)
                        return;
                }
                new StartupShortcutGenerator().CreateShortcut(profile, shortcutPath);
                OnStatusNotification?.Invoke($"Created on-demand shortcut for '{profile.AppName}'.");
            }
            catch (Exception ex)
            {
                OnStatusNotification?.Invoke($"▲ Could not create shortcut: {ex.GetType().Name}");
            }
        }

        private void StartupDecision_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RefreshStartupSummary();
        }

        private void ShowConflictBanner(StartupConflictReport report)
        {
            if (!report.HasConflicts && report.PausedEntryIds.Count == 0)
            {
                BorderStartupConflict.Visibility = Visibility.Collapsed;
                return;
            }

            string pausedText = report.PausedEntryIds.Count > 0
                ? $" Paused managed entries: {string.Join(", ", report.PausedEntryIds)}."
                : string.Empty;
            TxtStartupConflict.Text = $"{report.Conflicts.Count} drift/conflict item(s) detected.{pausedText}";
            BorderStartupConflict.Visibility = Visibility.Visible;
        }

        private void ShowValidationBanner(string message)
        {
            TxtStartupValidation.Text = message;
            BorderStartupValidation.Visibility = Visibility.Visible;
        }

        private void RefreshStartupSummary()
        {
            string snapshotNote;
            try
            {
                var snapshot = _snapshotManager.GetCurrentSnapshot();
                if (snapshot != null)
                {
                    snapshotNote = $"Snapshot: {snapshot.ApplyStatus} ({snapshot.Originals.Count} originals, {snapshot.PausedEntryIds.Count} paused).";
                }
                else if (Program.HasLegacyStartupSnapshot())
                {
                    snapshotNote = "Legacy LocalAppData snapshot ignored (untrusted path); re-scan and review to save to protected ProgramData storage.";
                }
                else
                {
                    snapshotNote = "No active snapshot.";
                }
            }
            catch (UnauthorizedAccessException)
            {
                snapshotNote = "Protected ProgramData snapshot store failed ACL verification.";
            }

            if (_latestInventory == null)
            {
                TxtStartupSummary.Text = $"No scan run yet. {snapshotNote}";
                return;
            }

            int total = _startupRows.Count;
            int eligible = _startupRows.Count(r => r.Entry.IsEligible);
            int protectedCount = total - eligible;
            int undecided = _startupRows.Count(r => r.Entry.IsEligible && r.Decision == StartupDecision.Undecided);
            TxtStartupSummary.Text = $"{total} entries scanned ({eligible} eligible, {protectedCount} protected, {undecided} undecided). {snapshotNote}";
        }
    }
}
