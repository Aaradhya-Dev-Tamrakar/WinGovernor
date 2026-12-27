using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinGovernor.Models;

namespace WinGovernor.Services.Storage
{
    public static class StorageQuarantineService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        public static StorageQuarantineResult Quarantine(
            StorageCleanupManifest manifest,
            string quarantineRoot,
            string journalPath,
            Action<int, StorageQuarantineEntryRecord>? afterEachMoveHook = null)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            if (string.IsNullOrWhiteSpace(quarantineRoot))
                throw new ArgumentException("Quarantine root is required.", nameof(quarantineRoot));
            if (string.IsNullOrWhiteSpace(journalPath))
                throw new ArgumentException("Journal path is required.", nameof(journalPath));

            StorageManifestValidationResult validation = StorageCleanupManifestBuilder.ValidateForExecution(manifest);
            if (!validation.IsValid)
            {
                return new StorageQuarantineResult(
                    Succeeded: false,
                    JournalPath: journalPath,
                    FinalState: StorageQuarantineJournalState.Failed,
                    MovedCount: 0,
                    RolledBackCount: 0,
                    Error: validation.Error,
                    DriftFindings: validation.Findings);
            }

            string normalizedRoot = StorageCleanupManifestBuilder.NormalizeRoot(manifest.RootPath);
            string normalizedQuarantineBase = StorageCleanupManifestBuilder.NormalizeRoot(quarantineRoot);
            string quarantineBucket = Path.Combine(normalizedQuarantineBase, manifest.ManifestId);

            if (PathsOverlap(normalizedRoot, quarantineBucket))
            {
                return new StorageQuarantineResult(
                    Succeeded: false,
                    JournalPath: journalPath,
                    FinalState: StorageQuarantineJournalState.Failed,
                    MovedCount: 0,
                    RolledBackCount: 0,
                    Error: "Quarantine bucket must not overlap with the manifest root.",
                    DriftFindings: Array.Empty<StorageDriftFinding>());
            }

            var records = new List<StorageQuarantineEntryRecord>(manifest.Entries.Count);
            foreach (StorageManifestEntry entry in manifest.Entries)
            {
                string originalPath = StorageCleanupManifestBuilder.ResolveContainedPath(normalizedRoot, entry.RelativePath);
                string destPath = StorageCleanupManifestBuilder.ResolveContainedPath(quarantineBucket, entry.RelativePath);
                if (File.Exists(destPath))
                {
                    return new StorageQuarantineResult(
                        Succeeded: false,
                        JournalPath: journalPath,
                        FinalState: StorageQuarantineJournalState.Failed,
                        MovedCount: 0,
                        RolledBackCount: 0,
                        Error: $"Quarantine destination already exists: {entry.RelativePath}",
                        DriftFindings: Array.Empty<StorageDriftFinding>());
                }

                records.Add(new StorageQuarantineEntryRecord
                {
                    RelativePath = entry.RelativePath,
                    OriginalFullPath = originalPath,
                    QuarantineFullPath = destPath,
                    Identity = entry.Identity,
                    Moved = false,
                    RolledBack = false,
                });
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var journal = new StorageQuarantineJournal
            {
                JournalId = $"q-{Guid.NewGuid():N}",
                ManifestId = manifest.ManifestId,
                ApprovalToken = manifest.ApprovalToken ?? string.Empty,
                RootPath = normalizedRoot,
                QuarantineRootPath = quarantineBucket,
                State = StorageQuarantineJournalState.Moving,
                CreatedUtc = now,
                UpdatedUtc = now,
                Entries = records,
            };

            SaveJournal(journal, journalPath);

            int movedCount = 0;
            try
            {
                for (int i = 0; i < journal.Entries.Count; i++)
                {
                    StorageQuarantineEntryRecord record = journal.Entries[i];
                    string? destDir = Path.GetDirectoryName(record.QuarantineFullPath);
                    if (!string.IsNullOrEmpty(destDir))
                        Directory.CreateDirectory(destDir);

                    File.Move(record.OriginalFullPath, record.QuarantineFullPath, overwrite: false);
                    record.Moved = true;
                    movedCount++;
                    journal.UpdatedUtc = DateTimeOffset.UtcNow;
                    SaveJournal(journal, journalPath);

                    afterEachMoveHook?.Invoke(i, record);
                }

                journal.State = StorageQuarantineJournalState.Quarantined;
                journal.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveJournal(journal, journalPath);

                return new StorageQuarantineResult(
                    Succeeded: true,
                    JournalPath: journalPath,
                    FinalState: StorageQuarantineJournalState.Quarantined,
                    MovedCount: movedCount,
                    RolledBackCount: 0,
                    Error: null,
                    DriftFindings: Array.Empty<StorageDriftFinding>());
            }
            catch (Exception ex)
            {
                journal.LastError = ex.Message;
                journal.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveJournal(journal, journalPath);

                StorageRollbackResult rollback = Rollback(journalPath);
                string combinedError = rollback.Succeeded
                    ? $"Quarantine interrupted and rolled back: {ex.Message}"
                    : $"Quarantine failed ({ex.Message}) and rollback encountered errors ({rollback.Error}).";

                return new StorageQuarantineResult(
                    Succeeded: false,
                    JournalPath: journalPath,
                    FinalState: rollback.FinalState,
                    MovedCount: movedCount,
                    RolledBackCount: rollback.RestoredCount + rollback.AlreadyRestoredCount,
                    Error: combinedError,
                    DriftFindings: Array.Empty<StorageDriftFinding>());
            }
        }

        public static StorageRollbackResult Rollback(string journalPath)
        {
            if (string.IsNullOrWhiteSpace(journalPath) || !File.Exists(journalPath))
                return new StorageRollbackResult(false, StorageQuarantineJournalState.Failed, 0, 0, 1, "Journal file not found.");

            StorageQuarantineJournal journal = LoadJournal(journalPath);
            if (journal.State == StorageQuarantineJournalState.RolledBack)
            {
                int alreadyDone = journal.Entries.Count(static e => e.Moved || e.RolledBack);
                return new StorageRollbackResult(true, StorageQuarantineJournalState.RolledBack, 0, alreadyDone, 0, null);
            }

            journal.State = StorageQuarantineJournalState.RollingBack;
            journal.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveJournal(journal, journalPath);

            int restored = 0;
            int alreadyRestored = 0;
            int failed = 0;
            var errors = new List<string>();

            // Restore in reverse move order.
            for (int i = journal.Entries.Count - 1; i >= 0; i--)
            {
                StorageQuarantineEntryRecord record = journal.Entries[i];
                if (record.RolledBack)
                {
                    alreadyRestored++;
                    continue;
                }

                bool origExists = File.Exists(record.OriginalFullPath);
                bool quarExists = File.Exists(record.QuarantineFullPath);

                if (!record.Moved && !quarExists)
                {
                    // File was never moved out of its original location.
                    continue;
                }

                try
                {
                    if (quarExists && !origExists)
                    {
                        string? origDir = Path.GetDirectoryName(record.OriginalFullPath);
                        if (!string.IsNullOrEmpty(origDir))
                            Directory.CreateDirectory(origDir);

                        File.Move(record.QuarantineFullPath, record.OriginalFullPath, overwrite: false);
                        StorageFileIdentity restoredId = StorageCleanupManifestBuilder.CaptureIdentity(
                            journal.RootPath,
                            record.OriginalFullPath,
                            record.RelativePath);

                        if (!record.Identity.Matches(restoredId))
                        {
                            failed++;
                            errors.Add($"Identity mismatch after restoring '{record.RelativePath}'.");
                            continue;
                        }

                        record.Moved = true;
                        record.RolledBack = true;
                        restored++;
                    }
                    else if (!quarExists && origExists)
                    {
                        // Likely interrupted after File.Move back or before quarantine flush.
                        StorageFileIdentity existingId = StorageCleanupManifestBuilder.CaptureIdentity(
                            journal.RootPath,
                            record.OriginalFullPath,
                            record.RelativePath);

                        if (record.Identity.Matches(existingId))
                        {
                            record.RolledBack = true;
                            alreadyRestored++;
                        }
                        else
                        {
                            failed++;
                            errors.Add($"Original path '{record.RelativePath}' exists with unexpected identity.");
                        }
                    }
                    else if (quarExists && origExists)
                    {
                        failed++;
                        errors.Add($"Both original and quarantine copies exist for '{record.RelativePath}'; refusing to overwrite.");
                    }
                    else
                    {
                        failed++;
                        errors.Add($"Neither original nor quarantine copy exists for '{record.RelativePath}'.");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"Failed to restore '{record.RelativePath}': {ex.Message}");
                }

                journal.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveJournal(journal, journalPath);
            }

            if (failed == 0)
            {
                journal.State = StorageQuarantineJournalState.RolledBack;
                journal.LastError = null;
                journal.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveJournal(journal, journalPath);
                return new StorageRollbackResult(true, StorageQuarantineJournalState.RolledBack, restored, alreadyRestored, 0, null);
            }

            string errorSummary = string.Join(" | ", errors);
            journal.State = StorageQuarantineJournalState.Failed;
            journal.LastError = errorSummary;
            journal.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveJournal(journal, journalPath);
            return new StorageRollbackResult(false, StorageQuarantineJournalState.Failed, restored, alreadyRestored, failed, errorSummary);
        }

        public static StorageRollbackResult RecoverInterrupted(string journalPath)
        {
            if (string.IsNullOrWhiteSpace(journalPath) || !File.Exists(journalPath))
                return new StorageRollbackResult(false, StorageQuarantineJournalState.Failed, 0, 0, 1, "Journal file not found.");

            StorageQuarantineJournal journal = LoadJournal(journalPath);
            if (journal.State is StorageQuarantineJournalState.Quarantined or StorageQuarantineJournalState.RolledBack)
            {
                return new StorageRollbackResult(true, journal.State, 0, 0, 0, null);
            }

            return Rollback(journalPath);
        }

        public static StorageQuarantineJournal LoadJournal(string journalPath)
        {
            string json = File.ReadAllText(journalPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<StorageQuarantineJournal>(json, JsonOptions)
                ?? throw new InvalidDataException("Quarantine journal JSON deserialized to null.");
        }

        public static void SaveJournal(StorageQuarantineJournal journal, string journalPath)
        {
            ArgumentNullException.ThrowIfNull(journal);
            string json = JsonSerializer.Serialize(journal, JsonOptions);
            StorageCleanupManifestBuilder.WriteTextAtomically(journalPath, json);
        }

        private static bool PathsOverlap(string a, string b)
        {
            string normA = a.TrimEnd('\\');
            string normB = b.TrimEnd('\\');
            if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
                return true;

            string prefixA = normA + @"\";
            string prefixB = normB + @"\";
            return normB.StartsWith(prefixA, StringComparison.OrdinalIgnoreCase)
                || normA.StartsWith(prefixB, StringComparison.OrdinalIgnoreCase);
        }
    }
}
