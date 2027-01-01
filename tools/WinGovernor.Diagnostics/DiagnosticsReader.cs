using System.Text.Json;
using System.Text.RegularExpressions;
using WinGovernor.Native;
using WinGovernor.Services;

namespace WinGovernor.Diagnostics;

internal static class DiagnosticsReader
{
    internal const int DefaultHangLimit = 10;
    internal const int MaxHangLimit = 100;
    internal const int DefaultJournalLimit = 20;
    internal const int MaxJournalLimit = 100;
    private const int MaxPausedEntryIds = 100;
    private const int MaxRecentLogEntries = 1000;
    private static readonly JsonSerializerOptions LogJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex WindowsPathWithSpacesRegex = new(@"(?i)(?:[a-z]:\\|\\\\)(?:[^\\/:*?""<>|\r\n]+\\)+[^\s""'<>|,;]+", RegexOptions.Compiled);
    private static readonly Regex WindowsPathRegex = new(@"(?i)(?:[a-z]:\\|\\\\)[^\s""'<>|,;]+", RegexOptions.Compiled);
    private static readonly Regex UnixHomePathRegex = new(@"(?<![\w])/(?:home|Users)/[^\s""'<>|,;]+", RegexOptions.Compiled);

    internal static bool IsValidHangLimit(int limit) => limit is >= 1 and <= MaxHangLimit;
    internal static bool IsValidJournalLimit(int limit) => limit is >= 1 and <= MaxJournalLimit;

    internal static MemoryStatus GetMemoryStatus()
    {
        var metrics = MemoryStatusReader.Read();
        bool physicalAvailable = metrics.TotalPhysicalBytes > 0;

        return new MemoryStatus(
            physicalAvailable && metrics.StandbyBytes.HasValue ? "ok" :
                physicalAvailable || metrics.StandbyBytes.HasValue ? "partial" : "unavailable",
            DateTimeOffset.UtcNow,
            physicalAvailable ? metrics.TotalPhysicalBytes : null,
            physicalAvailable ? metrics.AvailableBytes : null,
            physicalAvailable ? metrics.InUseBytes : null,
            metrics.StandbyBytes,
            metrics.FreeBytes);
    }

    internal static HangHistory ListRecentHangs(
        int limit = DefaultHangLimit, CancellationToken cancellationToken = default)
    {
        try
        {
            using var stream = new FileStream(HangLogLocation.FilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var recentEntries = new Queue<HangEntry?>(MaxRecentLogEntries);

            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (recentEntries.Count == MaxRecentLogEntries)
                    recentEntries.Dequeue();
                recentEntries.Enqueue(ParseEntry(line));
            }

            // End-of-episode updates are appended using the same PID and detection timestamp.
            var records = recentEntries.Reverse()
                .OfType<HangEntry>()
                .DistinctBy(entry => (entry.Pid, entry.Timestamp))
                .OrderByDescending(entry => entry.Timestamp)
                .Take(limit)
                .ToArray();

            int skippedEntries = recentEntries.Count(entry => entry is null);
            return new HangHistory(skippedEntries == 0 ? "ok" : "partial", records, skippedEntries);
        }
        catch (FileNotFoundException)
        {
            return new HangHistory("missing", [], 0);
        }
        catch (DirectoryNotFoundException)
        {
            return new HangHistory("missing", [], 0);
        }
        catch (IOException)
        {
            return new HangHistory("unavailable", [], 0);
        }
        catch (UnauthorizedAccessException)
        {
            return new HangHistory("unavailable", [], 0);
        }
    }

    internal static StartupOrchestrationStatus GetStartupOrchestrationStatus(string? snapshotPath = null)
    {
        string programData = Environment.GetEnvironmentVariable("ProgramData")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string path = snapshotPath ?? Path.Combine(programData, "WinGovernor", "startup-orchestration-snapshot.json");

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return StartupOrchestrationStatus.Unreadable;

            string[] pausedEntryIds = GetArray(root, "pausedEntryIds")
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Select(static id => SanitizeLabel(id))
                .Where(static id => id.Length > 0)
                .Take(MaxPausedEntryIds)
                .ToArray();

            return new StartupOrchestrationStatus(
                true,
                SanitizeNullableLabel(GetString(root, "snapshotId"), 128),
                SanitizeNullableLabel(GetString(root, "profileId"), 128),
                GetStartupApplyStatus(root),
                GetDateTimeOffset(root, "updatedAtUtc"),
                GetArrayCount(root, "originals"),
                GetArrayCount(root, "appliedEntries"),
                GetArrayCount(root, "pausedEntryIds"),
                pausedEntryIds,
                null);
        }
        catch (FileNotFoundException)
        {
            return StartupOrchestrationStatus.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return StartupOrchestrationStatus.Missing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                                          or ArgumentException or NotSupportedException)
        {
            return StartupOrchestrationStatus.Unreadable;
        }
    }

    internal static QuarantineJournalList ListQuarantineJournals(
        int limit = DefaultJournalLimit,
        string? journalsDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidJournalLimit(limit))
            throw new ArgumentOutOfRangeException(nameof(limit), $"Limit must be between 1 and {MaxJournalLimit}.");

        string localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string directory = journalsDirectory
            ?? Path.Combine(localAppData, "WinGovernor", "StorageQuarantine", "journals");

        var journals = new List<QuarantineJournalSummary>();
        int skippedCount = 0;
        try
        {
            foreach (string journalPath in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    QuarantineJournalSummary? journal = ReadJournal(journalPath, cancellationToken);
                    if (journal is null)
                        skippedCount++;
                    else
                        journals.Add(journal);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    skippedCount++;
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            return new QuarantineJournalList("missing", [], skippedCount);
        }
        catch (IOException)
        {
            return new QuarantineJournalList("unavailable", SortAndTake(journals, limit), skippedCount);
        }
        catch (UnauthorizedAccessException)
        {
            return new QuarantineJournalList("unavailable", SortAndTake(journals, limit), skippedCount);
        }

        string status = skippedCount == 0 ? "ok" : "partial";
        return new QuarantineJournalList(status, SortAndTake(journals, limit), skippedCount);
    }

    private static QuarantineJournalSummary[] SortAndTake(List<QuarantineJournalSummary> journals, int limit) =>
        journals
            .OrderByDescending(static j => j.UpdatedUtc ?? j.CreatedUtc ?? DateTimeOffset.MinValue)
            .ThenBy(static j => j.JournalId, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToArray();

    private static QuarantineJournalSummary? ReadJournal(string journalPath, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        string rawJournalId = GetString(root, "journalId") ?? string.Empty;
        string journalId = SanitizeLabel(rawJournalId, 128);
        string manifestId = SanitizeLabel(GetString(root, "manifestId"), 128);
        JsonElement entries = GetProperty(root, "entries");
        string state = SanitizeLabel(GetString(root, "state"), 64);
        if (journalId.Length == 0 || manifestId.Length == 0 || state.Length == 0
            || entries.ValueKind != JsonValueKind.Array)
            return null;

        var moved = new bool[entries.GetArrayLength()];
        var rolledBack = new bool[moved.Length];
        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.ValueKind == JsonValueKind.Object)
            {
                moved[index] = GetBoolean(entry, "moved");
                rolledBack[index] = GetBoolean(entry, "rolledBack");
            }
            index++;
        }

        DateTimeOffset? updatedUtc = GetDateTimeOffset(root, "updatedUtc");
        string progressLogPath = journalPath + ".log";
        ReplayProgressLog(progressLogPath, rawJournalId, moved, rolledBack, ref updatedUtc, cancellationToken);

        return new QuarantineJournalSummary(
            journalId,
            manifestId,
            state,
            GetBoolean(root, "isCrossVolume"),
            moved.Length,
            moved.Count(static value => value),
            rolledBack.Count(static value => value),
            GetDateTimeOffset(root, "createdUtc"),
            updatedUtc,
            SanitizeNullableLabel(GetString(root, "lastError"), 512));
    }

    private static void ReplayProgressLog(
        string progressLogPath,
        string journalId,
        bool[] moved,
        bool[] rolledBack,
        ref DateTimeOffset? updatedUtc,
        CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(progressLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        using var ownedStream = stream;
        using var reader = new StreamReader(ownedStream);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                using var document = JsonDocument.Parse(line);
                JsonElement evt = document.RootElement;
                if (evt.ValueKind != JsonValueKind.Object
                    || !string.Equals(GetString(evt, "journalId"), journalId, StringComparison.Ordinal)
                    || !GetInt32(evt, "index", out int index)
                    || index < 0
                    || index >= moved.Length)
                {
                    continue;
                }

                if (TryGetBoolean(evt, "moved", out bool movedValue))
                    moved[index] = movedValue;
                if (TryGetBoolean(evt, "rolledBack", out bool rolledBackValue))
                    rolledBack[index] = rolledBackValue;

                DateTimeOffset? eventTime = GetDateTimeOffset(evt, "updatedUtc");
                if (eventTime > updatedUtc)
                    updatedUtc = eventTime;
            }
            catch (JsonException)
            {
                // Ignore malformed or truncated trailing progress records.
            }
        }
    }

    private static JsonElement GetProperty(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value;
        }
        return default;
    }

    private static string? GetString(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? GetStartupApplyStatus(JsonElement element)
    {
        JsonElement value = GetProperty(element, "applyStatus");
        if (value.ValueKind == JsonValueKind.String)
            return SanitizeLabel(value.GetString(), 64);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int status))
        {
            string[] names = ["Pending", "InProgress", "Applied", "PartiallyApplied"];
            return status >= 0 && status < names.Length ? names[status] : null;
        }
        return null;
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out DateTimeOffset result)
            ? result
            : null;
    }

    private static int GetArrayCount(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0;
    }

    private static IEnumerable<string> GetArray(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString() ?? string.Empty)
            : [];
    }

    private static bool GetBoolean(JsonElement element, string name) =>
        TryGetBoolean(element, name, out bool value) && value;

    private static bool TryGetBoolean(JsonElement element, string name, out bool value)
    {
        JsonElement property = GetProperty(element, name);
        if (property.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = property.GetBoolean();
            return true;
        }

        value = false;
        return false;
    }

    private static bool GetInt32(JsonElement element, string name, out int value)
    {
        JsonElement property = GetProperty(element, name);
        value = 0;
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value);
    }

    private static string SanitizeLabel(string? value, int maxLength = 256)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        string sanitized = value;
        string[] homePaths =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("USERPROFILE") ?? string.Empty,
            Environment.GetEnvironmentVariable("HOME") ?? string.Empty,
        ];
        foreach (string homePath in homePaths.Where(static path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(static path => path.Length))
        {
            sanitized = sanitized.Replace(homePath, "[user-profile]", StringComparison.OrdinalIgnoreCase);
        }

        sanitized = WindowsPathWithSpacesRegex.Replace(sanitized, "[path]");
        sanitized = WindowsPathRegex.Replace(sanitized, "[path]");
        sanitized = UnixHomePathRegex.Replace(sanitized, "[path]");
        sanitized = new string(sanitized.Where(static character => !char.IsControl(character)).ToArray()).Trim();
        return sanitized.Length <= maxLength ? sanitized : sanitized[..maxLength];
    }

    private static string? SanitizeNullableLabel(string? value, int maxLength) =>
        value is null ? null : SanitizeLabel(value, maxLength);

    private static HangEntry? ParseEntry(string line)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<HangEntry>(line, LogJsonOptions);
            return entry is { Pid: > 0 } && entry.Timestamp != default ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record MemoryStatus(string Status, DateTimeOffset SampledAtUtc, ulong? TotalPhysicalBytes,
    ulong? AvailableBytes, ulong? InUseBytes, ulong? StandbyBytes, ulong? FreeBytes);

internal sealed record HangHistory(string Status, HangEntry[] Records, int SkippedEntries);

// Project the log onto diagnostic fields. Executable paths and other log metadata stay local.
internal sealed record HangEntry(DateTimeOffset Timestamp, int Pid, string? ProcessName,
    double HangDurationSeconds, bool Recovered, DateTimeOffset? RecoveredAt, bool KilledByUser, bool Exited);

internal sealed record StartupOrchestrationStatus(
    bool SnapshotPresent,
    string? SnapshotId,
    string? ProfileId,
    string? ApplyStatus,
    DateTimeOffset? UpdatedAtUtc,
    int OriginalsCount,
    int AppliedCount,
    int PausedEntryCount,
    string[] PausedEntryIds,
    string? Error)
{
    internal static StartupOrchestrationStatus Missing =>
        new(false, null, null, null, null, 0, 0, 0, [], null);

    internal static StartupOrchestrationStatus Unreadable =>
        new(true, null, null, null, null, 0, 0, 0, [], "Snapshot could not be read.");
}

internal sealed record QuarantineJournalSummary(
    string JournalId,
    string ManifestId,
    string State,
    bool IsCrossVolume,
    int EntryCount,
    int MovedCount,
    int RolledBackCount,
    DateTimeOffset? CreatedUtc,
    DateTimeOffset? UpdatedUtc,
    string? LastError);

internal sealed record QuarantineJournalList(string Status, QuarantineJournalSummary[] Journals, int SkippedCount);
