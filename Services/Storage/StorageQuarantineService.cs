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
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        private static readonly JsonSerializerOptions LogJsonOptions = new()
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private sealed record QuarantineProgressEvent(
            [property: JsonPropertyName("journalId")] string JournalId,
            [property: JsonPropertyName("index")] int Index,
            [property: JsonPropertyName("moved")] bool? Moved,
            [property: JsonPropertyName("rolledBack")] bool? RolledBack,
            [property: JsonPropertyName("updatedUtc")] DateTimeOffset UpdatedUtc);

        internal static string GetProgressLogPath(string journalPath) => journalPath + ".log";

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

            bool isCrossVolume = IsCrossVolumeMove(normalizedRoot, normalizedQuarantineBase);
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
                IsCrossVolume = isCrossVolume,
                Entries = records,
            };

            string progressLogPath = GetProgressLogPath(journalPath);
            TryDeleteFile(progressLogPath);
            SaveJournal(journal, journalPath);

            int movedCount = 0;
            try
            {
                using (var logStream = CreateProgressLogStream(progressLogPath))
                using (var logWriter = new StreamWriter(logStream, Utf8NoBom, bufferSize: 1024, leaveOpen: true))
                {
                    for (int i = 0; i < journal.Entries.Count; i++)
                    {
                        StorageQuarantineEntryRecord record = journal.Entries[i];
                        string? destDir = Path.GetDirectoryName(record.QuarantineFullPath);
                        if (!string.IsNullOrEmpty(destDir))
                            Directory.CreateDirectory(destDir);

                        if (isCrossVolume)
                        {
                            File.Copy(record.OriginalFullPath, record.QuarantineFullPath, overwrite: false);
                            StorageFileIdentity copiedId = StorageCleanupManifestBuilder.CaptureIdentity(
                                journal.QuarantineRootPath,
                                record.QuarantineFullPath,
                                record.RelativePath);

                            if (!record.Identity.MatchesContent(copiedId))
                                throw new IOException($"Cross-volume copy verification failed for '{record.RelativePath}'.");

                            File.Delete(record.OriginalFullPath);
                        }
                        else
                        {
                            File.Move(record.OriginalFullPath, record.QuarantineFullPath, overwrite: false);
                        }

                        record.Moved = true;
                        movedCount++;
                        journal.UpdatedUtc = DateTimeOffset.UtcNow;
                        AppendProgressEvent(logWriter, logStream, journal.JournalId, i, moved: true, rolledBack: null, journal.UpdatedUtc);

                        afterEachMoveHook?.Invoke(i, record);
                    }
                }

                journal.State = StorageQuarantineJournalState.Quarantined;
                journal.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveJournal(journal, journalPath);
                TryDeleteFile(progressLogPath);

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
                TryDeleteFile(progressLogPath);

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
            string progressLogPath = GetProgressLogPath(journalPath);
            if (journal.State == StorageQuarantineJournalState.Purged)
            {
                TryDeleteFile(progressLogPath);
                return new StorageRollbackResult(false, StorageQuarantineJournalState.Purged, 0, 0, 0,
                    "Quarantine payload was permanently purged and cannot be restored.");
            }
            if (journal.State == StorageQuarantineJournalState.RolledBack)
            {
                TryDeleteFile(progressLogPath);
                int alreadyDone = journal.Entries.Count(static e => e.Moved || e.RolledBack);
                return new StorageRollbackResult(true, StorageQuarantineJournalState.RolledBack, 0, alreadyDone, 0, null);
            }

            bool isCrossVolume = journal.IsCrossVolume || IsCrossVolumeMove(journal.RootPath, journal.QuarantineRootPath);
            journal.State = StorageQuarantineJournalState.RollingBack;
            journal.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveJournal(journal, journalPath);

            int restored = 0;
            int alreadyRestored = 0;
            int failed = 0;
            var errors = new List<string>();

            using (var logStream = CreateProgressLogStream(progressLogPath))
            using (var logWriter = new StreamWriter(logStream, Utf8NoBom, bufferSize: 1024, leaveOpen: true))
            {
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

                    bool entryChanged = false;
                    try
                    {
                        if (quarExists && !origExists)
                        {
                            string? origDir = Path.GetDirectoryName(record.OriginalFullPath);
                            if (!string.IsNullOrEmpty(origDir))
                                Directory.CreateDirectory(origDir);

                            if (isCrossVolume)
                            {
                                File.Copy(record.QuarantineFullPath, record.OriginalFullPath, overwrite: false);
                                StorageFileIdentity restoredId = StorageCleanupManifestBuilder.CaptureIdentity(
                                    journal.RootPath,
                                    record.OriginalFullPath,
                                    record.RelativePath);

                                if (!record.Identity.MatchesContent(restoredId))
                                {
                                    failed++;
                                    errors.Add($"Content mismatch after cross-volume restore of '{record.RelativePath}'.");
                                    continue;
                                }

                                StorageCleanupManifestBuilder.VerifySafeTargetFile(
                                    journal.QuarantineRootPath,
                                    record.QuarantineFullPath,
                                    record.RelativePath);
                                File.Delete(record.QuarantineFullPath);
                            }
                            else
                            {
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
                            }

                            record.Moved = true;
                            record.RolledBack = true;
                            restored++;
                            entryChanged = true;
                        }
                        else if (!quarExists && origExists)
                        {
                            // Likely interrupted after File.Move back, after cross-volume delete, or before journal flush.
                            StorageFileIdentity existingId = StorageCleanupManifestBuilder.CaptureIdentity(
                                journal.RootPath,
                                record.OriginalFullPath,
                                record.RelativePath);

                            bool matches = isCrossVolume
                                ? record.Identity.MatchesContent(existingId)
                                : record.Identity.Matches(existingId);

                            if (matches)
                            {
                                record.RolledBack = true;
                                alreadyRestored++;
                                entryChanged = true;
                            }
                            else
                            {
                                failed++;
                                errors.Add($"Original path '{record.RelativePath}' exists with unexpected identity.");
                            }
                        }
                        else if (quarExists && origExists)
                        {
                            if (isCrossVolume)
                            {
                                StorageFileIdentity existingOrigId = StorageCleanupManifestBuilder.CaptureIdentity(
                                    journal.RootPath,
                                    record.OriginalFullPath,
                                    record.RelativePath);

                                if (record.Identity.Matches(existingOrigId))
                                {
                                    StorageCleanupManifestBuilder.VerifySafeTargetFile(
                                        journal.QuarantineRootPath,
                                        record.QuarantineFullPath,
                                        record.RelativePath);
                                    File.Delete(record.QuarantineFullPath);
                                    record.RolledBack = true;
                                    alreadyRestored++;
                                    entryChanged = true;
                                }
                                else
                                {
                                    failed++;
                                    errors.Add($"Both original and quarantine copies exist for '{record.RelativePath}' and original identity does not match; refusing to overwrite.");
                                }
                            }
                            else
                            {
                                failed++;
                                errors.Add($"Both original and quarantine copies exist for '{record.RelativePath}'; refusing to overwrite.");
                            }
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

                    if (entryChanged)
                    {
                        journal.UpdatedUtc = DateTimeOffset.UtcNow;
                        AppendProgressEvent(
                            logWriter,
                            logStream,
                            journal.JournalId,
                            i,
                            moved: record.Moved,
                            rolledBack: record.RolledBack,
                            journal.UpdatedUtc);
                    }
                }
            }

            if (failed == 0)
            {
                journal.State = StorageQuarantineJournalState.RolledBack;
                journal.LastError = null;
                journal.UpdatedUtc = DateTimeOffset.UtcNow;
                SaveJournal(journal, journalPath);
                TryDeleteFile(progressLogPath);
                return new StorageRollbackResult(true, StorageQuarantineJournalState.RolledBack, restored, alreadyRestored, 0, null);
            }

            string errorSummary = string.Join(" | ", errors);
            journal.State = StorageQuarantineJournalState.Failed;
            journal.LastError = errorSummary;
            journal.UpdatedUtc = DateTimeOffset.UtcNow;
            SaveJournal(journal, journalPath);
            TryDeleteFile(progressLogPath);
            return new StorageRollbackResult(false, StorageQuarantineJournalState.Failed, restored, alreadyRestored, failed, errorSummary);
        }

        public static StorageRollbackResult RecoverInterrupted(string journalPath)
        {
            if (string.IsNullOrWhiteSpace(journalPath) || !File.Exists(journalPath))
                return new StorageRollbackResult(false, StorageQuarantineJournalState.Failed, 0, 0, 1, "Journal file not found.");

            StorageQuarantineJournal journal = LoadJournal(journalPath);
            if (journal.State is StorageQuarantineJournalState.Quarantined
                or StorageQuarantineJournalState.RolledBack
                or StorageQuarantineJournalState.Purged)
            {
                return new StorageRollbackResult(true, journal.State, 0, 0, 0, null);
            }

            return Rollback(journalPath);
        }

        public static StorageQuarantineJournal LoadJournal(string journalPath)
        {
            string json = File.ReadAllText(journalPath, Encoding.UTF8);
            StorageQuarantineJournal journal = JsonSerializer.Deserialize<StorageQuarantineJournal>(json, JsonOptions)
                ?? throw new InvalidDataException("Quarantine journal JSON deserialized to null.");

            ReplayProgressLog(journal, GetProgressLogPath(journalPath));
            return journal;
        }

        public static void SaveJournal(StorageQuarantineJournal journal, string journalPath)
        {
            ArgumentNullException.ThrowIfNull(journal);
            string json = JsonSerializer.Serialize(journal, JsonOptions);
            StorageCleanupManifestBuilder.WriteTextAtomically(journalPath, json);
        }

        internal static bool IsCrossVolumeMove(string rootPath, string quarantinePath)
        {
            string? srcRoot = Path.GetPathRoot(Path.GetFullPath(rootPath));
            string? dstRoot = Path.GetPathRoot(Path.GetFullPath(quarantinePath));
            if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                return true;

            if (StorageCleanupManifestBuilder.TryGetVolumeSerialNumber(rootPath, out uint srcSerial)
                && StorageCleanupManifestBuilder.TryGetVolumeSerialNumber(quarantinePath, out uint dstSerial))
            {
                return srcSerial != dstSerial;
            }

            return false;
        }

        private static FileStream CreateProgressLogStream(string progressLogPath)
        {
            string fullPath = Path.GetFullPath(progressLogPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            return new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        }

        private static void AppendProgressEvent(
            StreamWriter writer,
            FileStream stream,
            string journalId,
            int index,
            bool? moved,
            bool? rolledBack,
            DateTimeOffset updatedUtc)
        {
            var evt = new QuarantineProgressEvent(journalId, index, moved, rolledBack, updatedUtc);
            writer.WriteLine(JsonSerializer.Serialize(evt, LogJsonOptions));
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        private static void ReplayProgressLog(StorageQuarantineJournal journal, string progressLogPath)
        {
            if (!File.Exists(progressLogPath))
                return;

            using var stream = new FileStream(progressLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                QuarantineProgressEvent? evt;
                try
                {
                    evt = JsonSerializer.Deserialize<QuarantineProgressEvent>(line, LogJsonOptions);
                }
                catch (JsonException)
                {
                    // Ignore a truncated or malformed line from an interrupted write.
                    continue;
                }

                if (evt == null
                    || !string.Equals(evt.JournalId, journal.JournalId, StringComparison.Ordinal)
                    || evt.Index < 0
                    || evt.Index >= journal.Entries.Count)
                {
                    continue;
                }

                StorageQuarantineEntryRecord record = journal.Entries[evt.Index];
                if (evt.Moved.HasValue)
                    record.Moved = evt.Moved.Value;
                if (evt.RolledBack.HasValue)
                    record.RolledBack = evt.RolledBack.Value;
                if (evt.UpdatedUtc > journal.UpdatedUtc)
                    journal.UpdatedUtc = evt.UpdatedUtc;
            }
        }

        internal static void DeleteProgressLog(string journalPath) =>
            TryDeleteFile(GetProgressLogPath(journalPath));

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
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
