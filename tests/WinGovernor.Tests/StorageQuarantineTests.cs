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

    [Fact]
    public void MatchesContent_checks_relative_path_size_and_hash_without_file_index_or_timestamps()
    {
        var a = new StorageFileIdentity(@"cache\a.bin", 12, 1000, 2000, 111, 222, "ABCDEF");
        var b = new StorageFileIdentity(@"CACHE\a.bin", 12, 9999, 8888, 333, 444, "abcdef");
        var diffPath = a with { RelativePath = @"cache\b.bin" };
        var diffSize = a with { SizeBytes = 13 };
        var diffHash = a with { Sha256Hex = "123456" };

        Assert.False(a.Matches(b));
        Assert.True(a.MatchesContent(b));
        Assert.False(a.MatchesContent(diffPath));
        Assert.False(a.MatchesContent(diffSize));
        Assert.False(a.MatchesContent(diffHash));
    }

    [Fact]
    public void CrossVolume_rollback_restores_file_even_when_file_index_and_timestamps_differ()
    {
        string f1 = CreateSyntheticFile("cache/xvol.bin", "cross-volume-payload");
        StorageFileIdentity originalId = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/xvol.bin");

        string bucket = Path.Combine(_quarantineRoot, "xvol-manifest");
        string dest = Path.Combine(bucket, "cache", "xvol.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(f1, dest);

        // Simulate metadata from a different source volume/file index/creation time.
        StorageFileIdentity crossVolIdentity = originalId with
        {
            VolumeSerialNumber = originalId.VolumeSerialNumber + 1,
            FileIndex = originalId.FileIndex + 999,
            CreationTimeUtcTicks = originalId.CreationTimeUtcTicks - TimeSpan.TicksPerHour,
        };

        var journal = new StorageQuarantineJournal
        {
            JournalId = "q-xvol",
            ManifestId = "xvol-manifest",
            ApprovalToken = "token",
            RootPath = _root,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.Quarantined,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            IsCrossVolume = true,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\xvol.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest,
                    Identity = crossVolIdentity,
                    Moved = true,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(journal, _journalPath);

        StorageRollbackResult result = StorageQuarantineService.Rollback(_journalPath);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, result.FinalState);
        Assert.Equal(1, result.RestoredCount);
        Assert.Equal("cross-volume-payload", File.ReadAllText(f1));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void CrossVolume_rollback_removes_partial_quarantine_copy_when_original_still_matches()
    {
        string f1 = CreateSyntheticFile("cache/partial.bin", "intact-original-bytes");
        StorageFileIdentity originalId = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/partial.bin");

        string bucket = Path.Combine(_quarantineRoot, "xvol-partial");
        string dest = Path.Combine(bucket, "cache", "partial.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, "intact-"); // simulated truncated cross-volume copy

        var journal = new StorageQuarantineJournal
        {
            JournalId = "q-xvol-partial",
            ManifestId = "xvol-partial",
            ApprovalToken = "token",
            RootPath = _root,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.Moving,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            IsCrossVolume = true,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\partial.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest,
                    Identity = originalId,
                    Moved = false,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(journal, _journalPath);

        StorageRollbackResult result = StorageQuarantineService.RecoverInterrupted(_journalPath);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, result.FinalState);
        Assert.Equal(0, result.RestoredCount);
        Assert.Equal(1, result.AlreadyRestoredCount);
        Assert.Equal("intact-original-bytes", File.ReadAllText(f1));
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public void CrossVolume_rollback_refuses_when_both_exist_and_original_identity_changed()
    {
        string f1 = CreateSyntheticFile("cache/conflict.bin", "original-bytes");
        StorageFileIdentity originalId = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/conflict.bin");

        string bucket = Path.Combine(_quarantineRoot, "xvol-conflict");
        string dest = Path.Combine(bucket, "cache", "conflict.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, "original-bytes");
        File.WriteAllText(f1, "mutated-bytes!");

        var journal = new StorageQuarantineJournal
        {
            JournalId = "q-xvol-conflict",
            ManifestId = "xvol-conflict",
            ApprovalToken = "token",
            RootPath = _root,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.Moving,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            IsCrossVolume = true,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\conflict.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest,
                    Identity = originalId,
                    Moved = true,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(journal, _journalPath);

        StorageRollbackResult result = StorageQuarantineService.Rollback(_journalPath);

        Assert.False(result.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.Failed, result.FinalState);
        Assert.Equal(1, result.FailedCount);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(dest));
    }

    [Fact]
    public void SameVolume_rollback_refuses_when_both_original_and_quarantine_exist()
    {
        string f1 = CreateSyntheticFile("cache/both.bin", "same-vol-bytes");
        StorageFileIdentity originalId = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/both.bin");

        string bucket = Path.Combine(_quarantineRoot, "same-vol-both");
        string dest = Path.Combine(bucket, "cache", "both.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllText(dest, "same-vol-bytes");

        var journal = new StorageQuarantineJournal
        {
            JournalId = "q-same-both",
            ManifestId = "same-vol-both",
            ApprovalToken = "token",
            RootPath = _root,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.Moving,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            IsCrossVolume = false,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\both.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest,
                    Identity = originalId,
                    Moved = true,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(journal, _journalPath);

        StorageRollbackResult result = StorageQuarantineService.Rollback(_journalPath);

        Assert.False(result.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.Failed, result.FinalState);
        Assert.Equal(1, result.FailedCount);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(dest));
    }

    [Fact]
    public void Progress_log_replay_recovers_state_and_ignores_truncated_trailing_line()
    {
        string f1 = CreateSyntheticFile("cache/wal1.bin", "wal-one");
        string f2 = CreateSyntheticFile("cache/wal2.bin", "wal-two");
        StorageFileIdentity id1 = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/wal1.bin");
        StorageFileIdentity id2 = StorageCleanupManifestBuilder.CaptureIdentity(_root, f2, "cache/wal2.bin");

        string bucket = Path.Combine(_quarantineRoot, "wal-manifest");
        string dest1 = Path.Combine(bucket, "cache", "wal1.bin");
        string dest2 = Path.Combine(bucket, "cache", "wal2.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dest1)!);
        File.Move(f1, dest1);
        File.Move(f2, dest2);

        var baseJournal = new StorageQuarantineJournal
        {
            JournalId = "q-wal-123",
            ManifestId = "wal-manifest",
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
                    RelativePath = @"cache\wal1.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest1,
                    Identity = id1,
                    Moved = false,
                    RolledBack = false,
                },
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\wal2.bin",
                    OriginalFullPath = f2,
                    QuarantineFullPath = dest2,
                    Identity = id2,
                    Moved = false,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(baseJournal, _journalPath);

        string logPath = StorageQuarantineService.GetProgressLogPath(_journalPath);
        File.WriteAllText(
            logPath,
            "{\"journalId\":\"q-wal-123\",\"index\":0,\"moved\":true,\"updatedUtc\":\"2026-01-01T00:00:00+00:00\"}\n" +
            "{\"journalId\":\"q-other\",\"index\":1,\"rolledBack\":true,\"updatedUtc\":\"2026-01-01T00:00:00+00:00\"}\n" +
            "{\"journalId\":\"q-wal-123\",\"index\":1,\"mov");

        StorageQuarantineJournal loaded = StorageQuarantineService.LoadJournal(_journalPath);
        Assert.True(loaded.Entries[0].Moved);
        Assert.False(loaded.Entries[1].Moved);
        Assert.False(loaded.Entries[1].RolledBack);

        StorageRollbackResult recovered = StorageQuarantineService.RecoverInterrupted(_journalPath);
        Assert.True(recovered.Succeeded, recovered.Error);
        Assert.Equal(2, recovered.RestoredCount);
        Assert.Equal("wal-one", File.ReadAllText(f1));
        Assert.Equal("wal-two", File.ReadAllText(f2));
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public void Quarantine_batch_cleans_up_progress_log_and_rolls_back_cleanly()
    {
        var targets = new List<(string RelativePath, string Category, string Reason)>();
        for (int i = 0; i < 20; i++)
        {
            string rel = $"cache/batch/item-{i:D2}.bin";
            CreateSyntheticFile(rel, $"payload-{i:D2}");
            targets.Add((rel, "cache", "batch"));
        }

        StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(_root, targets));

        string logPath = StorageQuarantineService.GetProgressLogPath(_journalPath);
        bool sawProgressLogDuringMove = false;
        StorageQuarantineResult qResult = StorageQuarantineService.Quarantine(
            manifest,
            _quarantineRoot,
            _journalPath,
            afterEachMoveHook: (index, _) =>
            {
                if (index == 0)
                    sawProgressLogDuringMove = File.Exists(logPath);
            });

        Assert.True(qResult.Succeeded, qResult.Error);
        Assert.Equal(20, qResult.MovedCount);
        Assert.True(sawProgressLogDuringMove);
        Assert.False(File.Exists(logPath));

        StorageRollbackResult rollback = StorageQuarantineService.Rollback(_journalPath);
        Assert.True(rollback.Succeeded, rollback.Error);
        Assert.Equal(20, rollback.RestoredCount);
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public void CrossVolume_already_restored_entry_accepts_content_match_when_quarantine_absent()
    {
        string f1 = CreateSyntheticFile("cache/done.bin", "already-copied-back");
        StorageFileIdentity currentId = StorageCleanupManifestBuilder.CaptureIdentity(_root, f1, "cache/done.bin");
        StorageFileIdentity foreignId = currentId with
        {
            VolumeSerialNumber = currentId.VolumeSerialNumber + 42,
            FileIndex = currentId.FileIndex + 77,
            CreationTimeUtcTicks = currentId.CreationTimeUtcTicks - TimeSpan.TicksPerDay,
        };

        string bucket = Path.Combine(_quarantineRoot, "xvol-done");
        string dest = Path.Combine(bucket, "cache", "done.bin");

        var journal = new StorageQuarantineJournal
        {
            JournalId = "q-xvol-done",
            ManifestId = "xvol-done",
            ApprovalToken = "token",
            RootPath = _root,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.RollingBack,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            IsCrossVolume = true,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\done.bin",
                    OriginalFullPath = f1,
                    QuarantineFullPath = dest,
                    Identity = foreignId,
                    Moved = true,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(journal, _journalPath);

        StorageRollbackResult result = StorageQuarantineService.Rollback(_journalPath);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(0, result.RestoredCount);
        Assert.Equal(1, result.AlreadyRestoredCount);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, result.FinalState);
    }

    private string CreateSyntheticFile(string relativePath, string content)
    {
        string full = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }
}
