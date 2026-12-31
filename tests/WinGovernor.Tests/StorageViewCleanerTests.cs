using System.Windows;
using System.Windows.Controls;
using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Views;

namespace WinGovernor.Tests;

[Collection("WPF")]
public sealed class StorageViewCleanerTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _root;
    private readonly string _quarantineRoot;
    private readonly string _journalPath;

    public StorageViewCleanerTests()
    {
        string raw = Path.Combine(Path.GetTempPath(), $"wg-scu-{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        _sandbox = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(raw));
        _root = Path.Combine(_sandbox, "scan-root");
        _quarantineRoot = Path.Combine(_sandbox, "quarantine");
        _journalPath = Path.Combine(_sandbox, "journal.json");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_quarantineRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
                Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData(PythonEnvironmentDisposition.SuggestForCleanup, "Cleanup candidate", true)]
    [InlineData(PythonEnvironmentDisposition.Shared, "Shared", false)]
    [InlineData(PythonEnvironmentDisposition.InUse, "In use", false)]
    [InlineData(PythonEnvironmentDisposition.SingleProjectAssociated, "Project-linked", false)]
    [InlineData(PythonEnvironmentDisposition.Ambiguous, "Ambiguous", false)]
    public void MapPythonEnvironmentFinding_maps_disposition_and_cleanup_flag(
        PythonEnvironmentDisposition disposition,
        string expectedLabel,
        bool expectedCleanupCandidate)
    {
        string envPath = Path.Combine(_root, "envs", "sample-venv");
        var finding = new PythonEnvironmentFinding(
            EnvironmentPath: envPath,
            Disposition: disposition,
            AssociatedProjects: disposition == PythonEnvironmentDisposition.Shared ? ["p1", "p2"] : [],
            ActiveUseEvidence: [],
            Evidence: []);

        StorageView.PythonEnvironmentRow row = StorageView.MapPythonEnvironmentFinding(finding, _root, 2048);

        Assert.Equal(expectedLabel, row.DispositionLabel);
        Assert.Equal(expectedCleanupCandidate, row.IsCleanupCandidate);
        Assert.Equal("2.0 KB", row.LogicalSize);
        Assert.Equal(2048, row.LogicalBytes);
        Assert.Equal(Path.Combine("envs", "sample-venv"), row.EnvironmentLabel);
        Assert.False(string.IsNullOrWhiteSpace(row.SafetyStatus));
    }

    [Fact]
    public void MapDuplicateBuildFinding_gates_staging_on_verified_hash_and_non_protected_source()
    {
        string pathA = Path.Combine(_root, "projA", "build", "app.bin");
        string pathB = Path.Combine(_root, "projB", "build", "app.bin");

        var hintFinding = new DuplicateBuildFinding(
            FileName: "app.bin",
            SizeBytes: 1024,
            Paths: [pathA, pathB],
            MatchKind: DuplicateMatchKind.HintOnly,
            Sha256: null,
            Classification: null);
        StorageView.DuplicateBuildRow hintRow = StorageView.MapDuplicateBuildFinding(hintFinding, _root);

        Assert.False(hintRow.IsVerified);
        Assert.False(hintRow.CanStageDuplicates);
        Assert.False(hintRow.IsSelectedForReview);
        Assert.Equal("Size/name hint only", hintRow.MatchLabel);
        Assert.Equal(1024, hintRow.ReclaimableBytes);

        var protectedFinding = new DuplicateBuildFinding(
            FileName: "app.bin",
            SizeBytes: 1024,
            Paths: [pathA, pathB],
            MatchKind: DuplicateMatchKind.ContentHash,
            Sha256: new string('B', 64),
            Classification: new StorageClassificationResult("src", StorageArtifactRole.SourceCode, StorageConfidence.Confirmed, ProtectedSource: true, ["test"]));
        StorageView.DuplicateBuildRow protectedRow = StorageView.MapDuplicateBuildFinding(protectedFinding, _root);

        Assert.True(protectedRow.IsVerified);
        Assert.False(protectedRow.CanStageDuplicates);
        Assert.False(protectedRow.IsSelectedForReview);

        var verifiedFinding = new DuplicateBuildFinding(
            FileName: "app.bin",
            SizeBytes: 1024,
            Paths: [pathA, pathB],
            MatchKind: DuplicateMatchKind.ContentHash,
            Sha256: new string('C', 64),
            Classification: new StorageClassificationResult("build", StorageArtifactRole.GeneratedOutput, StorageConfidence.Confirmed, ProtectedSource: false, ["test"]));
        StorageView.DuplicateBuildRow verifiedRow = StorageView.MapDuplicateBuildFinding(verifiedFinding, _root);

        Assert.True(verifiedRow.IsVerified);
        Assert.True(verifiedRow.CanStageDuplicates);
        Assert.False(verifiedRow.IsSelectedForReview);
        Assert.Equal("SHA-256 verified", verifiedRow.MatchLabel);
        Assert.Equal("1.0 KB", verifiedRow.ReclaimableSize);
    }

    [Fact]
    public void Scan_surfaces_analyzers_without_creating_manifest_or_modifying_files()
    {
        string venvDir = Path.Combine(_root, "orphan-venv");
        string scriptsDir = Path.Combine(venvDir, "Scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(Path.Combine(venvDir, "pyvenv.cfg"), "home = C:\\Python\n");
        File.WriteAllBytes(Path.Combine(scriptsDir, "python.exe"), new byte[128]);

        string buildA = Path.Combine(_root, "appA", "build");
        string buildB = Path.Combine(_root, "appB", "build");
        Directory.CreateDirectory(buildA);
        Directory.CreateDirectory(buildB);
        byte[] payload = Enumerable.Repeat((byte)0x5A, 512).ToArray();
        File.WriteAllBytes(Path.Combine(buildA, "bundle.dat"), payload);
        File.WriteAllBytes(Path.Combine(buildB, "bundle.dat"), payload);

        WpfTestHost.RunAsync(async () =>
        {
            var view = new StorageView();
            Assert.IsType<CheckBox>(view.FindName("ChkVerifyDuplicateHashes")).IsChecked = true;

            await view.RunPreviewScanAsync(_root, new StorageScanOptions { MaxWorkers = 1 });

            var pyGrid = Assert.IsType<DataGrid>(view.FindName("GridPythonEnvs"));
            var dupGrid = Assert.IsType<DataGrid>(view.FindName("GridDuplicates"));
            Assert.Equal(Visibility.Visible, pyGrid.Visibility);
            Assert.Single(pyGrid.Items);
            Assert.Equal(Visibility.Visible, dupGrid.Visibility);
            Assert.Single(dupGrid.Items);

            Assert.Equal(StorageView.CleanerWorkflowState.Idle, view.WorkflowState);
            Assert.Null(view.CurrentManifest);
            Assert.False(Assert.IsType<Button>(view.FindName("BtnExecuteQuarantine")).IsEnabled);
            Assert.False(Assert.IsType<Button>(view.FindName("BtnApproveManifest")).IsEnabled);
            Assert.False(Assert.IsType<Button>(view.FindName("BtnRollback")).IsEnabled);
            Assert.True(Assert.IsType<Button>(view.FindName("BtnBuildManifest")).IsEnabled);
        });
    }

    [Fact]
    public void Manifest_approval_and_quarantine_are_gated_by_explicit_review_and_confirmation()
    {
        string buildA = Path.Combine(_root, "dupA", "build");
        string buildB = Path.Combine(_root, "dupB", "build");
        Directory.CreateDirectory(buildA);
        Directory.CreateDirectory(buildB);
        string copyA = Path.Combine(buildA, "artifact.bin");
        string copyB = Path.Combine(buildB, "artifact.bin");
        File.WriteAllText(copyA, "same-payload-bytes");
        File.WriteAllText(copyB, "same-payload-bytes");

        WpfTestHost.Run(() =>
        {
            var view = new StorageView();
            string relB = Path.GetRelativePath(_root, copyB);

            StorageCleanupManifest manifest = view.BuildManifestPreview(
                _root,
                [(relB, "duplicate-build", "Verified duplicate")]);

            Assert.False(manifest.IsApproved);
            Assert.Equal(StorageView.CleanerWorkflowState.ManifestPreviewReady, view.WorkflowState);
            Assert.True(Assert.IsType<CheckBox>(view.FindName("ChkConfirmManifestReview")).IsEnabled);
            Assert.False(Assert.IsType<Button>(view.FindName("BtnApproveManifest")).IsEnabled);
            Assert.False(Assert.IsType<Button>(view.FindName("BtnExecuteQuarantine")).IsEnabled);

            // Cannot quarantine unapproved manifest even if executionConfirmed is true.
            StorageQuarantineResult unapprovedAttempt = view.ExecuteQuarantine(_quarantineRoot, _journalPath, executionConfirmed: true);
            Assert.False(unapprovedAttempt.Succeeded);
            Assert.True(File.Exists(copyB));

            // Cannot approve without explicit review confirmation.
            Assert.False(view.ApproveCurrentManifest(reviewConfirmed: false));
            Assert.Equal(StorageView.CleanerWorkflowState.ManifestPreviewReady, view.WorkflowState);

            // Ticking confirmation enables approval.
            Assert.IsType<CheckBox>(view.FindName("ChkConfirmManifestReview")).IsChecked = true;
            Assert.True(Assert.IsType<Button>(view.FindName("BtnApproveManifest")).IsEnabled);

            Assert.True(view.ApproveCurrentManifest(reviewConfirmed: true));
            Assert.Equal(StorageView.CleanerWorkflowState.ManifestApproved, view.WorkflowState);
            Assert.True(Assert.IsType<Button>(view.FindName("BtnExecuteQuarantine")).IsEnabled);

            // Cannot quarantine without explicit execution confirmation.
            StorageQuarantineResult unconfirmedAttempt = view.ExecuteQuarantine(_quarantineRoot, _journalPath, executionConfirmed: false);
            Assert.False(unconfirmedAttempt.Succeeded);
            Assert.True(File.Exists(copyB));

            // Confirmed quarantine moves only the reviewed duplicate copy and persists journal.
            StorageQuarantineResult qResult = view.ExecuteQuarantine(_quarantineRoot, _journalPath, executionConfirmed: true);
            Assert.True(qResult.Succeeded);
            Assert.Equal(1, qResult.MovedCount);
            Assert.Equal(StorageView.CleanerWorkflowState.Quarantined, view.WorkflowState);
            Assert.True(File.Exists(copyA));
            Assert.False(File.Exists(copyB));
            Assert.True(File.Exists(_journalPath));
            Assert.True(Assert.IsType<Button>(view.FindName("BtnRollback")).IsEnabled);

            // Rollback restores exact bytes and transitions to RolledBack.
            StorageRollbackResult rResult = view.ExecuteRollback(_journalPath);
            Assert.True(rResult.Succeeded);
            Assert.Equal(1, rResult.RestoredCount);
            Assert.Equal(StorageView.CleanerWorkflowState.RolledBack, view.WorkflowState);
            Assert.True(File.Exists(copyB));
            Assert.Equal("same-payload-bytes", File.ReadAllText(copyB));
            Assert.False(Assert.IsType<Button>(view.FindName("BtnRollback")).IsEnabled);
        });
    }

    [Fact]
    public void Drift_after_manifest_approval_transitions_to_failed_without_moving_files()
    {
        string buildDir = Path.Combine(_root, "drift", "build");
        Directory.CreateDirectory(buildDir);
        string target = Path.Combine(buildDir, "output.bin");
        File.WriteAllText(target, "original-content");

        WpfTestHost.Run(() =>
        {
            var view = new StorageView();
            string rel = Path.GetRelativePath(_root, target);
            view.BuildManifestPreview(_root, [(rel, "duplicate-build", "Verified duplicate")]);
            Assert.True(view.ApproveCurrentManifest(reviewConfirmed: true));

            File.WriteAllText(target, "mutated-after-approval");

            StorageQuarantineResult result = view.ExecuteQuarantine(_quarantineRoot, _journalPath, executionConfirmed: true);
            Assert.False(result.Succeeded);
            Assert.Equal(0, result.MovedCount);
            Assert.Equal(StorageView.CleanerWorkflowState.Failed, view.WorkflowState);
            Assert.True(File.Exists(target));
        });
    }
}
