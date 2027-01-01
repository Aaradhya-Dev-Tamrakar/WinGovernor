using WinGovernor.Models;
using WinGovernor.Services.Storage;
using WinGovernor.Views;

namespace WinGovernor.Tests;

public sealed class StorageQuarantineManagerTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), $"wg-qm-{Guid.NewGuid():N}");

    public StorageQuarantineManagerTests()
    {
        Directory.CreateDirectory(_sandbox);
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

    [Fact]
    public void DiscoverJournals_finds_sessions_replays_progress_and_skips_corrupt_files()
    {
        string journalsDirectory = Path.Combine(_sandbox, "journals");
        string sessionOne = Path.Combine(journalsDirectory, "session-one");
        string sessionTwo = Path.Combine(journalsDirectory, "session-two");
        Directory.CreateDirectory(sessionOne);
        Directory.CreateDirectory(sessionTwo);

        string journalOnePath = Path.Combine(sessionOne, "one.json");
        string journalTwoPath = Path.Combine(sessionTwo, "two.json");
        StorageQuarantineJournal journalOne = CreateJournal(journalOnePath, "one", StorageQuarantineJournalState.Moving);
        StorageQuarantineJournal journalTwo = CreateJournal(journalTwoPath, "two", StorageQuarantineJournalState.Quarantined);
        File.WriteAllText(journalOnePath + ".log",
            $"{{\"journalId\":\"{journalOne.JournalId}\",\"index\":0,\"moved\":true,\"updatedUtc\":\"{DateTimeOffset.UtcNow:O}\"}}{Environment.NewLine}");
        File.WriteAllText(Path.Combine(journalsDirectory, "corrupt.json"), "{not json");

        IReadOnlyList<StorageQuarantineJournalSummary> summaries =
            new StorageQuarantineManager(journalsDirectory).DiscoverJournals();

        Assert.Equal(2, summaries.Count);
        Assert.Contains(summaries, summary =>
            summary.ManifestId == "manifest-one"
            && summary.State == StorageQuarantineJournalState.Moving
            && summary.MovedCount == 1
            && summary.EntryCount == 1
            && summary.TotalBytes == 6);
        Assert.Contains(summaries, summary =>
            summary.ManifestId == "manifest-two"
            && summary.State == StorageQuarantineJournalState.Quarantined);
    }

    [Fact]
    public void RestoreJournal_restores_file_and_verifies_original_identity()
    {
        (StorageQuarantineJournal journal, string journalPath, string originalPath, _) =
            CreateQuarantinedFile("restore", "identity-verified-content");

        Assert.False(File.Exists(originalPath));
        StorageRollbackResult result = new StorageQuarantineManager(Path.GetDirectoryName(journalPath)!)
            .RestoreJournal(journalPath);

        Assert.True(result.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, result.FinalState);
        Assert.Equal("identity-verified-content", File.ReadAllText(originalPath));
        StorageQuarantineJournal restoredJournal = StorageQuarantineService.LoadJournal(journalPath);
        Assert.Equal(journal.JournalId, restoredJournal.JournalId);
        Assert.True(restoredJournal.Entries[0].RolledBack);
    }

    [Fact]
    public void PurgeQuarantinedFiles_requires_confirmation_and_quarantined_state()
    {
        (_, string journalPath, string originalPath, string quarantinePath) =
            CreateQuarantinedFile("guarded", "do-not-delete-without-confirmation");
        var manager = new StorageQuarantineManager(Path.GetDirectoryName(journalPath)!);

        StoragePurgeResult unconfirmed = manager.PurgeQuarantinedFiles(journalPath, purgeConfirmed: false);
        Assert.False(unconfirmed.Succeeded);
        Assert.True(File.Exists(quarantinePath));

        StorageQuarantineJournal journal = StorageQuarantineService.LoadJournal(journalPath);
        journal.State = StorageQuarantineJournalState.Moving;
        StorageQuarantineService.SaveJournal(journal, journalPath);

        StoragePurgeResult wrongState = manager.PurgeQuarantinedFiles(journalPath, purgeConfirmed: true);
        Assert.False(wrongState.Succeeded);
        Assert.True(File.Exists(quarantinePath));
        Assert.False(File.Exists(originalPath));
    }

    [Fact]
    public void PurgeQuarantinedFiles_refuses_escape_and_purges_valid_quarantined_files()
    {
        (_, string escapeJournalPath, _, string escapeQuarantinePath) =
            CreateQuarantinedFile("escape", "outside-bucket-must-survive");
        string outsidePath = Path.Combine(_sandbox, "outside.txt");
        File.WriteAllText(outsidePath, "outside");
        StorageQuarantineJournal escapeJournal = StorageQuarantineService.LoadJournal(escapeJournalPath);
        escapeJournal.Entries[0] = new StorageQuarantineEntryRecord
        {
            RelativePath = @"..\outside.txt",
            OriginalFullPath = escapeJournal.Entries[0].OriginalFullPath,
            QuarantineFullPath = outsidePath,
            Identity = escapeJournal.Entries[0].Identity,
            Moved = true,
        };
        StorageQuarantineService.SaveJournal(escapeJournal, escapeJournalPath);

        StoragePurgeResult escaped = new StorageQuarantineManager(Path.GetDirectoryName(escapeJournalPath)!)
            .PurgeQuarantinedFiles(escapeJournalPath, purgeConfirmed: true);
        Assert.False(escaped.Succeeded);
        Assert.True(File.Exists(outsidePath));
        Assert.True(File.Exists(escapeQuarantinePath));

        (_, string validJournalPath, string validOriginalPath, string validQuarantinePath) =
            CreateQuarantinedFile("valid", "permanently-purged-content");
        string quarantineBucket = StorageQuarantineService.LoadJournal(validJournalPath).QuarantineRootPath;
        StorageQuarantineJournal validJournal = StorageQuarantineService.LoadJournal(validJournalPath);
        File.WriteAllText(validJournalPath + ".log",
            $"{{\"journalId\":\"{validJournal.JournalId}\",\"index\":0,\"moved\":true,\"rolledBack\":false,\"updatedUtc\":\"{DateTimeOffset.UtcNow:O}\"}}{Environment.NewLine}");

        // Reject journal outside the managed journals directory.
        StoragePurgeResult outsideJournal = new StorageQuarantineManager(Path.Combine(_sandbox, "other-journals"))
            .PurgeQuarantinedFiles(validJournalPath, purgeConfirmed: true);
        Assert.False(outsideJournal.Succeeded);
        Assert.True(File.Exists(validQuarantinePath));

        StoragePurgeResult purged = new StorageQuarantineManager(Path.GetDirectoryName(validJournalPath)!)
            .PurgeQuarantinedFiles(validJournalPath, purgeConfirmed: true);

        Assert.True(purged.Succeeded, purged.Error);
        Assert.Equal(1, purged.DeletedCount);
        Assert.Equal("permanently-purged-content".Length, purged.DeletedBytes);
        Assert.Equal(0, purged.FailedCount);
        Assert.False(File.Exists(validQuarantinePath));
        Assert.False(File.Exists(validOriginalPath));
        Assert.False(Directory.Exists(quarantineBucket));
        Assert.False(File.Exists(validJournalPath + ".log"));
        StorageQuarantineJournal purgedJournal = StorageQuarantineService.LoadJournal(validJournalPath);
        Assert.Equal(StorageQuarantineJournalState.Purged, purgedJournal.State);
        Assert.True(purgedJournal.Entries[0].Purged);
        Assert.False(purgedJournal.Entries[0].RolledBack);
        Assert.Contains("permanently purged", purgedJournal.LastError, StringComparison.OrdinalIgnoreCase);

        StorageRollbackResult rollbackPurged = StorageQuarantineService.Rollback(validJournalPath);
        Assert.False(rollbackPurged.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.Purged, rollbackPurged.FinalState);
    }

    [Fact]
    public void PurgeQuarantinedFiles_rejects_modified_quarantined_file_identity()
    {
        (_, string journalPath, _, string quarantinePath) =
            CreateQuarantinedFile("tampered", "original-content");
        File.WriteAllText(quarantinePath, "tampered-content");

        StoragePurgeResult result = new StorageQuarantineManager(Path.GetDirectoryName(journalPath)!)
            .PurgeQuarantinedFiles(journalPath, purgeConfirmed: true);

        Assert.False(result.Succeeded);
        Assert.True(File.Exists(quarantinePath));
    }

    [Fact]
    public void PythonEnvironmentExpansion_ignores_protected_environments_and_blocked_or_excluded_files()
    {
        string root = Path.Combine(_sandbox, "scan-root");
        string candidatePath = Path.Combine(root, "candidate-venv");
        string protectedPath = Path.Combine(root, "in-use-venv");
        Directory.CreateDirectory(candidatePath);
        Directory.CreateDirectory(protectedPath);
        string acceptedFile = Path.Combine(candidatePath, "library.py");
        string excludedFile = Path.Combine(candidatePath, "secret-config.json");
        string hiddenFile = Path.Combine(candidatePath, "hidden.py");
        File.WriteAllText(acceptedFile, "review me");
        File.WriteAllText(excludedFile, "sensitive");
        File.WriteAllText(hiddenFile, "blocked");
        File.SetAttributes(hiddenFile, File.GetAttributes(hiddenFile) | FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(protectedPath, "library.py"), "in use");

        var candidate = CreateEnvironmentRow("candidate-venv", candidatePath, isCleanupCandidate: true);
        candidate.IsSelectedForReview = true;
        var protectedEnvironment = CreateEnvironmentRow("in-use-venv", protectedPath, isCleanupCandidate: false);
        protectedEnvironment.IsSelectedForReview = true;

        StorageView.PythonEnvironmentExpansion expansion = StorageView.ExpandPythonEnvironmentTargets(
            root,
            new[] { candidate, protectedEnvironment });

        Assert.False(protectedEnvironment.IsSelectedForReview);
        Assert.False(expansion.WasCapped);
        var target = Assert.Single(expansion.Targets);
        Assert.Equal(Path.GetRelativePath(root, acceptedFile), target.RelativePath);
        Assert.Equal("python-env", target.Category);
        Assert.DoesNotContain(expansion.Targets, item => item.RelativePath.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(expansion.Targets, item => item.RelativePath.Contains("hidden", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(expansion.Targets, item => item.RelativePath.Contains("in-use", StringComparison.OrdinalIgnoreCase));
    }

    private StorageQuarantineJournal CreateJournal(
        string journalPath,
        string suffix,
        StorageQuarantineJournalState state)
    {
        string root = Path.Combine(_sandbox, $"root-{suffix}");
        string bucket = Path.Combine(_sandbox, $"bucket-{suffix}");
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "payload.bin");
        File.WriteAllText(source, "bytes!");
        StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                root,
                new[] { ("payload.bin", "test", "journal discovery") },
                manifestId: $"manifest-{suffix}"));
        StorageQuarantineResult result = StorageQuarantineService.Quarantine(
            manifest,
            bucket,
            journalPath);
        Assert.True(result.Succeeded, result.Error);
        StorageQuarantineJournal journal = StorageQuarantineService.LoadJournal(journalPath);
        journal.State = state;
        StorageQuarantineService.SaveJournal(journal, journalPath);
        return journal;
    }

    private (StorageQuarantineJournal Journal, string JournalPath, string OriginalPath, string QuarantinePath)
        CreateQuarantinedFile(string suffix, string contents)
    {
        string root = Path.Combine(_sandbox, $"restore-root-{suffix}");
        string quarantineRoot = Path.Combine(_sandbox, $"restore-quarantine-{suffix}");
        string journals = Path.Combine(_sandbox, "journals", suffix);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(journals);
        string originalPath = Path.Combine(root, "nested", "payload.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        File.WriteAllText(originalPath, contents);
        string journalPath = Path.Combine(journals, "journal.json");
        StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(root, new[] { (Path.Combine("nested", "payload.bin"), "test", "purge test") }));
        StorageQuarantineResult result = StorageQuarantineService.Quarantine(
            manifest,
            quarantineRoot,
            journalPath);
        Assert.True(result.Succeeded, result.Error);
        StorageQuarantineJournal journal = StorageQuarantineService.LoadJournal(journalPath);
        return (journal, journalPath, originalPath, journal.Entries[0].QuarantineFullPath);
    }

    private static StorageView.PythonEnvironmentRow CreateEnvironmentRow(
        string name,
        string path,
        bool isCleanupCandidate) =>
        new(
            EnvironmentLabel: name,
            FullPath: path,
            DispositionLabel: isCleanupCandidate ? "Cleanup candidate" : "In use",
            SafetyStatus: isCleanupCandidate ? "Review" : "Protected",
            ProjectCount: 0,
            LogicalSize: "0 B",
            LogicalBytes: 0,
            IsCleanupCandidate: isCleanupCandidate);
}
