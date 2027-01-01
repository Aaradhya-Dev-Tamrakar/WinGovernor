using System.Text.Json;
using WinGovernor.Diagnostics;

namespace WinGovernor.Diagnostics.Tests;

public sealed class DiagnosticsParityTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(), "WinGovernor.Diagnostics.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Missing_snapshot_and_journal_directory_return_empty_results()
    {
        string snapshotPath = Path.Combine(_tempDirectory, "missing-snapshot.json");
        string journalsDirectory = Path.Combine(_tempDirectory, "missing-journals");

        StartupOrchestrationStatus status = DiagnosticsReader.GetStartupOrchestrationStatus(snapshotPath);
        QuarantineJournalList journals = DiagnosticsReader.ListQuarantineJournals(journalsDirectory: journalsDirectory);

        Assert.False(status.SnapshotPresent);
        Assert.Null(status.Error);
        Assert.Empty(status.PausedEntryIds);
        Assert.Equal("missing", journals.Status);
        Assert.Empty(journals.Journals);
    }

    [Fact]
    public void Snapshot_and_journal_progress_log_are_parsed()
    {
        string snapshotPath = Path.Combine(_tempDirectory, "snapshot.json");
        string journalsDirectory = Path.Combine(_tempDirectory, "journals");
        Directory.CreateDirectory(journalsDirectory);
        File.WriteAllText(snapshotPath, """
            {
              "snapshotId": "snapshot-42",
              "profileId": "gaming",
              "updatedAtUtc": "2026-12-31T23:00:00+00:00",
              "applyStatus": 2,
              "originals": [{}, {}],
              "appliedEntries": [{}],
              "pausedEntryIds": ["service:VendorSvc"]
            }
            """);

        string journalPath = Path.Combine(journalsDirectory, "journal-42.json");
        File.WriteAllText(journalPath, """
            {
              "journalId": "journal-42",
              "manifestId": "manifest-42",
              "state": "RollingBack",
              "isCrossVolume": true,
              "createdUtc": "2026-12-31T20:00:00+00:00",
              "updatedUtc": "2026-12-31T21:00:00+00:00",
              "lastError": null,
              "entries": [
                { "moved": false, "rolledBack": false },
                { "moved": true, "rolledBack": false }
              ]
            }
            """);
        File.WriteAllText(journalPath + ".log", """
            {"journalId":"journal-42","index":0,"moved":true,"rolledBack":false,"updatedUtc":"2026-12-31T22:00:00+00:00"}
            {"journalId":"journal-42","index":1,"moved":true,"rolledBack":true,"updatedUtc":"2026-12-31T23:00:00+00:00"}
            {"journalId":"journal-42","index":1,"moved":
            """);

        StartupOrchestrationStatus status = DiagnosticsReader.GetStartupOrchestrationStatus(snapshotPath);
        QuarantineJournalSummary journal = Assert.Single(
            DiagnosticsReader.ListQuarantineJournals(journalsDirectory: journalsDirectory).Journals);

        Assert.True(status.SnapshotPresent);
        Assert.Equal("snapshot-42", status.SnapshotId);
        Assert.Equal("gaming", status.ProfileId);
        Assert.Equal("Applied", status.ApplyStatus);
        Assert.Equal(2, status.OriginalsCount);
        Assert.Equal(1, status.AppliedCount);
        Assert.Equal(1, status.PausedEntryCount);
        Assert.Equal(new[] { "service:VendorSvc" }, status.PausedEntryIds);
        Assert.Null(status.Error);
        Assert.Equal("manifest-42", journal.ManifestId);
        Assert.Equal("RollingBack", journal.State);
        Assert.True(journal.IsCrossVolume);
        Assert.Equal(2, journal.EntryCount);
        Assert.Equal(2, journal.MovedCount);
        Assert.Equal(1, journal.RolledBackCount);
        Assert.Equal(DateTimeOffset.Parse("2026-12-31T23:00:00+00:00"), journal.UpdatedUtc);
    }

    [Fact]
    public void Corrupt_snapshot_is_reported_safely_and_corrupt_journals_are_skipped()
    {
        string journalsDirectory = Path.Combine(_tempDirectory, "corrupt-journals");
        Directory.CreateDirectory(journalsDirectory);
        string snapshotPath = Path.Combine(_tempDirectory, "corrupt-snapshot.json");
        File.WriteAllText(snapshotPath, "{");
        File.WriteAllText(Path.Combine(journalsDirectory, "corrupt.json"), "{");

        StartupOrchestrationStatus status = DiagnosticsReader.GetStartupOrchestrationStatus(snapshotPath);
        QuarantineJournalList journals = DiagnosticsReader.ListQuarantineJournals(journalsDirectory: journalsDirectory);

        Assert.True(status.SnapshotPresent);
        Assert.Equal("Snapshot could not be read.", status.Error);
        Assert.Equal("partial", journals.Status);
        Assert.Empty(journals.Journals);
        Assert.Equal(1, journals.SkippedCount);
    }

    [Fact]
    public void User_profile_paths_are_redacted_from_status_and_journal_errors()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetEnvironmentVariable("HOME")!;

        string snapshotPath = Path.Combine(_tempDirectory, "snapshot-redacted.json");
        string journalsDirectory = Path.Combine(_tempDirectory, "redacted-journals");
        Directory.CreateDirectory(journalsDirectory);
        File.WriteAllText(snapshotPath, JsonSerializer.Serialize(new
        {
            snapshotId = "snapshot",
            profileId = "profile",
            updatedAtUtc = DateTimeOffset.UtcNow,
            applyStatus = "Failed",
            originals = Array.Empty<object>(),
            appliedEntries = Array.Empty<object>(),
            pausedEntryIds = new[] { $"run:{home}\\Startup\\app" },
        }));

        File.WriteAllText(Path.Combine(journalsDirectory, "journal.json"), JsonSerializer.Serialize(new
        {
            journalId = "journal",
            manifestId = "manifest",
            state = "Failed",
            isCrossVolume = false,
            createdUtc = DateTimeOffset.UtcNow,
            updatedUtc = DateTimeOffset.UtcNow,
            lastError = $"Could not access {home}\\Documents\\private.txt",
            entries = Array.Empty<object>(),
        }));

        StartupOrchestrationStatus status = DiagnosticsReader.GetStartupOrchestrationStatus(snapshotPath);
        QuarantineJournalSummary journal = Assert.Single(
            DiagnosticsReader.ListQuarantineJournals(journalsDirectory: journalsDirectory).Journals);

        Assert.DoesNotContain(home, string.Join('|', status.PausedEntryIds), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(home, journal.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[user-profile]", status.PausedEntryIds[0]);
        Assert.Contains("[user-profile]", journal.LastError);
    }

    [Fact]
    public void Invalid_journal_limit_is_rejected_by_reader_and_tool()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DiagnosticsReader.ListQuarantineJournals(0));
        Assert.Throws<ModelContextProtocol.McpException>(() => DiagnosticsTools.ListQuarantineJournals(0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DiagnosticsReader.ListQuarantineJournals(DiagnosticsReader.MaxJournalLimit + 1));
    }

    [Fact]
    public void Quarantine_journals_search_nested_directories_and_sort_by_updated_utc_descending()
    {
        string journalsDirectory = Path.Combine(_tempDirectory, "nested-journals");
        string oldDir = Directory.CreateDirectory(Path.Combine(journalsDirectory, "a-session")).FullName;
        string newDir = Directory.CreateDirectory(Path.Combine(journalsDirectory, "z-session")).FullName;

        File.WriteAllText(Path.Combine(oldDir, "old.json"), """
            {
              "journalId": "journal-old",
              "manifestId": "manifest-old",
              "state": "Quarantined",
              "isCrossVolume": false,
              "createdUtc": "2026-12-30T10:00:00+00:00",
              "updatedUtc": "2026-12-30T10:00:00+00:00",
              "entries": []
            }
            """);
        File.WriteAllText(Path.Combine(newDir, "new.json"), """
            {
              "journalId": "journal-new",
              "manifestId": "manifest-new",
              "state": "Purged",
              "isCrossVolume": false,
              "createdUtc": "2026-12-31T10:00:00+00:00",
              "updatedUtc": "2026-12-31T12:00:00+00:00",
              "lastError": "Blocked at C:\\Program Files\\My App\\data.bin denied",
              "entries": []
            }
            """);

        QuarantineJournalList list = DiagnosticsReader.ListQuarantineJournals(limit: 1, journalsDirectory: journalsDirectory);
        Assert.Equal("ok", list.Status);
        QuarantineJournalSummary latest = Assert.Single(list.Journals);
        Assert.Equal("journal-new", latest.JournalId);
        Assert.Equal("Purged", latest.State);
        Assert.DoesNotContain("Program Files", latest.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("My App", latest.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[path]", latest.LastError, StringComparison.Ordinal);
        Assert.Contains("denied", latest.LastError, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }
}
