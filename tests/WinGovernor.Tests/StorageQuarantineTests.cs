using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Services.Storage;

namespace WinGovernor.Tests;

public sealed class StorageQuarantineTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _root;
    private readonly string _quarantineRoot;
    private readonly string _journalPath;

    public StorageQuarantineTests()
    {
        string raw = Path.Combine(Path.GetTempPath(), $"wg-q-{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        _sandbox = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(raw));
        _root = Path.Combine(_sandbox, "fixture");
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

    [Fact]
    public void Rejects_unapproved_manifest_without_mutating_files()
    {
        string file = CreateSyntheticFile("cache/blob1.bin", "payload-alpha");
        StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Build(
            _root,
            [("cache/blob1.bin", "cache", "synthetic cache")]);

        StorageQuarantineResult result = StorageQuarantineService.Quarantine(manifest, _quarantineRoot, _journalPath);

        Assert.False(result.Succeeded);
        Assert.Contains("not explicitly approved", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(_journalPath));
    }

    [Fact]
    public void Rejects_tampered_approval_token_without_mutating_files()
    {
        string file = CreateSyntheticFile("cache/blob1.bin", "payload-alpha");
        StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(_root, [("cache/blob1.bin", "cache", "synthetic")]));
        StorageCleanupManifest tampered = manifest with { ApprovalToken = new string('A', 64) };

        StorageQuarantineResult result = StorageQuarantineService.Quarantine(tampered, _quarantineRoot, _journalPath);

        Assert.False(result.Succeeded);
        Assert.Contains("token", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Rejects_size_timestamp_hash_missing_and_replaced_file_drift_before_any_mutation()
    {
        string stable = CreateSyntheticFile("cache/stable.bin", "stay-put");
        string resized = CreateSyntheticFile("cache/resized.bin", "short");
        string rehashed = CreateSyntheticFile("cache/rehashed.bin", "abcd");
        string retimed = CreateSyntheticFile("cache/retimed.bin", "time-check");
        string deleted = CreateSyntheticFile("cache/deleted.bin", "gone-soon");
        string replaced = CreateSyntheticFile("cache/replaced.bin", "orig-index");

        StorageCleanupManifest approved = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _root,
                [
                    ("cache/stable.bin", "cache", "synthetic"),
                    ("cache/resized.bin", "cache", "synthetic"),
                    ("cache/rehashed.bin", "cache", "synthetic"),
                    ("cache/retimed.bin", "cache", "synthetic"),
                    ("cache/deleted.bin", "cache", "synthetic"),
                    ("cache/replaced.bin", "cache", "synthetic"),
                ]));

        File.WriteAllText(resized, "much-longer-payload");
        File.WriteAllText(rehashed, "wxyz");
        File.SetLastWriteTimeUtc(retimed, File.GetLastWriteTimeUtc(retimed).AddMinutes(5));
        File.Delete(deleted);

        // Replace file so Windows assigns a fresh file index while keeping content identical.
        string tempSwap = replaced + ".swap";
        File.WriteAllText(tempSwap, "orig-index");
        File.Delete(replaced);
        File.Move(tempSwap, replaced);

        StorageQuarantineResult result = StorageQuarantineService.Quarantine(approved, _quarantineRoot, _journalPath);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.MovedCount);
        Assert.True(File.Exists(stable));
        Assert.Contains(result.DriftFindings, f => f.RelativePath == @"cache\resized.bin" && f.Kind == StorageDriftKind.SizeChanged);
        Assert.Contains(result.DriftFindings, f => f.RelativePath == @"cache\rehashed.bin" && f.Kind == StorageDriftKind.HashChanged);
        Assert.Contains(result.DriftFindings, f => f.RelativePath == @"cache\retimed.bin" && f.Kind == StorageDriftKind.TimestampChanged);
        Assert.Contains(result.DriftFindings, f => f.RelativePath == @"cache\deleted.bin" && f.Kind == StorageDriftKind.Missing);
        Assert.Contains(result.DriftFindings, f => f.RelativePath == @"cache\replaced.bin" && f.Kind == StorageDriftKind.FileIndexChanged);
    }

    [Fact]
    public void Quarantine_and_atomic_rollback_preserve_exact_bytes_and_are_idempotent()
    {
        string f1 = CreateSyntheticFile("cache/a.bin", "alpha-bytes-123");
        string f2 = CreateSyntheticFile("cache/sub/b.bin", "beta-bytes-456");

        StorageCleanupManifest approved = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _root,
                [
                    ("cache/a.bin", "cache", "synthetic"),
                    ("cache/sub/b.bin", "cache", "synthetic"),
                ]));

        StorageQuarantineResult qResult = StorageQuarantineService.Quarantine(approved, _quarantineRoot, _journalPath);

        Assert.True(qResult.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.Quarantined, qResult.FinalState);
        Assert.Equal(2, qResult.MovedCount);
        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f2));

        StorageRollbackResult r1 = StorageQuarantineService.Rollback(_journalPath);
        Assert.True(r1.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, r1.FinalState);
        Assert.Equal(2, r1.RestoredCount);
        Assert.Equal("alpha-bytes-123", File.ReadAllText(f1));
        Assert.Equal("beta-bytes-456", File.ReadAllText(f2));

        StorageRollbackResult r2 = StorageQuarantineService.Rollback(_journalPath);
        Assert.True(r2.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, r2.FinalState);
        Assert.Equal(0, r2.RestoredCount);
        Assert.Equal(2, r2.AlreadyRestoredCount);
    }

    [Fact]
    public void Interruption_mid_quarantine_triggers_automatic_rollback()
    {
        string f1 = CreateSyntheticFile("cache/one.bin", "111");
        string f2 = CreateSyntheticFile("cache/two.bin", "222");
        string f3 = CreateSyntheticFile("cache/three.bin", "333");

        StorageCleanupManifest approved = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _root,
                [
                    ("cache/one.bin", "cache", "synthetic"),
                    ("cache/two.bin", "cache", "synthetic"),
                    ("cache/three.bin", "cache", "synthetic"),
                ]));

        StorageQuarantineResult result = StorageQuarantineService.Quarantine(
            approved,
            _quarantineRoot,
            _journalPath,
            afterEachMoveHook: (index, _) =>
            {
                if (index == 1)
                    throw new IOException("Simulated power loss after second move.");
            });

        Assert.False(result.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, result.FinalState);
        Assert.Equal(2, result.MovedCount);
        Assert.Equal(2, result.RolledBackCount);
        Assert.Equal("111", File.ReadAllText(f1));
        Assert.Equal("222", File.ReadAllText(f2));
        Assert.Equal("333", File.ReadAllText(f3));
    }

    [Fact]
    public void RecoverInterrupted_restores_file_moved_before_journal_flush()
    {
        string f1 = CreateSyntheticFile("cache/crash.bin", "crash-recovery-data");
        StorageFileIdentity id = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/crash.bin");
        string bucket = Path.Combine(_quarantineRoot, "manual-manifest");
        string dest = Path.Combine(bucket, "cache", "crash.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

        // Simulate a hard crash occurring after File.Move but before journal entry.Moved was flushed to true.
        File.Move(f1, dest);
        var crashedJournal = new StorageQuarantineJournal
        {
            JournalId = "q-crash",
            ManifestId = "manual-manifest",
            ApprovalToken = "token",
            RootPath = _root,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.Moving,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\crash.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest,
                    Identity = id,
                    Moved = false,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(crashedJournal, _journalPath);

        StorageRollbackResult recovered = StorageQuarantineService.RecoverInterrupted(_journalPath);

        Assert.True(recovered.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, recovered.FinalState);
        Assert.Equal(1, recovered.RestoredCount);
        Assert.Equal("crash-recovery-data", File.ReadAllText(f1));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void Rejects_path_traversal_and_excluded_sensitive_names()
    {
        Assert.Throws<InvalidOperationException>(() =>
            StorageCleanupManifestBuilder.Build(_root, [("../escape.bin", "cache", "bad")]));

        CreateSyntheticFile("cache/credentials.json", "fake-cred");
        Assert.Throws<InvalidOperationException>(() =>
            StorageCleanupManifestBuilder.Build(_root, [("cache/credentials.json", "cache", "bad")]));
    }

    [Fact]
    public void Manifest_save_and_load_round_trip_preserves_approval_and_identity()
    {
        CreateSyntheticFile("cache/item.bin", "round-trip-content");
        StorageCleanupManifest original = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(_root, [("cache/item.bin", "cache", "synthetic")]));
        string manifestPath = Path.Combine(_sandbox, "manifest.json");

        StorageCleanupManifestBuilder.Save(original, manifestPath);
        StorageCleanupManifest loaded = StorageCleanupManifestBuilder.Load(manifestPath);

        Assert.Equal(original.ManifestId, loaded.ManifestId);
        Assert.Equal(original.ApprovalToken, loaded.ApprovalToken);
        Assert.True(loaded.IsApproved);
        Assert.Single(loaded.Entries);
        Assert.True(original.Entries[0].Identity.Matches(loaded.Entries[0].Identity));

        StorageManifestValidationResult validation = StorageCleanupManifestBuilder.ValidateForExecution(loaded);
        Assert.True(validation.IsValid);
    }

    private string CreateSyntheticFile(string relativePath, string content)
    {
        string full = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }
}
