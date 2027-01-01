using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WinGovernor.Models;
using WinGovernor.Native;

namespace WinGovernor.Services.Storage
{
    public sealed record StorageQuarantineJournalSummary(
        string JournalId,
        string ManifestId,
        string JournalPath,
        string QuarantineRootPath,
        StorageQuarantineJournalState State,
        DateTimeOffset CreatedUtc,
        DateTimeOffset UpdatedUtc,
        int EntryCount,
        long TotalBytes,
        int MovedCount,
        int RolledBackCount,
        string? LastError,
        bool IsCrossVolume);

    public sealed record StoragePurgeResult(
        bool Succeeded,
        int DeletedCount,
        long DeletedBytes,
        int FailedCount,
        string? Error);

    public sealed class StorageQuarantineManager
    {
        private readonly string _journalsDirectory;

        public StorageQuarantineManager(string? journalsDirectory = null)
        {
            _journalsDirectory = Path.GetFullPath(journalsDirectory
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WinGovernor",
                    "StorageQuarantine",
                    "journals"));
        }

        public IReadOnlyList<StorageQuarantineJournalSummary> DiscoverJournals()
        {
            if (!Directory.Exists(_journalsDirectory))
                return Array.Empty<StorageQuarantineJournalSummary>();

            var summaries = new List<StorageQuarantineJournalSummary>();
            IEnumerable<string> journalPaths;
            try
            {
                journalPaths = Directory.EnumerateFiles(_journalsDirectory, "*.json", SearchOption.AllDirectories).ToArray();
            }
            catch (IOException)
            {
                return summaries;
            }
            catch (UnauthorizedAccessException)
            {
                return summaries;
            }
            catch (System.Security.SecurityException)
            {
                return summaries;
            }

            foreach (string journalPath in journalPaths)
            {
                try
                {
                    StorageQuarantineJournal journal = StorageQuarantineService.LoadJournal(journalPath);
                    if (journal.Entries is null || journal.Entries.Any(static entry => entry is null || entry.Identity is null))
                        continue;

                    summaries.Add(new StorageQuarantineJournalSummary(
                        journal.JournalId,
                        journal.ManifestId,
                        Path.GetFullPath(journalPath),
                        journal.QuarantineRootPath,
                        journal.State,
                        journal.CreatedUtc,
                        journal.UpdatedUtc,
                        journal.Entries.Count,
                        GetTotalBytes(journal.Entries),
                        journal.Entries.Count(static entry => entry.Moved),
                        journal.Entries.Count(static entry => entry.RolledBack),
                        journal.LastError,
                        journal.IsCrossVolume));
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException
                    or System.Text.Json.JsonException
                    or InvalidOperationException
                    or ArgumentException
                    or NotSupportedException
                    or OverflowException
                    or NullReferenceException
                    or System.Security.SecurityException)
                {
                    // A corrupt or inaccessible session journal must not hide valid journals.
                }
            }

            return summaries
                .OrderByDescending(static summary => summary.UpdatedUtc)
                .ToArray();
        }

        public StorageRollbackResult RestoreJournal(string journalPath) =>
            StorageQuarantineService.Rollback(journalPath);

        public StoragePurgeResult PurgeQuarantinedFiles(string journalPath, bool purgeConfirmed)
        {
            if (!purgeConfirmed)
                return Failed("Explicit confirmation is required before permanently purging quarantined files.");

            if (string.IsNullOrWhiteSpace(journalPath))
                return Failed("Journal path is required.");

            string normalizedJournalPath;
            try
            {
                normalizedJournalPath = Path.GetFullPath(journalPath);
                if (!IsPathContainedIn(_journalsDirectory, normalizedJournalPath))
                    return Failed("Quarantine journal path is outside the managed journals directory.");
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Failed($"Quarantine journal path is invalid: {ex.Message}");
            }

            StorageQuarantineJournal journal;
            try
            {
                journal = StorageQuarantineService.LoadJournal(normalizedJournalPath);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or System.Text.Json.JsonException
                or InvalidOperationException
                or ArgumentException
                or NotSupportedException
                or NullReferenceException
                or System.Security.SecurityException)
            {
                return Failed($"Could not load quarantine journal: {ex.Message}");
            }

            if (journal.State != StorageQuarantineJournalState.Quarantined)
                return Failed($"Only Quarantined journals can be purged (current state: {journal.State}).");
            if (journal.Entries is null || journal.Entries.Any(static entry => entry is null || entry.Identity is null))
                return Failed("Quarantine journal entries are incomplete or corrupt.");

            string quarantineRoot;
            try
            {
                quarantineRoot = StorageCleanupManifestBuilder.NormalizeRoot(journal.QuarantineRootPath);
                if (!string.IsNullOrWhiteSpace(journal.RootPath))
                {
                    string manifestRoot = StorageCleanupManifestBuilder.NormalizeRoot(journal.RootPath);
                    if (PathsOverlap(manifestRoot, quarantineRoot))
                        return Failed("Quarantine root overlaps the manifest source root; refusing irreversible purge.");
                }
                VerifyNoReparseAncestors(quarantineRoot);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or ArgumentException)
            {
                return Failed($"Quarantine root is unsafe: {ex.Message}");
            }

            var targets = new List<(StorageQuarantineEntryRecord Entry, string FullPath)>();
            try
            {
                foreach (StorageQuarantineEntryRecord entry in journal.Entries.Where(static entry => entry.Moved && !entry.RolledBack && !entry.Purged))
                {
                    string resolved = StorageCleanupManifestBuilder.ResolveContainedPath(quarantineRoot, entry.RelativePath);
                    if (!string.Equals(resolved, Path.GetFullPath(entry.QuarantineFullPath), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Journal target '{entry.RelativePath}' does not resolve inside its quarantine bucket.");

                    StorageCleanupManifestBuilder.VerifySafeTargetFile(quarantineRoot, resolved, entry.RelativePath);
                    StorageFileIdentity current = StorageCleanupManifestBuilder.CaptureIdentity(quarantineRoot, resolved, entry.RelativePath);
                    if (!entry.Identity.MatchesContent(current))
                        throw new InvalidOperationException($"Quarantined file '{entry.RelativePath}' no longer matches its recorded identity.");

                    targets.Add((entry, resolved));
                }
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or ArgumentException)
            {
                return Failed($"Quarantine target validation failed: {ex.Message}");
            }

            int deletedCount = 0;
            long deletedBytes = 0;
            int failedCount = 0;
            var errors = new List<string>();
            foreach ((StorageQuarantineEntryRecord entry, string fullPath) in targets)
            {
                try
                {
                    File.Delete(fullPath);
                    entry.Purged = true;
                    deletedCount++;
                    deletedBytes += Math.Max(0, entry.Identity.SizeBytes);
                    journal.UpdatedUtc = DateTimeOffset.UtcNow;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failedCount++;
                    errors.Add($"Could not delete '{entry.RelativePath}': {ex.Message}");
                }
            }

            try
            {
                RemoveEmptyBucketDirectories(quarantineRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failedCount++;
                errors.Add($"Could not remove empty quarantine directories: {ex.Message}");
            }
            bool remaining = targets.Any(target => File.Exists(target.FullPath));
            if (!remaining)
            {
                journal.State = StorageQuarantineJournalState.Purged;
                string purgeNote = "Quarantine payload permanently purged by explicit user confirmation; originals were not restored.";
                journal.LastError = errors.Count == 0 ? purgeNote : $"{purgeNote} {string.Join(" | ", errors)}";
            }
            else
            {
                journal.State = StorageQuarantineJournalState.Quarantined;
                journal.LastError = string.Join(" | ", errors);
            }
            journal.UpdatedUtc = DateTimeOffset.UtcNow;

            try
            {
                StorageQuarantineService.SaveJournal(journal, normalizedJournalPath);
                if (!remaining)
                    StorageQuarantineService.DeleteProgressLog(normalizedJournalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failedCount++;
                errors.Add($"Could not update quarantine journal: {ex.Message}");
            }

            return new StoragePurgeResult(
                Succeeded: failedCount == 0,
                DeletedCount: deletedCount,
                DeletedBytes: deletedBytes,
                FailedCount: failedCount,
                Error: errors.Count == 0 ? null : string.Join(" | ", errors));
        }

        private static StoragePurgeResult Failed(string error) =>
            new(false, 0, 0, 1, error);

        private static long GetTotalBytes(IEnumerable<StorageQuarantineEntryRecord> entries)
        {
            long total = 0;
            foreach (StorageQuarantineEntryRecord entry in entries)
            {
                long size = Math.Max(0, entry.Identity.SizeBytes);
                if (size > long.MaxValue - total)
                    return long.MaxValue;
                total += size;
            }
            return total;
        }

        private static void VerifyNoReparseAncestors(string path)
        {
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException("Quarantine bucket does not exist.");

            string? driveRoot = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(driveRoot))
                throw new InvalidOperationException("Quarantine bucket must have a rooted path.");

            string current = driveRoot;
            VerifyDirectoryIsNotReparse(current);
            foreach (string segment in path[driveRoot.Length..].Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                VerifyDirectoryIsNotReparse(current);
            }
        }

        private static void VerifyDirectoryIsNotReparse(string path)
        {
            if (!StorageNativeMethods.TryGetFileAttributes(path, out uint attributes)
                || (attributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) == 0)
                throw new DirectoryNotFoundException($"Quarantine directory '{path}' is unavailable.");
            if ((attributes & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new InvalidOperationException($"Quarantine directory '{path}' is a reparse point.");
        }

        private static void RemoveEmptyBucketDirectories(string quarantineRoot)
        {
            foreach (string directory in Directory.EnumerateDirectories(quarantineRoot))
                RemoveEmptyDirectoryTree(quarantineRoot, directory);

            if (!Directory.EnumerateFileSystemEntries(quarantineRoot).Any())
                Directory.Delete(quarantineRoot, recursive: false);
        }

        private static bool IsPathContainedIn(string rootDirectory, string candidatePath)
        {
            string normalizedRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedCandidate = Path.GetFullPath(candidatePath);
            string prefix = normalizedRoot + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool PathsOverlap(string a, string b)
        {
            string normA = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normB = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
                return true;

            string prefixA = normA + Path.DirectorySeparatorChar;
            string prefixB = normB + Path.DirectorySeparatorChar;
            return normB.StartsWith(prefixA, StringComparison.OrdinalIgnoreCase)
                || normA.StartsWith(prefixB, StringComparison.OrdinalIgnoreCase);
        }

        private static void RemoveEmptyDirectoryTree(string quarantineRoot, string directory)
        {
            string fullPath = Path.GetFullPath(directory);
            string prefix = quarantineRoot.EndsWith(Path.DirectorySeparatorChar)
                ? quarantineRoot
                : quarantineRoot + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;

            if (!StorageNativeMethods.TryGetFileAttributes(fullPath, out uint attributes)
                || (attributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) == 0
                || (attributes & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                return;

            foreach (string child in Directory.EnumerateDirectories(fullPath))
                RemoveEmptyDirectoryTree(quarantineRoot, child);

            if (!Directory.EnumerateFileSystemEntries(fullPath).Any())
                Directory.Delete(fullPath, recursive: false);
        }
    }
}
