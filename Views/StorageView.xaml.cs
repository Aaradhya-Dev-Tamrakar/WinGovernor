using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Services;
using WinGovernor.Services.Storage;

namespace WinGovernor.Views
{
    public partial class StorageView : UserControl
    {
        internal enum CleanerWorkflowState
        {
            Idle,
            ManifestPreviewReady,
            ManifestApproved,
            Quarantined,
            RolledBack,
            Failed,
        }

        internal sealed record ClassificationRow(
            string RelativeLabel,
            string Owner,
            string Role,
            string Confidence,
            string ProtectedLabel,
            string LogicalSize,
            long LogicalBytes);

        internal sealed record PythonEnvironmentRow(
            string EnvironmentLabel,
            string FullPath,
            string DispositionLabel,
            string SafetyStatus,
            int ProjectCount,
            string LogicalSize,
            long LogicalBytes,
            bool IsCleanupCandidate)
        {
            private bool _isSelectedForReview;

            public bool IsSelectedForReview
            {
                get => _isSelectedForReview;
                set => _isSelectedForReview = IsCleanupCandidate && value;
            }
        }

        internal sealed record PythonEnvironmentExpansion(
            IReadOnlyList<(string RelativePath, string Category, string Reason)> Targets,
            bool WasCapped);

        internal sealed class DuplicateBuildRow
        {
            public string FileName { get; init; } = string.Empty;
            public string MatchLabel { get; init; } = string.Empty;
            public string SafetyStatus { get; init; } = string.Empty;
            public int CopyCount { get; init; }
            public long FileSizeBytes { get; init; }
            public string FileSize { get; init; } = "0 B";
            public long ReclaimableBytes { get; init; }
            public string ReclaimableSize { get; init; } = "0 B";
            public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();
            public IReadOnlyList<string> RelativePaths { get; init; } = Array.Empty<string>();
            public string? Sha256 { get; init; }
            public bool IsVerified { get; init; }
            public bool CanStageDuplicates { get; init; }
            public bool IsSelectedForReview { get; set; }
        }

        internal sealed record ManifestPreviewRow(
            string RelativePath,
            string Category,
            string Reason,
            string SizeLabel,
            string HashPreview);

        public event Action<string>? OnStatusNotification;

        private readonly StorageInventoryEngine _engine = new();
        private readonly PythonEnvironmentAnalyzer _pythonAnalyzer = new();
        private readonly DuplicateBuildAnalyzer _duplicateAnalyzer = new();
        private readonly ObservableCollection<ClassificationRow> _rows = new();
        private readonly ObservableCollection<PythonEnvironmentRow> _pythonEnvRows = new();
        private readonly ObservableCollection<DuplicateBuildRow> _duplicateRows = new();
        private readonly ObservableCollection<ManifestPreviewRow> _manifestRows = new();
        private readonly ObservableCollection<StorageQuarantineJournalSummary> _quarantineJournals = new();
        private readonly StorageQuarantineManager _quarantineManager = new();
        private readonly ObservableCollection<StorageAdvisorSuggestion> _advisorSuggestions = new();
        private static readonly HttpClient SharedAdvisorHttpClient = new() { Timeout = TimeSpan.FromSeconds(25) };
        private IReadOnlyList<StorageClassificationItem> _lastClassified = Array.Empty<StorageClassificationItem>();
        private string? _lastScanRoot;
        private StorageCleanupManifest? _currentManifest;
        private string? _activeJournalPath;
        private CleanerWorkflowState _workflowState = CleanerWorkflowState.Idle;
        private CancellationTokenSource? _activeScanCts;
        public bool IsScanning => _activeScanCts != null;
        internal CleanerWorkflowState WorkflowState => _workflowState;
        internal StorageCleanupManifest? CurrentManifest => _currentManifest;
        internal string? ActiveJournalPath => _activeJournalPath;
        private bool _isScanning;

        public StorageView()
        {
            InitializeComponent();
            GridClassifications.ItemsSource = _rows;
            GridPythonEnvs.ItemsSource = _pythonEnvRows;
            GridDuplicates.ItemsSource = _duplicateRows;
            GridManifestEntries.ItemsSource = _manifestRows;
            GridQuarantineJournals.ItemsSource = _quarantineJournals;
            ListAdvisorSuggestions.ItemsSource = _advisorSuggestions;
            RefreshQuarantineJournals();
            UpdateCleanerControls();
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes < 1024) return $"{bytes} B";
            string[] units = { "KB", "MB", "GB", "TB" };
            double value = bytes / 1024.0;
            int index = 0;
            while (value >= 1024.0 && index < units.Length - 1)
            {
                value /= 1024.0;
                index++;
            }
            return $"{value:F1} {units[index]}";
        }

        internal static string FormatElapsed(TimeSpan elapsed) =>
            elapsed.TotalSeconds >= 1.0
                ? $"{elapsed.TotalSeconds:F1} s"
                : $"{elapsed.TotalMilliseconds:F0} ms";

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Select folder for read-only storage preview",
                Multiselect = false,
            };
            if (dialog.ShowDialog() == true)
            {
                TxtFolderPath.Text = dialog.FolderName;
            }
        }

        private async void BtnScan_Click(object sender, RoutedEventArgs e)
        {
            string path = TxtFolderPath.Text.Trim();
            if (string.IsNullOrWhiteSpace(path))
            {
                TxtProgress.Text = "Please choose a folder before scanning.";
                return;
            }

            await RunPreviewScanAsync(path);
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            CancelActiveScan();
        }

        private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _isScanning)
            {
                CancelActiveScan();
                e.Handled = true;
            }
        }

        private void CancelActiveScan()
        {
            if (_activeScanCts == null || _activeScanCts.IsCancellationRequested) return;
            _activeScanCts.Cancel();
            TxtProgress.Text = "Cancelling scan and stopping workers...";
        }

        internal async Task RunPreviewScanAsync(
            string folderPath,
            StorageScanOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (_isScanning) return;

            options ??= AppPreferences.BuildScanOptions();
            _isScanning = true;
            _activeScanCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            TxtFolderPath.Text = folderPath;
            BtnScan.IsEnabled = false;
            BtnBrowse.IsEnabled = false;
            BtnCancel.IsEnabled = true;
            ScanProgressBar.IsIndeterminate = true;
            ScanProgressBar.Value = 0;
            TxtProgress.Text = $"Scanning with up to {options.MaxWorkers} workers...";
            BorderUncertainty.Visibility = Visibility.Collapsed;
            _rows.Clear();
            _pythonEnvRows.Clear();
            _duplicateRows.Clear();
            _advisorSuggestions.Clear();
            _lastClassified = Array.Empty<StorageClassificationItem>();
            _lastScanRoot = folderPath;
            ResetManifestPreview(clearJournal: false);
            ListAdvisorSuggestions.Visibility = Visibility.Collapsed;
            BtnExplainUnknowns.IsEnabled = false;
            GridClassifications.Visibility = Visibility.Collapsed;
            TxtEmptyClassifications.Visibility = Visibility.Visible;
            TxtEmptyClassifications.Text = "Scanning...";
            GridPythonEnvs.Visibility = Visibility.Collapsed;
            TxtEmptyPythonEnvs.Visibility = Visibility.Visible;
            TxtEmptyPythonEnvs.Text = "Scanning Python environments...";
            TxtPythonEnvCount.Text = "Scanning...";
            GridDuplicates.Visibility = Visibility.Collapsed;
            TxtEmptyDuplicates.Visibility = Visibility.Visible;
            TxtEmptyDuplicates.Text = "Scanning duplicate build artifacts...";
            TxtDuplicateCount.Text = "Scanning...";
            bool verifyHashes = ChkVerifyDuplicateHashes.IsChecked == true;

            var progress = new Progress<StorageScanProgress>(p =>
            {
                ScanProgressBar.IsIndeterminate = false;
                double pct = p.TotalWorkers > 0 ? (p.CompletedWorkers * 100.0) / p.TotalWorkers : 100.0;
                ScanProgressBar.Value = pct;
                TxtProgress.Text = $"Scanning with {p.TotalWorkers} workers... {p.CompletedWorkers} / {p.TotalWorkers} complete";
            });

            try
            {
                StorageInventorySummary summary = await _engine.ScanAsync(folderPath, options, progress, _activeScanCts.Token);
                IReadOnlyList<StorageClassificationItem> classified = await Task.Run(
                    () => StorageClassifier.ClassifyTopLevelGroups(folderPath, _activeScanCts.Token),
                    _activeScanCts.Token);
                IReadOnlyList<PythonEnvironmentRow> pythonEnvs = await Task.Run(
                    () => _pythonAnalyzer.Analyze(folderPath, context: null, _activeScanCts.Token)
                        .Select(f => MapPythonEnvironmentFinding(
                            f,
                            folderPath,
                            EstimateDirectoryBytesSafe(f.EnvironmentPath, _activeScanCts.Token)))
                        .OrderByDescending(static r => r.LogicalBytes)
                        .ToList(),
                    _activeScanCts.Token);
                IReadOnlyList<DuplicateBuildRow> duplicates = await Task.Run(
                    () => _duplicateAnalyzer.Analyze(
                            folderPath,
                            new DuplicateScanOptions { VerifyContentHash = verifyHashes },
                            _activeScanCts.Token)
                        .Select(f => MapDuplicateBuildFinding(f, folderPath))
                        .OrderByDescending(static r => r.ReclaimableBytes)
                        .ToList(),
                    _activeScanCts.Token);

                ApplyResults(summary, classified, pythonEnvs, duplicates, cancelled: false);
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = 100;
                TxtProgress.Text = summary.TimedOut
                    ? "Scan timed out — partial metadata shown."
                    : $"Scan complete ({summary.WorkersUsed} worker{(summary.WorkersUsed == 1 ? string.Empty : "s")}, {FormatElapsed(summary.Elapsed)}).";
                OnStatusNotification?.Invoke($"Storage preview ready: {FormatBytes(summary.TotalBytes)} across {summary.Files} files.");
            }
            catch (OperationCanceledException)
            {
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = 0;
                TxtProgress.Text = "Cancelled — all worker processes stopped.";
                TxtUncertainty.Text = "Scan was cancelled before completion. No files were modified.";
                BorderUncertainty.Visibility = Visibility.Visible;
                TxtEmptyClassifications.Text = "Scan cancelled.";
                OnStatusNotification?.Invoke("Storage scan cancelled.");
            }
            catch (StorageScanRefusedException ex)
            {
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = 0;
                TxtProgress.Text = ex.Message;
                TxtUncertainty.Text = "Starting folder was refused by safety exclusions (#154).";
                BorderUncertainty.Visibility = Visibility.Visible;
                TxtEmptyClassifications.Text = "No scan results.";
                OnStatusNotification?.Invoke($"▲ Storage scan refused: {ex.Message}");
            }
            catch (Exception ex)
            {
                ScanProgressBar.IsIndeterminate = false;
                ScanProgressBar.Value = 0;
                TxtProgress.Text = $"Scan failed ({ex.GetType().Name}).";
                TxtUncertainty.Text = "Scan could not complete. No files were modified.";
                BorderUncertainty.Visibility = Visibility.Visible;
                TxtEmptyClassifications.Text = "Scan failed.";
                OnStatusNotification?.Invoke($"▲ Storage scan failed: {ex.GetType().Name}");
            }
            finally
            {
                _activeScanCts.Dispose();
                _activeScanCts = null;
                BtnScan.IsEnabled = true;
                BtnBrowse.IsEnabled = true;
                BtnCancel.IsEnabled = false;
                _isScanning = false;
                UpdateCleanerControls();
            }
        }

        private void ApplyResults(
            StorageInventorySummary summary,
            IReadOnlyList<StorageClassificationItem> classified,
            IReadOnlyList<PythonEnvironmentRow> pythonEnvs,
            IReadOnlyList<DuplicateBuildRow> duplicates,
            bool cancelled)
        {
            TxtTotalSize.Text = FormatBytes(summary.TotalBytes);
            TxtCacheSize.Text = FormatBytes(summary.CacheBytes);
            TxtBuildSize.Text = FormatBytes(summary.BuildBytes);
            TxtEnvSize.Text = FormatBytes(summary.EnvBytes);

            TxtDirsCount.Text = summary.Directories.ToString("N0");
            TxtFilesCount.Text = summary.Files.ToString("N0");
            TxtExcludedCount.Text = summary.Excluded.ToString("N0");
            TxtErrorsCount.Text = summary.Errors.ToString("N0");
            TxtWorkersUsed.Text = summary.WorkersUsed.ToString();
            TxtElapsed.Text = FormatElapsed(summary.Elapsed);

            _rows.Clear();
            _lastClassified = classified;
            foreach (StorageClassificationItem item in classified.OrderByDescending(static i => i.LogicalBytes))
            {
                _rows.Add(new ClassificationRow(
                    RelativeLabel: item.RelativeLabel,
                    Owner: item.Classification.Owner,
                    Role: item.Classification.Role.ToString(),
                    Confidence: item.Classification.Confidence.ToString(),
                    ProtectedLabel: item.Classification.ProtectedSource ? "Yes" : "No",
                    LogicalSize: FormatBytes(item.LogicalBytes),
                    LogicalBytes: item.LogicalBytes));
            }

            bool hasRows = _rows.Count > 0;
            GridClassifications.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
            TxtEmptyClassifications.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
            if (!hasRows) TxtEmptyClassifications.Text = "No top-level groups found.";

            _pythonEnvRows.Clear();
            foreach (PythonEnvironmentRow env in pythonEnvs)
                _pythonEnvRows.Add(env);
            bool hasEnvs = _pythonEnvRows.Count > 0;
            GridPythonEnvs.Visibility = hasEnvs ? Visibility.Visible : Visibility.Collapsed;
            TxtEmptyPythonEnvs.Visibility = hasEnvs ? Visibility.Collapsed : Visibility.Visible;
            if (!hasEnvs) TxtEmptyPythonEnvs.Text = "No Python environments found in this folder.";
            int candidateEnvs = _pythonEnvRows.Count(static e => e.IsCleanupCandidate);
            TxtPythonEnvCount.Text = candidateEnvs > 0
                ? $"{_pythonEnvRows.Count} found ({candidateEnvs} cleanup candidate{(candidateEnvs == 1 ? string.Empty : "s")})"
                : $"{_pythonEnvRows.Count} found";

            _duplicateRows.Clear();
            foreach (DuplicateBuildRow dup in duplicates)
                _duplicateRows.Add(dup);
            bool hasDuplicates = _duplicateRows.Count > 0;
            GridDuplicates.Visibility = hasDuplicates ? Visibility.Visible : Visibility.Collapsed;
            TxtEmptyDuplicates.Visibility = hasDuplicates ? Visibility.Collapsed : Visibility.Visible;
            if (!hasDuplicates) TxtEmptyDuplicates.Text = "No duplicate build artifacts found in this folder.";
            long extraBytes = _duplicateRows.Sum(static d => d.ReclaimableBytes);
            TxtDuplicateCount.Text = hasDuplicates
                ? $"{_duplicateRows.Count} group{(_duplicateRows.Count == 1 ? string.Empty : "s")} ({FormatBytes(extraBytes)} extra)"
                : "0 groups found";

            UpdateCleanerControls();

            var notes = new List<string>();
            if (cancelled) notes.Add("Scan cancelled before completion.");
            if (summary.TimedOut) notes.Add("One or more workers timed out; totals may be incomplete.");
            if (summary.Excluded > 0) notes.Add($"{summary.Excluded:N0} entries excluded by safety policy (links, hidden/system, offline, or sensitive names).");
            if (summary.Errors > 0) notes.Add($"{summary.Errors:N0} entries could not be read.");
            int unknownCount = classified.Count(static i => i.Classification.Confidence == StorageConfidence.Unknown);
            if (unknownCount > 0) notes.Add($"{unknownCount} group{(unknownCount == 1 ? string.Empty : "s")} classified as Unknown due to missing owner/layout evidence.");
            notes.Add("Logical lengths do not account for NTFS compression, sparse files, or hard links.");

            TxtUncertainty.Text = string.Join(" ", notes);
            BorderUncertainty.Visibility = Visibility.Visible;

            bool advisorEnabled = AppPreferences.AdvisorEnabled;
            BtnExplainUnknowns.IsEnabled = advisorEnabled && unknownCount > 0;
            TxtAdvisorStatus.Text = !advisorEnabled
                ? "Off by default. Enable and configure in Settings to inspect Unknown group metadata."
                : unknownCount == 0
                    ? "No Unknown groups found in this scan."
                    : $"{unknownCount} Unknown group{(unknownCount == 1 ? string.Empty : "s")} ready for optional metadata explanation.";
        }

        internal static PythonEnvironmentRow MapPythonEnvironmentFinding(
            PythonEnvironmentFinding finding,
            string scanRoot,
            long logicalBytes)
        {
            (string dispositionLabel, string safetyStatus) = finding.Disposition switch
            {
                PythonEnvironmentDisposition.SuggestForCleanup => (
                    "Cleanup candidate",
                    "Safe to review — no active use or project link"),
                PythonEnvironmentDisposition.Shared => (
                    "Shared",
                    "Protected — shared across projects or central env folder"),
                PythonEnvironmentDisposition.InUse => (
                    "In use",
                    "Protected — active process, env var, PATH, or lockfile"),
                PythonEnvironmentDisposition.SingleProjectAssociated => (
                    "Project-linked",
                    "Protected — linked to a project directory"),
                _ => (
                    "Ambiguous",
                    "Review required — incomplete environment metadata"),
            };

            return new PythonEnvironmentRow(
                EnvironmentLabel: ToRelativeDisplayPath(scanRoot, finding.EnvironmentPath),
                FullPath: finding.EnvironmentPath,
                DispositionLabel: dispositionLabel,
                SafetyStatus: safetyStatus,
                ProjectCount: finding.AssociatedProjects.Count,
                LogicalSize: FormatBytes(logicalBytes),
                LogicalBytes: logicalBytes,
                IsCleanupCandidate: finding.IsCleanupSuggestion);
        }

        internal static PythonEnvironmentExpansion ExpandPythonEnvironmentTargets(
            string scanRoot,
            IEnumerable<PythonEnvironmentRow> selectedEnvironments,
            int fileCap = 5000)
        {
            if (fileCap <= 0)
                throw new ArgumentOutOfRangeException(nameof(fileCap));

            string normalizedRoot = StorageCleanupManifestBuilder.NormalizeRoot(scanRoot);
            var targets = new List<(string RelativePath, string Category, string Reason)>();
            bool wasCapped = false;

            foreach (PythonEnvironmentRow environment in selectedEnvironments)
            {
                if (!environment.IsCleanupCandidate || !environment.IsSelectedForReview)
                    continue;

                string environmentPath = Path.GetFullPath(environment.FullPath);
                string relativeEnvironmentPath = Path.GetRelativePath(normalizedRoot, environmentPath);
                if (Path.IsPathRooted(relativeEnvironmentPath)
                    || relativeEnvironmentPath == ".."
                    || relativeEnvironmentPath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || relativeEnvironmentPath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                    continue;

                string[] environmentSegments = relativeEnvironmentPath.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                if (environmentSegments.Length == 0 || environmentSegments.Any(StorageScanPolicy.IsExcludedName))
                    continue;

                string current = normalizedRoot;
                bool safeEnvironment = true;
                foreach (string segment in environmentSegments)
                {
                    current = Path.Combine(current, segment);
                    if (!StorageNativeMethods.TryGetFileAttributes(current, out uint attributes)
                        || (attributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) == 0
                        || StorageScanPolicy.IsBlockedAttributes(attributes, isDriveRoot: false))
                    {
                        safeEnvironment = false;
                        break;
                    }
                }
                if (!safeEnvironment || !string.Equals(current, environmentPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var pendingDirectories = new Stack<string>();
                pendingDirectories.Push(environmentPath);
                while (pendingDirectories.Count > 0)
                {
                    string directory = pendingDirectories.Pop();
                    IEnumerable<string> entries;
                    try
                    {
                        entries = Directory.EnumerateFileSystemEntries(directory).ToArray();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    foreach (string entryPath in entries)
                    {
                        string name = Path.GetFileName(entryPath);
                        if (StorageScanPolicy.IsExcludedName(name)
                            || !StorageNativeMethods.TryGetFileAttributes(entryPath, out uint attributes)
                            || StorageScanPolicy.IsBlockedAttributes(attributes, isDriveRoot: false))
                            continue;

                        if ((attributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0)
                        {
                            pendingDirectories.Push(entryPath);
                            continue;
                        }

                        if (targets.Count == fileCap)
                        {
                            wasCapped = true;
                            return new PythonEnvironmentExpansion(targets, wasCapped);
                        }

                        string relativePath = Path.GetRelativePath(normalizedRoot, entryPath);
                        targets.Add((
                            relativePath,
                            "python-env",
                            $"Python environment cleanup candidate: {environment.EnvironmentLabel}"));
                    }
                }
            }

            return new PythonEnvironmentExpansion(targets, wasCapped);
        }

        internal static DuplicateBuildRow MapDuplicateBuildFinding(
            DuplicateBuildFinding finding,
            string scanRoot)
        {
            bool isVerified = finding.MatchKind == DuplicateMatchKind.ContentHash;
            bool isProtected = finding.Classification?.ProtectedSource == true;
            string matchLabel = isVerified ? "SHA-256 verified" : "Size/name hint only";
            string safetyStatus = isProtected
                ? "Protected source — do not stage"
                : isVerified
                    ? "Verified duplicate — reviewable"
                    : "Hint only — verify SHA-256 first";
            long reclaimable = finding.Paths.Count > 1
                ? finding.SizeBytes * (finding.Paths.Count - 1)
                : 0;

            return new DuplicateBuildRow
            {
                FileName = finding.FileName,
                MatchLabel = matchLabel,
                SafetyStatus = safetyStatus,
                CopyCount = finding.Paths.Count,
                FileSizeBytes = finding.SizeBytes,
                FileSize = FormatBytes(finding.SizeBytes),
                ReclaimableBytes = reclaimable,
                ReclaimableSize = FormatBytes(reclaimable),
                Paths = finding.Paths,
                RelativePaths = finding.Paths.Select(p => ToRelativeDisplayPath(scanRoot, p)).ToList(),
                Sha256 = finding.Sha256,
                IsVerified = isVerified,
                CanStageDuplicates = isVerified && !isProtected && finding.Paths.Count > 1,
                IsSelectedForReview = false,
            };
        }

        private static string ToRelativeDisplayPath(string scanRoot, string fullPath)
        {
            try
            {
                string root = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(scanRoot));
                string target = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(fullPath));
                string relative = Path.GetRelativePath(root, target);
                return relative == "." ? Path.GetFileName(target) : relative;
            }
            catch
            {
                return fullPath;
            }
        }

        private static long EstimateDirectoryBytesSafe(string directoryPath, CancellationToken cancellationToken)
        {
            long total = 0;
            var stack = new Stack<string>();
            stack.Push(directoryPath);
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = stack.Pop();
                if (!StorageNativeMethods.TryGetFileAttributes(current, out uint dirAttrs)
                    || StorageScanPolicy.IsBlockedAttributes(dirAttrs, isDriveRoot: false))
                    continue;

                try
                {
                    foreach (string file in Directory.EnumerateFiles(current))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!StorageNativeMethods.TryGetFileAttributes(file, out uint attrs)
                            || StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false))
                            continue;
                        try { total += new FileInfo(file).Length; } catch { }
                    }

                    foreach (string sub in Directory.EnumerateDirectories(current))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (StorageNativeMethods.TryGetFileAttributes(sub, out uint subAttrs)
                            && !StorageScanPolicy.IsBlockedAttributes(subAttrs, isDriveRoot: false))
                            stack.Push(sub);
                    }
                }
                catch
                {
                }
            }
            return total;
        }

        internal StorageCleanupManifest BuildManifestPreview(
            string rootPath,
            IEnumerable<(string RelativePath, string Category, string Reason)> targets)
        {
            StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Build(rootPath, targets);
            _currentManifest = manifest;
            _manifestRows.Clear();
            foreach (StorageManifestEntry entry in manifest.Entries)
            {
                string hashPreview = entry.Identity.Sha256Hex.Length >= 12
                    ? entry.Identity.Sha256Hex[..12]
                    : entry.Identity.Sha256Hex;
                _manifestRows.Add(new ManifestPreviewRow(
                    RelativePath: entry.RelativePath,
                    Category: entry.Category,
                    Reason: entry.Reason,
                    SizeLabel: FormatBytes(entry.Identity.SizeBytes),
                    HashPreview: hashPreview));
            }

            ChkConfirmManifestReview.IsChecked = false;
            _workflowState = manifest.Entries.Count > 0
                ? CleanerWorkflowState.ManifestPreviewReady
                : CleanerWorkflowState.Idle;
            GridManifestEntries.Visibility = _manifestRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TxtManifestStatus.Text = _manifestRows.Count > 0
                ? $"Preview ready: {_manifestRows.Count} file{(_manifestRows.Count == 1 ? string.Empty : "s")} captured (unapproved). Review every entry and tick the confirmation box to enable approval."
                : "No eligible files were included in the manifest.";
            UpdateCleanerControls();
            return manifest;
        }

        internal bool ApproveCurrentManifest(bool reviewConfirmed)
        {
            if (!reviewConfirmed || _currentManifest == null || _currentManifest.Entries.Count == 0)
            {
                TxtManifestStatus.Text = "Approval blocked: review confirmation is required before approving a manifest.";
                UpdateCleanerControls();
                return false;
            }

            _currentManifest = StorageCleanupManifestBuilder.Approve(_currentManifest);
            _workflowState = CleanerWorkflowState.ManifestApproved;
            TxtManifestStatus.Text = $"Manifest approved ({_currentManifest.Entries.Count} file{(_currentManifest.Entries.Count == 1 ? string.Empty : "s")}). You may now quarantine these files reversibly.";
            UpdateCleanerControls();
            return true;
        }

        internal StorageQuarantineResult ExecuteQuarantine(
            string quarantineRoot,
            string journalPath,
            bool executionConfirmed)
        {
            if (!executionConfirmed)
            {
                return new StorageQuarantineResult(
                    Succeeded: false,
                    JournalPath: journalPath,
                    FinalState: StorageQuarantineJournalState.Failed,
                    MovedCount: 0,
                    RolledBackCount: 0,
                    Error: "Explicit user confirmation is required before quarantining files.",
                    DriftFindings: Array.Empty<StorageDriftFinding>());
            }

            if (_currentManifest == null || !_currentManifest.IsApproved)
            {
                return new StorageQuarantineResult(
                    Succeeded: false,
                    JournalPath: journalPath,
                    FinalState: StorageQuarantineJournalState.Failed,
                    MovedCount: 0,
                    RolledBackCount: 0,
                    Error: "Cannot quarantine without an explicitly reviewed and approved manifest.",
                    DriftFindings: Array.Empty<StorageDriftFinding>());
            }

            StorageQuarantineResult result = StorageQuarantineService.Quarantine(
                _currentManifest,
                quarantineRoot,
                journalPath);

            if (result.Succeeded)
            {
                _activeJournalPath = result.JournalPath;
                _workflowState = CleanerWorkflowState.Quarantined;
                TxtJournalLocation.Text = $"Recovery journal: {result.JournalPath}";
                TxtJournalLocation.Visibility = Visibility.Visible;
                TxtManifestStatus.Text = $"Quarantined {result.MovedCount} file{(result.MovedCount == 1 ? string.Empty : "s")} reversibly. Use Restore / Rollback to return them with identity verification.";
                OnStatusNotification?.Invoke($"Quarantined {result.MovedCount} file(s) with rollback journal.");
            }
            else
            {
                _workflowState = CleanerWorkflowState.Failed;
                TxtManifestStatus.Text = result.Error ?? "Quarantine failed.";
                OnStatusNotification?.Invoke($"▲ Quarantine failed: {TxtManifestStatus.Text}");
            }

            UpdateCleanerControls();
            return result;
        }

        internal StorageRollbackResult ExecuteRollback(string journalPath)
        {
            StorageRollbackResult result = StorageQuarantineService.Rollback(journalPath);
            if (result.Succeeded)
            {
                _workflowState = CleanerWorkflowState.RolledBack;
                TxtManifestStatus.Text = $"Rollback complete: {result.RestoredCount} restored, {result.AlreadyRestoredCount} already restored.";
                OnStatusNotification?.Invoke($"Storage rollback complete ({result.RestoredCount} restored).");
            }
            else
            {
                _workflowState = CleanerWorkflowState.Failed;
                TxtManifestStatus.Text = result.Error ?? "Rollback encountered errors.";
                OnStatusNotification?.Invoke($"▲ Storage rollback failed: {TxtManifestStatus.Text}");
            }

            UpdateCleanerControls();
            return result;
        }

        private void ResetManifestPreview(bool clearJournal)
        {
            _currentManifest = null;
            _manifestRows.Clear();
            GridManifestEntries.Visibility = Visibility.Collapsed;
            ChkConfirmManifestReview.IsChecked = false;
            if (clearJournal)
            {
                _activeJournalPath = null;
                TxtJournalLocation.Text = string.Empty;
                TxtJournalLocation.Visibility = Visibility.Collapsed;
                _workflowState = CleanerWorkflowState.Idle;
            }
            else if (_workflowState != CleanerWorkflowState.Quarantined)
            {
                _workflowState = CleanerWorkflowState.Idle;
            }
            UpdateCleanerControls();
        }

        private void UpdateCleanerControls()
        {
            bool hasManifestEntries = _currentManifest != null && _currentManifest.Entries.Count > 0;
            bool isPreview = _workflowState == CleanerWorkflowState.ManifestPreviewReady && hasManifestEntries;
            bool isApproved = _currentManifest?.IsApproved == true && _workflowState == CleanerWorkflowState.ManifestApproved;
            bool canRollback = !string.IsNullOrWhiteSpace(_activeJournalPath)
                && File.Exists(_activeJournalPath)
                && _workflowState is CleanerWorkflowState.Quarantined or CleanerWorkflowState.Failed;

            BtnBuildManifest.IsEnabled = !_isScanning
                && !string.IsNullOrWhiteSpace(_lastScanRoot)
                && (_duplicateRows.Any(static d => d.CanStageDuplicates)
                    || _pythonEnvRows.Any(static env => env.IsCleanupCandidate && env.IsSelectedForReview));
            ChkConfirmManifestReview.IsEnabled = isPreview;
            BtnApproveManifest.IsEnabled = isPreview && ChkConfirmManifestReview.IsChecked == true;
            BtnExecuteQuarantine.IsEnabled = isApproved;
            BtnRollback.IsEnabled = canRollback;
            TxtWorkflowState.Text = _workflowState switch
            {
                CleanerWorkflowState.Idle => "Idle",
                CleanerWorkflowState.ManifestPreviewReady => "Preview (Unapproved)",
                CleanerWorkflowState.ManifestApproved => "Approved",
                CleanerWorkflowState.Quarantined => "Quarantined",
                CleanerWorkflowState.RolledBack => "Rolled Back",
                CleanerWorkflowState.Failed => "Failed",
                _ => "Idle",
            };
        }

        private void ChkConfirmManifestReview_Changed(object sender, RoutedEventArgs e)
        {
            UpdateCleanerControls();
        }

        private void PythonEnvironmentReview_Changed(object sender, RoutedEventArgs e)
        {
            UpdateCleanerControls();
        }

        private void BtnBuildManifest_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_lastScanRoot)) return;
            var targets = new List<(string RelativePath, string Category, string Reason)>();
            foreach (DuplicateBuildRow row in _duplicateRows.Where(static d => d.IsSelectedForReview))
            {
                if (!row.CanStageDuplicates) continue;
                // Preserve the first copy and queue only extra verified copies for review.
                for (int i = 1; i < row.RelativePaths.Count; i++)
                {
                    targets.Add((
                        row.RelativePaths[i],
                        "duplicate-build",
                        $"Verified SHA-256 duplicate of {row.FileName}"));
                }
            }

            PythonEnvironmentExpansion expansion = ExpandPythonEnvironmentTargets(
                _lastScanRoot,
                _pythonEnvRows,
                fileCap: 5000);
            targets.AddRange(expansion.Targets);

            if (targets.Count == 0)
            {
                TxtManifestStatus.Text = "Select a SHA-256 verified duplicate group or a cleanup-candidate Python environment to prepare a manifest.";
                return;
            }

            try
            {
                BuildManifestPreview(_lastScanRoot, targets);
                if (expansion.WasCapped)
                {
                    TxtManifestStatus.Text += " Python environment expansion reached the 5,000-file safety cap; review the staged subset and prepare another batch if needed.";
                }
            }
            catch (Exception ex)
            {
                _workflowState = CleanerWorkflowState.Failed;
                TxtManifestStatus.Text = $"Could not build manifest preview: {ex.Message}";
                UpdateCleanerControls();
            }
        }

        private void RefreshQuarantineJournals()
        {
            _quarantineJournals.Clear();
            foreach (StorageQuarantineJournalSummary summary in _quarantineManager.DiscoverJournals())
                _quarantineJournals.Add(summary);
            TxtQuarantineStatus.Text = _quarantineJournals.Count == 0
                ? "No persisted quarantine journals found."
                : $"{_quarantineJournals.Count} persisted quarantine journal{(_quarantineJournals.Count == 1 ? string.Empty : "s")} found.";
            UpdateQuarantineActionButtons();
        }

        private void GridQuarantineJournals_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateQuarantineActionButtons();
        }

        private void UpdateQuarantineActionButtons()
        {
            var selected = GridQuarantineJournals.SelectedItem as StorageQuarantineJournalSummary;
            BtnPurgeSelectedQuarantine.IsEnabled = selected?.State == StorageQuarantineJournalState.Quarantined;
            BtnRestoreSelectedQuarantine.IsEnabled = selected != null
                && selected.State is not (StorageQuarantineJournalState.RolledBack or StorageQuarantineJournalState.Purged);
        }

        private void BtnRefreshQuarantine_Click(object sender, RoutedEventArgs e)
        {
            RefreshQuarantineJournals();
        }

        private void BtnRestoreSelectedQuarantine_Click(object sender, RoutedEventArgs e)
        {
            if (GridQuarantineJournals.SelectedItem is not StorageQuarantineJournalSummary selected)
            {
                TxtQuarantineStatus.Text = "Select a quarantine journal to restore.";
                return;
            }

            StorageRollbackResult result = _quarantineManager.RestoreJournal(selected.JournalPath);
            TxtQuarantineStatus.Text = result.Succeeded
                ? $"Restore complete: {result.RestoredCount} restored, {result.AlreadyRestoredCount} already restored."
                : result.Error ?? "Restore encountered errors.";
            RefreshQuarantineJournals();
        }

        private void BtnPurgeSelectedQuarantine_Click(object sender, RoutedEventArgs e)
        {
            if (GridQuarantineJournals.SelectedItem is not StorageQuarantineJournalSummary selected)
            {
                TxtQuarantineStatus.Text = "Select a quarantine journal to purge.";
                return;
            }

            MessageBoxResult firstConfirmation = MessageBox.Show(
                $"Permanently delete the quarantined files for manifest {selected.ManifestId}? This cannot be undone.",
                "Permanently purge quarantine",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (firstConfirmation != MessageBoxResult.Yes)
                return;

            MessageBoxResult finalConfirmation = MessageBox.Show(
                "Confirm permanent deletion. The quarantined files will not be recoverable.",
                "Confirm irreversible deletion",
                MessageBoxButton.YesNo,
                MessageBoxImage.Stop,
                MessageBoxResult.No);
            if (finalConfirmation != MessageBoxResult.Yes)
                return;

            StoragePurgeResult result = _quarantineManager.PurgeQuarantinedFiles(selected.JournalPath, purgeConfirmed: true);
            TxtQuarantineStatus.Text = result.Succeeded
                ? $"Permanently deleted {result.DeletedCount} file(s), {FormatBytes(result.DeletedBytes)}."
                : result.Error ?? "Permanent purge failed.";
            RefreshQuarantineJournals();
        }

        private void BtnApproveManifest_Click(object sender, RoutedEventArgs e)
        {
            ApproveCurrentManifest(ChkConfirmManifestReview.IsChecked == true);
        }

        private void BtnExecuteQuarantine_Click(object sender, RoutedEventArgs e)
        {
            if (_currentManifest == null || !_currentManifest.IsApproved) return;
            MessageBoxResult confirmation = MessageBox.Show(
                $"Move {_currentManifest.Entries.Count} reviewed file{(_currentManifest.Entries.Count == 1 ? string.Empty : "s")} to reversible quarantine?\n\nFiles are NOT permanently deleted and can be restored from the recovery journal.",
                "Confirm reversible quarantine",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmation != MessageBoxResult.Yes) return;

            string quarantineRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinGovernor",
                "StorageQuarantine");
            string journalPath = Path.Combine(
                quarantineRoot,
                "journals",
                $"{_currentManifest.ManifestId}.journal.json");
            ExecuteQuarantine(quarantineRoot, journalPath, executionConfirmed: true);
        }

        private void BtnRollback_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_activeJournalPath)) return;
            ExecuteRollback(_activeJournalPath);
        }

        private async void BtnExplainUnknowns_Click(object sender, RoutedEventArgs e)
        {
            BtnExplainUnknowns.IsEnabled = false;
            _advisorSuggestions.Clear();
            ListAdvisorSuggestions.Visibility = Visibility.Collapsed;
            TxtAdvisorStatus.Text = "Querying configured AI Advisor endpoint with Unknown metadata only...";
            try
            {
                var service = new StorageAiAdvisorService(SharedAdvisorHttpClient, new AdvisorSecretStore());
                StorageAdvisorResult result = await service.AnalyzeUnknownGroupsAsync(_lastClassified);
                TxtAdvisorStatus.Text = result.Message;
                foreach (StorageAdvisorSuggestion suggestion in result.Suggestions)
                    _advisorSuggestions.Add(suggestion);
                ListAdvisorSuggestions.Visibility = _advisorSuggestions.Count > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            finally
            {
                bool hasUnknowns = _lastClassified.Any(static i => i.Classification.Confidence == StorageConfidence.Unknown);
                BtnExplainUnknowns.IsEnabled = AppPreferences.AdvisorEnabled && hasUnknowns;
            }
        }
    }
}
