using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WinGovernor.Models
{
    public sealed record StorageFileIdentity(
        [property: JsonPropertyName("relativePath")] string RelativePath,
        [property: JsonPropertyName("sizeBytes")] long SizeBytes,
        [property: JsonPropertyName("creationTimeUtcTicks")] long CreationTimeUtcTicks,
        [property: JsonPropertyName("lastWriteTimeUtcTicks")] long LastWriteTimeUtcTicks,
        [property: JsonPropertyName("volumeSerialNumber")] uint VolumeSerialNumber,
        [property: JsonPropertyName("fileIndex")] ulong FileIndex,
        [property: JsonPropertyName("sha256Hex")] string Sha256Hex)
    {
        public bool Matches(StorageFileIdentity other) =>
            string.Equals(RelativePath, other.RelativePath, StringComparison.OrdinalIgnoreCase)
            && SizeBytes == other.SizeBytes
            && CreationTimeUtcTicks == other.CreationTimeUtcTicks
            && LastWriteTimeUtcTicks == other.LastWriteTimeUtcTicks
            && VolumeSerialNumber == other.VolumeSerialNumber
            && FileIndex == other.FileIndex
            && string.Equals(Sha256Hex, other.Sha256Hex, StringComparison.OrdinalIgnoreCase);

        public bool MatchesContent(StorageFileIdentity other) =>
            string.Equals(RelativePath, other.RelativePath, StringComparison.OrdinalIgnoreCase)
            && SizeBytes == other.SizeBytes
            && string.Equals(Sha256Hex, other.Sha256Hex, StringComparison.OrdinalIgnoreCase);
    }

    public sealed record StorageManifestEntry(
        [property: JsonPropertyName("relativePath")] string RelativePath,
        [property: JsonPropertyName("category")] string Category,
        [property: JsonPropertyName("reason")] string Reason,
        [property: JsonPropertyName("identity")] StorageFileIdentity Identity);

    public sealed record StorageCleanupManifest(
        [property: JsonPropertyName("manifestId")] string ManifestId,
        [property: JsonPropertyName("rootPath")] string RootPath,
        [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc,
        [property: JsonPropertyName("approvedUtc")] DateTimeOffset? ApprovedUtc,
        [property: JsonPropertyName("approvalToken")] string? ApprovalToken,
        [property: JsonPropertyName("entries")] IReadOnlyList<StorageManifestEntry> Entries)
    {
        [JsonIgnore]
        public bool IsApproved => ApprovedUtc.HasValue && !string.IsNullOrWhiteSpace(ApprovalToken);
    }

    public enum StorageDriftKind
    {
        None,
        Missing,
        SizeChanged,
        TimestampChanged,
        FileIndexChanged,
        HashChanged,
        BlockedAttribute,
        PathEscapesRoot,
        ReparsePoint,
        ExcludedName,
    }

    public sealed record StorageDriftFinding(
        string RelativePath,
        StorageDriftKind Kind,
        string Detail);

    public sealed record StorageManifestValidationResult(
        bool IsValid,
        string? Error,
        IReadOnlyList<StorageDriftFinding> Findings);

    public enum StorageQuarantineJournalState
    {
        Pending,
        Moving,
        Quarantined,
        RollingBack,
        RolledBack,
        Purged,
        Failed,
    }

    public sealed class StorageQuarantineEntryRecord
    {
        [JsonPropertyName("relativePath")]
        public string RelativePath { get; init; } = string.Empty;

        [JsonPropertyName("originalFullPath")]
        public string OriginalFullPath { get; init; } = string.Empty;

        [JsonPropertyName("quarantineFullPath")]
        public string QuarantineFullPath { get; init; } = string.Empty;

        [JsonPropertyName("identity")]
        public StorageFileIdentity Identity { get; init; } = new(string.Empty, 0, 0, 0, 0, 0, string.Empty);

        [JsonPropertyName("moved")]
        public bool Moved { get; set; }

        [JsonPropertyName("rolledBack")]
        public bool RolledBack { get; set; }

        [JsonPropertyName("purged")]
        public bool Purged { get; set; }
    }

    public sealed class StorageQuarantineJournal
    {
        [JsonPropertyName("journalId")]
        public string JournalId { get; init; } = string.Empty;

        [JsonPropertyName("manifestId")]
        public string ManifestId { get; init; } = string.Empty;

        [JsonPropertyName("approvalToken")]
        public string ApprovalToken { get; init; } = string.Empty;

        [JsonPropertyName("rootPath")]
        public string RootPath { get; init; } = string.Empty;

        [JsonPropertyName("quarantineRootPath")]
        public string QuarantineRootPath { get; init; } = string.Empty;

        [JsonPropertyName("state")]
        public StorageQuarantineJournalState State { get; set; } = StorageQuarantineJournalState.Pending;

        [JsonPropertyName("createdUtc")]
        public DateTimeOffset CreatedUtc { get; init; }

        [JsonPropertyName("updatedUtc")]
        public DateTimeOffset UpdatedUtc { get; set; }

        [JsonPropertyName("isCrossVolume")]
        public bool IsCrossVolume { get; set; }

        [JsonPropertyName("lastError")]
        public string? LastError { get; set; }

        [JsonPropertyName("entries")]
        public List<StorageQuarantineEntryRecord> Entries { get; init; } = new();
    }

    public sealed record StorageQuarantineResult(
        bool Succeeded,
        string JournalPath,
        StorageQuarantineJournalState FinalState,
        int MovedCount,
        int RolledBackCount,
        string? Error,
        IReadOnlyList<StorageDriftFinding> DriftFindings);

    public sealed record StorageRollbackResult(
        bool Succeeded,
        StorageQuarantineJournalState FinalState,
        int RestoredCount,
        int AlreadyRestoredCount,
        int FailedCount,
        string? Error);
}
