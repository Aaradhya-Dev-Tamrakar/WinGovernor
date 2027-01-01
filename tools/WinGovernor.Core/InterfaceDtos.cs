namespace WinGovernor.Core;

/// <summary>
/// Snapshot of overall WinGovernor runtime status, hardware metrics, and automation settings.
/// </summary>
public sealed record SystemStatusDto(
    string AppVersion,
    bool AppRunning,
    bool LocalIpcControlEnabled,
    MemoryStatusDto Memory,
    double CpuPercent,
    string ActiveBoostProfile,
    PowerPlanDto? ActivePowerPlan,
    bool AutoCleanEnabled,
    bool AutoTameEnabled,
    bool AutoKillHungEnabled,
    int ActiveHangCount,
    DateTimeOffset SampledAtUtc);

/// <summary>
/// Snapshot of physical memory distribution.
/// </summary>
public sealed record MemoryStatusDto(
    string Status,
    DateTimeOffset SampledAtUtc,
    ulong? TotalPhysicalBytes,
    ulong? AvailableBytes,
    ulong? InUseBytes,
    ulong? StandbyBytes,
    ulong? FreeBytes,
    double? InUsePercent,
    double? StandbyPercent,
    double? FreePercent);

/// <summary>
/// Snapshot of overall CPU utilization and top process consumers.
/// </summary>
public sealed record CpuStatusDto(
    double OverallCpuPercent,
    CpuHogDto[] TopHogs,
    DateTimeOffset SampledAtUtc);

/// <summary>
/// High-CPU process summary. Intentionally excludes full executable paths for privacy.
/// </summary>
public sealed record CpuHogDto(
    int Pid,
    string Name,
    double CpuPercent,
    bool IsForeground,
    string Priority);

/// <summary>
/// Recent process hang history log summary.
/// </summary>
public sealed record HangHistoryDto(
    string Status,
    HangRecordDto[] Records,
    int SkippedEntries);

/// <summary>
/// Single recorded process hang entry. Intentionally excludes full executable paths for privacy.
/// </summary>
public sealed record HangRecordDto(
    DateTimeOffset Timestamp,
    int Pid,
    string? ProcessName,
    double HangDurationSeconds,
    bool Recovered,
    DateTimeOffset? RecoveredAt,
    bool KilledByUser,
    bool Exited);

/// <summary>
/// Active and available WinGovernor boost profiles.
/// </summary>
public sealed record BoostStatusDto(
    string ActiveProfile,
    string[] AvailableProfiles);

/// <summary>
/// Windows power plan entry.
/// </summary>
public sealed record PowerPlanDto(
    Guid Id,
    string Name,
    bool IsActive);

/// <summary>
/// Collection of available Windows power plans.
/// </summary>
public sealed record PowerPlanListDto(
    PowerPlanDto[] Plans);

/// <summary>
/// Status of a single WinGovernor system tweak.
/// </summary>
public sealed record TweakStatusDto(
    string Id,
    string Title,
    string Description,
    string Category,
    bool IsApplied,
    bool HasOriginals);

/// <summary>
/// Collection of known WinGovernor system tweaks.
/// </summary>
public sealed record TweakListDto(
    TweakStatusDto[] Tweaks);

/// <summary>
/// Result of an on-demand RAM purge operation.
/// </summary>
public sealed record RamPurgeResultDto(
    string Mode,
    bool Succeeded,
    long ReclaimedBytes,
    MemoryStatusDto Before,
    MemoryStatusDto After);

/// <summary>
/// Result of a CPU hog taming pass.
/// </summary>
public sealed record CpuTameResultDto(
    int TamedCount,
    double EstimatedCpuFreed,
    string[] TamedProcesses,
    string Summary);

/// <summary>
/// Result of switching the active WinGovernor boost profile.
/// </summary>
public sealed record BoostSetResultDto(
    string RequestedProfile,
    string ActiveProfile,
    bool Succeeded);

/// <summary>
/// Result of activating a Windows power plan.
/// </summary>
public sealed record PowerSetResultDto(
    PowerPlanDto? ActivePlan,
    bool Succeeded);
